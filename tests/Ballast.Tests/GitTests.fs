module Ballast.Tests.GitTests

open System
open System.Diagnostics
open System.IO
open Expecto
open Ballast.Cli

let private git (directory: string) (args: string list) =
    let info = ProcessStartInfo("git", WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true)

    for arg in [ "-c"; "user.name=Test"; "-c"; "user.email=test@example.invalid"; "-c"; "commit.gpgsign=false" ] @ args do
        info.ArgumentList.Add arg

    use proc = Process.Start info
    let output = proc.StandardOutput.ReadToEnd()
    proc.StandardError.ReadToEnd() |> ignore
    proc.WaitForExit()
    if proc.ExitCode <> 0 then failwith $"git {args} failed"
    output.Trim()

/// A scratch folder deleted afterwards. Git marks object files read-only, so those flags are cleared first.
let withTempDirectory (run: string -> 'result) : 'result =
    let directory = Path.Combine(Path.GetTempPath(), "ballast-tests", Guid.NewGuid().ToString "N")
    Directory.CreateDirectory directory |> ignore

    try
        run directory
    finally
        try
            for file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories) do
                File.SetAttributes(file, FileAttributes.Normal)

            Directory.Delete(directory, true)
        with _ ->
            ()

/// A git repository with one commit holding the given files, and the commit's SHA.
let makeRepository (directory: string) (files: (string * string) list) =
    Directory.CreateDirectory directory |> ignore
    git directory [ "init"; "--quiet"; "--initial-branch=main" ] |> ignore

    for name, content in files do
        let path = Path.Combine(directory, name)
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, content)

    git directory [ "add"; "." ] |> ignore
    git directory [ "commit"; "--quiet"; "-m"; "initial" ] |> ignore
    git directory [ "rev-parse"; "HEAD" ]

[<Tests>]
let tests =
    testList "Git" [
        test "the token reaches git as an extra Authorization header for the repository's own host only" {
            let environment = Git.authEnvironment (Some "s3cret") "https://ado.example:8443/Collection/Project/_git/Repo" |> Map.ofList

            Expect.equal
                environment
                (Map.ofList
                    [ "GIT_TERMINAL_PROMPT", "0"
                      "GCM_INTERACTIVE", "never"
                      "GIT_CONFIG_COUNT", "4"
                      "GIT_CONFIG_KEY_0", "credential.helper"
                      "GIT_CONFIG_VALUE_0", ""
                      "GIT_CONFIG_KEY_1", "core.symlinks"
                      "GIT_CONFIG_VALUE_1", "false"
                      "GIT_CONFIG_KEY_2", "http.followRedirects"
                      "GIT_CONFIG_VALUE_2", "false"
                      "GIT_CONFIG_KEY_3", "http.https://ado.example:8443/.extraHeader"
                      "GIT_CONFIG_VALUE_3", "Authorization: " + Publish.basicAuthorization "s3cret" ])
                "environment"
        }

        test "without a token git gets no header, no prompts, no credential helper, no symlinks and no redirects" {
            let environment = Git.authEnvironment None "https://ado.example/C/P/_git/R" |> Map.ofList

            Expect.equal environment["GIT_CONFIG_COUNT"] "3" "three settings"
            Expect.isFalse (environment |> Map.exists (fun _ value -> value.Contains "Authorization")) "no header"
        }

        test "a token is never sent over plain http" {
            let error =
                Expect.wantError (Git.clone (Some "s3cret") "http://ado.example/C/P/_git/R" None (Path.Combine(Path.GetTempPath(), "unused"))) "refused"

            Expect.stringContains error "https" "says why"
        }

        test "a repository is cloned and its commit is read" {
            withTempDirectory (fun root ->
                let source = Path.Combine(root, "source")
                let commit = makeRepository source [ "README.md", "hello" ]
                let target = Path.Combine(root, "clone")

                let info = Expect.wantOk (Git.clone (Some "s3cret") (Uri(source).AbsoluteUri) None target) "cloned"

                Expect.equal info.Commit commit "commit"
                Expect.equal (File.ReadAllText(Path.Combine(target, "README.md"))) "hello" "content"
                Expect.isFalse (File.ReadAllText(Path.Combine(target, ".git", "config")).Contains "Authorization") "no header saved in .git/config")
        }

        test "a branch other than the default can be cloned" {
            withTempDirectory (fun root ->
                let source = Path.Combine(root, "source")
                makeRepository source [ "README.md", "main" ] |> ignore
                git source [ "checkout"; "--quiet"; "-b"; "release" ] |> ignore
                File.WriteAllText(Path.Combine(source, "README.md"), "release")
                git source [ "commit"; "--quiet"; "-am"; "release" ] |> ignore
                git source [ "checkout"; "--quiet"; "main" ] |> ignore
                let target = Path.Combine(root, "clone")

                Expect.isOk (Git.clone None (Uri(source).AbsoluteUri) (Some "release") target) "cloned"
                Expect.equal (File.ReadAllText(Path.Combine(target, "README.md"))) "release" "content")
        }

        test "a failed clone is an error that does not show the token" {
            withTempDirectory (fun root ->
                let missing = Uri(Path.Combine(root, "missing")).AbsoluteUri

                let error =
                    Expect.wantError (Git.clone (Some "s3cret") missing None (Path.Combine(root, "clone"))) "failed"

                Expect.stringContains error "git clone" "says what failed"
                Expect.isFalse (error.Contains "s3cret") "no token"
                Expect.isFalse (error.Contains(Publish.basicAuthorization "s3cret")) "no header")
        }
    ]
