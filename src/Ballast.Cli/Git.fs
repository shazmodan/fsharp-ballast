/// Shallow clones of the repositories batch mode analyses.
module Ballast.Cli.Git

open System
open System.Diagnostics

type CloneInfo = { Directory: string; Commit: string }

/// Environment variables for git. Settings go in through GIT_CONFIG_* so that nothing is on the command line
/// or in .git/config: no prompts or credential helpers, so a bad token fails instead of hanging; no symlinks,
/// so a repository cannot point the analysis outside its clone; no redirects, so the token stays with its
/// host. The token is an http.extraHeader scoped to the repository's own scheme, host and port.
let authEnvironment (token: string option) (url: string) : (string * string) list =
    let settings =
        [ "credential.helper", ""
          "core.symlinks", "false"
          "http.followRedirects", "false"
          match token, Uri.TryCreate(url, UriKind.Absolute) with
          | Some token, (true, uri) when uri.Scheme = Uri.UriSchemeHttps || uri.Scheme = Uri.UriSchemeHttp ->
              $"http.{uri.GetLeftPart UriPartial.Authority}/.extraHeader", "Authorization: " + Publish.basicAuthorization token
          | _ -> () ]

    [ "GIT_TERMINAL_PROMPT", "0"
      "GCM_INTERACTIVE", "never"
      "GIT_CONFIG_COUNT", string settings.Length
      for i, (key, value) in List.indexed settings do
          $"GIT_CONFIG_KEY_{i}", key
          $"GIT_CONFIG_VALUE_{i}", value ]

/// Replaces the token, and the header made from it, wherever they appear in text.
let redact (token: string option) (text: string) = Publish.redact (Option.toList token) text

/// How long one git command may run before it is stopped.
let private timeout = TimeSpan.FromMinutes 15.0

let private run (token: string option) (url: string) (workingDirectory: string option) (args: string list) =
    let info =
        ProcessStartInfo("git", RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false)

    workingDirectory |> Option.iter (fun directory -> info.WorkingDirectory <- directory)

    for arg in args do
        info.ArgumentList.Add arg

    for name, value in authEnvironment token url do
        info.Environment[name] <- value

    try
        use proc = Process.Start info
        let error = proc.StandardError.ReadToEndAsync()
        let output = proc.StandardOutput.ReadToEndAsync()

        if not (proc.WaitForExit timeout) then
            proc.Kill true
            Error $"git {List.head args} did not finish within {timeout.TotalMinutes} minutes."
        elif proc.ExitCode = 0 then
            Ok(output.Result.Trim())
        else
            Error $"git {List.head args} failed with exit code {proc.ExitCode}: {redact token (error.Result.Trim())}"
    with :? ComponentModel.Win32Exception as problem ->
        Error $"git could not be started; is it installed and on PATH? {problem.Message}"

/// Clones the newest commit of the branch (or the default branch) into target and reads its SHA.
let clone (token: string option) (url: string) (branch: string option) (target: string) : Result<CloneInfo, string> =
    let branchArgs =
        match branch with
        | Some branch -> [ "--branch"; branch ]
        | None -> []

    match Uri.TryCreate(url, UriKind.Absolute) with
    | true, uri when token.IsSome && uri.Scheme = Uri.UriSchemeHttp ->
        Error "the token is only sent over https; use an https URL for this repository."
    | true, _ ->
        run token url None ([ "clone"; "--quiet"; "--depth"; "1" ] @ branchArgs @ [ "--"; url; target ])
        |> Result.bind (fun _ -> run None url (Some target) [ "rev-parse"; "HEAD" ])
        |> Result.map (fun commit -> { Directory = target; Commit = commit })
    | _ -> Error "the clone URL is not a valid URL."
