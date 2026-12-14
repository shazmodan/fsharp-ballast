module Ballast.Tests.BatchCliTests

open System
open System.IO
open System.Text.Json
open Expecto
open Ballast.Core
open Ballast.Analysis
open Ballast.Cli
open Ballast.Tests.Fixtures
open Ballast.Tests.PublishTests

type private Run =
    { ExitCode: int
      Output: string
      Errors: string }

let private runCli (args: string list) =
    use output = new StringWriter()
    use errors = new StringWriter()
    let exitCode = Cli.run (Array.ofList args) output errors

    { ExitCode = exitCode
      Output = output.ToString()
      Errors = errors.ToString() }

let private expectUsageError (run: Run) (expected: string) =
    Expect.equal run.ExitCode 2 $"exit code, output: {run.Output}"
    Expect.stringContains run.Errors expected "message"

/// Runs with an environment variable set, and removes it afterwards.
let private withVariable (name: string) (value: string) (run: unit -> 'result) =
    Environment.SetEnvironmentVariable(name, value)

    try
        run ()
    finally
        Environment.SetEnvironmentVariable(name, null)

/// Runs in a scratch folder as the current directory, where ./repos.json would be picked up.
let private inScratchDirectory (run: string -> 'result) =
    GitTests.withTempDirectory (fun directory ->
        let previous = Environment.CurrentDirectory
        Environment.CurrentDirectory <- directory

        try
            run directory
        finally
            Environment.CurrentDirectory <- previous)

let private repositoriesBody (port: int) (remoteHost: string) =
    $$"""{ "count": 1, "value": [ { "id": "1111", "name": "Orders", "project": { "name": "Shop" }, "remoteUrl": "http://{{remoteHost}}/DefaultCollection/Shop/_git/Orders", "defaultBranch": "refs/heads/main", "size": 10 } ] }"""

let private itemsBody (paths: string list) =
    let items = paths |> List.map (fun path -> $$"""{ "path": "/{{path}}" }""") |> String.concat ", "
    $$"""{ "count": {{paths.Length}}, "value": [ {{items}} ] }"""

[<Tests>]
let tests =
    testSequencedGroup MsBuildGroup
    <| testList "Batch CLI" [
        testList "exit code 2" [
            test "when both a path and --ado-url are given" {
                expectUsageError (runCli [ "App.sln"; "--ado-url"; "https://ado.example/C"; "--output-dir"; "out" ]) "either a path or --ado-url"
            }

            test "when neither a path nor --ado-url is given, with the usage" {
                let run = runCli [ "--level"; "project" ]
                expectUsageError run "either a path or --ado-url"
                Expect.stringContains run.Errors "USAGE" "shows usage"
            }

            test "when --repos is given, which is gone" {
                // Argu reports the value after an unknown flag as the unrecognized argument.
                expectUsageError (runCli [ "--repos"; "repos.json"; "--output-dir"; "out" ]) "unrecognized argument"
            }

            test "when a batch option is used without --ado-url" {
                expectUsageError (runCli [ "App.sln"; "--output-dir"; "out" ]) "--output-dir can only be used with --ado-url"
                expectUsageError (runCli [ "App.sln"; "--filter"; "repos.json" ]) "--filter can only be used with --ado-url"
            }

            test "when --ado-url has nowhere to put the reports" {
                expectUsageError (runCli [ "--ado-url"; "https://ado.example/C" ]) "--ado-url needs --output-dir, --publish-url or both"
            }

            test "when --ado-url is given a report format" {
                expectUsageError
                    (runCli [ "--ado-url"; "https://ado.example/C"; "--output-dir"; "out"; "--format"; "html" ])
                    "--format cannot be used with --ado-url"
            }

            test "when --ado-url is not an http or https URL, or carries credentials" {
                expectUsageError (runCli [ "--ado-url"; "ftp://ado.example/C"; "--output-dir"; "out" ]) "--ado-url must be"
                expectUsageError (runCli [ "--ado-url"; "https://me:pw@ado.example/C"; "--output-dir"; "out" ]) "--ado-url must be"
            }

            test "when a token would be sent to --ado-url over plain http" {
                withVariable "BALLAST_TEST_TOKEN" "s3cret" (fun () ->
                    let run = runCli [ "--ado-url"; "http://ado.example/C"; "--output-dir"; "out"; "--token-env"; "BALLAST_TEST_TOKEN" ]
                    expectUsageError run "only sent over https")
            }

            test "when a token would be sent to --publish-url over plain http" {
                withVariable "BALLAST_TEST_PUBLISH_TOKEN" "s3cret" (fun () ->
                    let run =
                        runCli
                            [ "--ado-url"; "https://ado.example/C"
                              "--publish-url"; "http://reports.example/{repo}"
                              "--publish-token-env"; "BALLAST_TEST_PUBLISH_TOKEN" ]

                    expectUsageError run "only sent over https")
            }

            test "when the variable named by --token-env is not set" {
                let run = runCli [ "--ado-url"; "https://ado.example/C"; "--output-dir"; "out"; "--token-env"; "BALLAST_TEST_UNSET_VARIABLE" ]
                expectUsageError run "BALLAST_TEST_UNSET_VARIABLE"
            }

            test "when --publish-url is not an http or https URL" {
                expectUsageError (runCli [ "--ado-url"; "https://ado.example/C"; "--publish-url"; "ftp://reports.example/{repo}" ]) "--publish-url"
            }

            test "when the filter is not valid" {
                GitTests.withTempDirectory (fun root ->
                    let filter = Path.Combine(root, "filter.json")
                    File.WriteAllText(filter, """[ { "path": "a.sln" } ]""")
                    let run = runCli [ "--ado-url"; "https://ado.example/C"; "--output-dir"; root; "--filter"; filter ]
                    expectUsageError run "\"name\" is missing")
            }

            test "when the filter file does not exist" {
                let missing = Path.Combine(Path.GetTempPath(), "ballast-tests", "nope.json")
                expectUsageError (runCli [ "--ado-url"; "https://ado.example/C"; "--output-dir"; "out"; "--filter"; missing ]) "nope.json"
            }

            test "the same variable may hold both the clone and the publish token" {
                withVariable "BALLAST_TEST_SHARED_TOKEN" "s3cret" (fun () ->
                    GitTests.withTempDirectory (fun root ->
                        let filter = Path.Combine(root, "filter.json")
                        File.WriteAllText(filter, """[ { "name": "R", "path": "../a.sln" } ]""")

                        let run =
                            runCli
                                [ "--ado-url"; "https://ado.example/C"
                                  "--publish-url"; "https://reports.example/{repo}"
                                  "--token-env"; "BALLAST_TEST_SHARED_TOKEN"
                                  "--publish-token-env"; "BALLAST_TEST_SHARED_TOKEN"
                                  "--filter"; filter ]

                        // The filter is read after the tokens, so reaching its check means both tokens were found.
                        expectUsageError run "\"path\" must be relative"))
            }
        ]

        test "the token variables are removed from the environment and never printed" {
            Environment.SetEnvironmentVariable("BALLAST_TEST_TOKEN", "s3cret")
            Environment.SetEnvironmentVariable("BALLAST_TEST_PUBLISH_TOKEN", "pub")

            try
                // Nothing listens on port 9, so listing the repositories fails.
                let run =
                    runCli
                        [ "--ado-url"; "https://127.0.0.1:9/C"
                          "--output-dir"; Path.Combine(Path.GetTempPath(), "ballast-tests", "unused")
                          "--token-env"; "BALLAST_TEST_TOKEN"
                          "--publish-url"; "https://reports.example/{repo}/{solution}"
                          "--publish-token-env"; "BALLAST_TEST_PUBLISH_TOKEN" ]

                Expect.equal run.ExitCode 2 "listing fails"
                Expect.isFalse ((run.Output + run.Errors).Contains "s3cret") "no token in the output"
                Expect.isNull (Environment.GetEnvironmentVariable "BALLAST_TEST_TOKEN") "clone token removed"
                Expect.isNull (Environment.GetEnvironmentVariable "BALLAST_TEST_PUBLISH_TOKEN") "publish token removed"
            finally
                Environment.SetEnvironmentVariable("BALLAST_TEST_TOKEN", null)
                Environment.SetEnvironmentVariable("BALLAST_TEST_PUBLISH_TOKEN", null)
        }

        test "repositories are listed from --ado-url, and one without solutions is skipped" {
            let port, requests =
                stubServerSequence
                    [ httpResponse "200 OK" (repositoriesBody 0 "127.0.0.1")
                      httpResponse "200 OK" (itemsBody [ "README.md" ]) ]

            let run = runCli [ "--ado-url"; $"http://127.0.0.1:{port}/DefaultCollection"; "--output-dir"; Path.Combine(Path.GetTempPath(), "ballast-tests", "unused") ]

            Expect.equal run.ExitCode 0 $"exit code, errors: {run.Errors}"
            Expect.stringContains run.Output "Shop/Orders: SKIPPED: no .sln or .slnx" "progress"

            Expect.equal
                (requests.Result |> List.map (fun head -> head.Split("\r\n")[0]))
                [ "GET /DefaultCollection/_apis/git/repositories?api-version=7.0 HTTP/1.1"
                  "GET /DefaultCollection/_apis/git/repositories/1111/items?recursionLevel=Full&api-version=7.0 HTTP/1.1" ]
                "requests"
        }

        test "./repos.json is used as the filter, and a name it lists that does not exist gives exit code 2" {
            inScratchDirectory (fun directory ->
                File.WriteAllText(Path.Combine(directory, "repos.json"), """[ { "name": "Ordres" } ]""")
                let port, _ = stubServerSequence [ httpResponse "200 OK" (repositoriesBody 0 "127.0.0.1") ]

                let run = runCli [ "--ado-url"; $"http://127.0.0.1:{port}/DefaultCollection"; "--output-dir"; Path.Combine(directory, "out") ]

                Expect.equal run.ExitCode 2 "exit code"
                let filter = Path.Combine(Environment.CurrentDirectory, "repos.json")
                Expect.stringContains run.Output $"Using filter {filter}" "says which filter, in full"
                Expect.stringContains run.Errors "Ordres: NOT FOUND" "not found")
        }

        test "several solutions without {solution} in --publish-url fail the repository before it is cloned" {
            let port, _ =
                stubServerSequence
                    [ httpResponse "200 OK" (repositoriesBody 0 "127.0.0.1")
                      httpResponse "200 OK" (itemsBody [ "A.sln"; "B.sln" ]) ]

            let run = runCli [ "--ado-url"; $"http://127.0.0.1:{port}/DefaultCollection"; "--publish-url"; "http://127.0.0.1:9/{repo}.json" ]

            Expect.equal run.ExitCode 2 "exit code"
            Expect.stringContains run.Errors "Shop/Orders: FAILED: it has 2 solutions" "failure"
            Expect.stringContains run.Errors "{solution}" "names the fix"
        }

        test "a repository whose clone URL is on another server is not cloned" {
            let port, _ =
                stubServerSequence
                    [ httpResponse "200 OK" (repositoriesBody 0 "elsewhere.example")
                      httpResponse "200 OK" (itemsBody [ "A.sln" ]) ]

            let run = runCli [ "--ado-url"; $"http://127.0.0.1:{port}/DefaultCollection"; "--output-dir"; Path.Combine(Path.GetTempPath(), "ballast-tests", "unused") ]

            Expect.equal run.ExitCode 2 "exit code"
            Expect.stringContains run.Errors "Shop/Orders: FAILED: its clone URL is on http://elsewhere.example" "failure"
        }

        test "a cloned repository's solutions are each analysed and written to the output folder" {
            withFixture "TwoProjects" (fun source ->
                File.WriteAllText(Path.Combine(source, ".gitignore"), "bin/\nobj/\n")
                let commit = GitTests.makeRepository source []

                GitTests.withTempDirectory (fun out ->
                    let options: Pipeline.AnalyseOptions =
                        { Load =
                            { Restore = true
                              IncludeTests = false
                              Configuration = None
                              Framework = None }
                          IncludeExternal = false
                          Metrics =
                            { Level = Metrics.Level.Project
                              Profile = Metrics.Profile.Classic
                              DistanceThreshold = 0.5
                              EffectThreshold = 0.25 } }

                    let analyse path =
                        Pipeline.analyse options path
                        |> Result.mapError string
                        |> Result.map (fun components ->
                            let report: Reports.Report =
                                { Level = "project"
                                  Profile = "classic"
                                  DistanceThreshold = 0.5
                                  Components = components
                                  Summary = Metrics.summarize components
                                  Source = None }

                            report, [])

                    let selection: Filter.Selection =
                        { Repository =
                            { Id = "1"
                              Name = "TwoProjects"
                              Project = "Shop"
                              RemoteUrl = Uri(source).AbsoluteUri
                              DefaultBranch = Some "main"
                              Disabled = false }
                          Path = None
                          Branch = None }

                    let steps: Batch.Steps =
                        { ListSolutions = fun _ -> Ok [ "TwoProjects.slnx"; "App/App.fsproj" ]
                          Clone = fun s target -> Git.clone None s.Repository.RemoteUrl s.Branch target
                          Analyse = analyse
                          Render = Reports.json false
                          Publish =
                            fun s _ solution json ->
                                Publish.toDirectory out s.Repository.Project s.Repository.Name solution json |> Result.map ignore }

                    use output = new StringWriter()
                    use errors = new StringWriter()
                    let exitCode = Batch.run steps [] None [ selection ] output errors

                    Expect.equal exitCode 0 $"exit code, errors: {errors}"

                    let componentsIn (file: string) =
                        use document = JsonDocument.Parse(File.ReadAllText(Path.Combine(out, "Shop", "TwoProjects", file)))
                        let source = document.RootElement.GetProperty "source"
                        Expect.equal (source.GetProperty("commit").GetString()) commit "commit"

                        document.RootElement.GetProperty("components").EnumerateArray()
                        |> Seq.map (fun c -> c.GetProperty("name").GetString())
                        |> Set.ofSeq

                    Expect.equal (componentsIn "TwoProjects.slnx.json") (set [ "App"; "Lib" ]) "the solution's projects"
                    Expect.equal (componentsIn "App_App.fsproj.json") (set [ "App"; "Lib" ]) "the project and what it references"))
        }
    ]
