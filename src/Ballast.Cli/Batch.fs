/// Azure DevOps mode: for each selected repository, find its solutions, clone it once, then analyse each
/// solution. The results go into one combined document (see Combined).
module Ballast.Cli.Batch

open System
open System.IO
open Ballast.Cli.Filter

/// The steps of one repository's run, passed in so that the order and error handling can be tested alone.
type Steps =
    { /// The solutions to analyse when the filter gives no path, relative to the repository root.
      ListSolutions: Selection -> Result<string list, string>
      Clone: Selection -> string -> Result<Git.CloneInfo, string>
      /// Analyses a project or solution and returns the report with a line per component that trips a gate.
      Analyse: string -> Result<Reports.Report * string list, string> }

type Status =
    | Passed
    | Gated
    | Failed
    | Skipped

type SolutionResult =
    { Solution: string
      Status: Status
      /// Why it failed, or which components tripped a gate.
      Reason: string option
      /// The analysis, for a solution that passed or tripped a gate.
      Report: Reports.Report option }

type RepositoryResult =
    { Selection: Selection
      /// The cloned commit, once the repository has been cloned.
      Commit: string option
      /// The worst status of its solutions, or Failed or Skipped when no solution was analysed.
      Status: Status
      /// Why the repository failed or was skipped before any solution was analysed.
      Reason: string option
      Solutions: SolutionResult list }

let private worst statuses =
    if List.contains Failed statuses then Failed
    elif List.contains Gated statuses then Gated
    else Passed

/// The exit code for a run: 2 if any repository or solution failed, otherwise 1 if any tripped a gate,
/// otherwise 0.
let exitCode (results: RepositoryResult list) =
    match results |> List.map (fun r -> r.Status) |> worst with
    | Failed -> 2
    | Gated -> 1
    | _ -> 0

/// The file that marks a folder as a clone this tool made, kept inside .git so it is not analysed.
let private marker (directory: string) = Path.Combine(directory, ".git", "fsharp-ballast-clone")

/// Deletes a folder, clearing the read-only flag git puts on object files, without following links or
/// junctions out of it. Failures are ignored.
let private deleteDirectory (directory: string) =
    try
        if Directory.Exists directory then
            let options =
                EnumerationOptions(RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint)

            for file in Directory.GetFiles(directory, "*", options) do
                File.SetAttributes(file, FileAttributes.Normal)

            Directory.Delete(directory, true)
    with
    | :? IOException
    | :? UnauthorizedAccessException -> ()

/// The selection's clone folder name, <project>_<repo> made safe.
let private folderName (selection: Selection) =
    $"{Names.safe selection.Repository.Project}_{Names.safe selection.Repository.Name}"

/// The selection's clone folder, which must be a direct child of root so that deleting it can touch nothing
/// else.
let private cloneFolder (root: string) (selection: Selection) =
    let name = folderName selection
    let target = Path.GetFullPath(Path.Combine(root, name))
    let root = Path.TrimEndingDirectorySeparator(Path.GetFullPath root)

    if Names.usable name
       && String.Equals(Path.TrimEndingDirectorySeparator(Path.GetDirectoryName target), root, StringComparison.OrdinalIgnoreCase) then
        Ok target
    else
        Error $"\"{name}\" does not give a folder inside {root}."

/// Checks the solutions before anything is cloned: each must stay inside the repository.
let private checkSolutions (solutions: string list) : Result<string list, string> =
    match solutions |> List.tryFind (Names.staysInside >> not) with
    | Some path -> Error $"the solution path {path} is outside the repository."
    | None -> Ok solutions

/// Runs a step, turning an exception into an error so that it fails only this repository.
let private attempt (step: unit -> Result<'a, string>) =
    try
        step ()
    with problem ->
        Error problem.Message

/// Writes progress. Everything printed may hold names and messages from the server or the repositories, so
/// each part is redacted and made printable.
type private Reporter(secrets: string list, stdout: TextWriter, stderr: TextWriter) =
    let clean (text: string) = Names.printable (Publish.redact secrets text)

    member _.Ok(label: string) = stdout.WriteLine $"{clean label}: OK"
    member _.Skipped(label: string, reason: string) = stdout.WriteLine $"{clean label}: SKIPPED: {clean reason}"

    member _.Gated(label: string, lines: string list) =
        stdout.WriteLine $"{clean label}: GATE"
        stderr.WriteLine $"{clean label}:"

        for line in lines do
            stderr.WriteLine(clean line)

    member _.Failed(label: string, message: string) =
        stderr.WriteLine $"{clean label}: FAILED: {clean message}"

let private analyseSolution (steps: Steps) (report: Reporter) (redact: string -> string) (label: string) (clone: Git.CloneInfo) (solution: string) =
    let label = $"{label} {solution}"

    match attempt (fun () -> steps.Analyse(Path.Combine(clone.Directory, solution))) with
    | Ok(analysis, []) ->
        report.Ok label

        { Solution = solution
          Status = Passed
          Reason = None
          Report = Some analysis }
    | Ok(analysis, lines) ->
        report.Gated(label, lines)

        { Solution = solution
          Status = Gated
          Reason = Some(redact (String.concat "\n" lines))
          Report = Some analysis }
    | Error message ->
        report.Failed(label, message)

        { Solution = solution
          Status = Failed
          Reason = Some(redact message)
          Report = None }

let private runOne
    (steps: Steps)
    (report: Reporter)
    (redact: string -> string)
    (root: string)
    (keep: bool)
    (selection: Selection, collision: string option)
    : RepositoryResult =
    let label = $"{selection.Repository.Project}/{selection.Repository.Name}"

    let ended status (reason: string) =
        match status with
        | Skipped -> report.Skipped(label, reason)
        | _ -> report.Failed(label, reason)

        { Selection = selection
          Commit = None
          Status = status
          Reason = Some(redact reason)
          Solutions = [] }

    let solutions () =
        match selection.Path with
        | Some path -> Ok [ path ]
        | None -> attempt (fun () -> steps.ListSolutions selection) |> Result.bind checkSolutions

    match collision with
    | Some first -> ended Failed $"its folder name {folderName selection} is also used by {first}."
    | None when selection.Repository.Disabled -> ended Skipped "disabled"
    | None when selection.Repository.DefaultBranch.IsNone && selection.Branch.IsNone -> ended Skipped "empty"
    | None ->

    match solutions (), cloneFolder root selection with
    | Error message, _
    | _, Error message -> ended Failed message
    | Ok [], _ -> ended Skipped "no .sln or .slnx"
    | Ok _, Ok target when Directory.Exists target && not (File.Exists(marker target)) ->
        ended
            Failed
            $"the folder {target} exists and was not made by fsharp-ballast, or a clone into it was interrupted; it is left alone. Delete it to analyse this repository."
    | Ok solutions, Ok target ->
        // A clone kept in --work-dir by an earlier run is replaced.
        deleteDirectory target

        try
            let cloned =
                attempt (fun () ->
                    steps.Clone selection target
                    |> Result.map (fun clone ->
                        Directory.CreateDirectory(Path.GetDirectoryName(marker target)) |> ignore
                        File.WriteAllText(marker target, "")
                        clone))

            match cloned with
            | Error message ->
                // A clone that failed part-way would otherwise block the next run into --work-dir.
                deleteDirectory target
                ended Failed message
            | Ok clone ->
                let results = solutions |> List.map (analyseSolution steps report redact label clone)

                { Selection = selection
                  Commit = Some clone.Commit
                  Status = results |> List.map (fun r -> r.Status) |> worst
                  Reason = None
                  Solutions = results }
        finally
            if not keep then
                deleteDirectory target

/// Each selection with the repository that already uses its folder name, if any. Names are made safe and
/// compared without case, so different names can share a folder; all but the first are refused. Skipped
/// repositories claim no name.
let private withCollisions (selections: Selection list) =
    let firstUser = Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)

    [ for selection in selections do
          let name = folderName selection
          let label = $"{selection.Repository.Project}/{selection.Repository.Name}"
          let skipped = selection.Repository.Disabled || (selection.Repository.DefaultBranch.IsNone && selection.Branch.IsNone)

          match firstUser.TryGetValue name with
          | _ when skipped -> selection, None
          | true, first -> selection, Some first
          | _ ->
              firstUser[name] <- label
              selection, None ]

/// Runs every selection and returns a result for each. The secrets are removed from every message, on the
/// console and in the results. Clones go under workDir and are kept, or under a temporary folder that is
/// deleted.
let run
    (steps: Steps)
    (secrets: string list)
    (workDir: string option)
    (selections: Selection list)
    (stdout: TextWriter)
    (stderr: TextWriter)
    : RepositoryResult list =
    let root =
        workDir
        |> Option.defaultWith (fun () -> Path.Combine(Path.GetTempPath(), "fsharp-ballast", Guid.NewGuid().ToString "N"))

    Directory.CreateDirectory root |> ignore
    let report = Reporter(secrets, stdout, stderr)

    try
        withCollisions selections
        |> List.map (runOne steps report (Publish.redact secrets) root workDir.IsSome)
    finally
        if workDir.IsNone then
            deleteDirectory root
