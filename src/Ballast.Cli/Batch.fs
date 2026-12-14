/// Azure DevOps mode: for each selected repository, find its solutions, clone it once, then analyse and
/// publish each solution.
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
      Analyse: string -> Result<Reports.Report * string list, string>
      Render: Reports.Report -> string
      /// Publishes the JSON report of one solution.
      Publish: Selection -> Git.CloneInfo -> string -> string -> Result<unit, string> }

type private Outcome =
    | Passed
    | Gated
    | Failed

let private worst outcomes =
    if List.contains Failed outcomes then Failed
    elif List.contains Gated outcomes then Gated
    else Passed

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

/// Checks the solutions before anything is cloned: each must stay inside the repository, and no two may share
/// a report name.
let private checkSolutions (solutions: string list) : Result<string list, string> =
    match solutions |> List.tryFind (Names.staysInside >> not) with
    | Some path -> Error $"the solution path {path} is outside the repository."
    | None ->
        let clash =
            solutions
            |> List.groupBy (fun solution -> (Publish.reportFileName solution).ToUpperInvariant())
            |> List.tryFind (fun (_, group) -> group.Length > 1)

        match clash with
        | Some(_, group) -> Error $"""{String.Join(" and ", group)} would have the same report name."""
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

let private analyseSolution (steps: Steps) (report: Reporter) (label: string) (selection: Selection) (clone: Git.CloneInfo) (solution: string) =
    let label = $"{label} {solution}"

    let result =
        attempt (fun () ->
            steps.Analyse(Path.Combine(clone.Directory, solution))
            |> Result.bind (fun (analysis, gateLines) ->
                let source: Reports.Source =
                    { Project = selection.Repository.Project
                      Repository = selection.Repository.Name
                      Url = selection.Repository.RemoteUrl
                      Branch =
                        selection.Branch
                        |> Option.orElse selection.Repository.DefaultBranch
                        |> Option.defaultValue ""
                      Commit = clone.Commit
                      Solution = solution
                      AnalysedAt = DateTimeOffset.UtcNow }

                steps.Publish selection clone solution (steps.Render { analysis with Source = Some source })
                |> Result.map (fun () -> gateLines)))

    match result with
    | Ok [] ->
        report.Ok label
        Passed
    | Ok lines ->
        report.Gated(label, lines)
        Gated
    | Error message ->
        report.Failed(label, message)
        Failed

let private runOne (steps: Steps) (report: Reporter) (root: string) (keep: bool) (selection: Selection, collision: string option) =
    let label = $"{selection.Repository.Project}/{selection.Repository.Name}"

    let solutions () =
        match selection.Path with
        | Some path -> Ok [ path ]
        | None -> attempt (fun () -> steps.ListSolutions selection) |> Result.bind checkSolutions

    match collision with
    | Some first ->
        report.Failed(label, $"its folder name {folderName selection} is also used by {first}.")
        Failed
    | None when selection.Repository.Disabled ->
        report.Skipped(label, "disabled")
        Passed
    | None when selection.Repository.DefaultBranch.IsNone && selection.Branch.IsNone ->
        report.Skipped(label, "empty")
        Passed
    | None ->

    match solutions (), cloneFolder root selection with
    | Error message, _
    | _, Error message ->
        report.Failed(label, message)
        Failed
    | Ok [], _ ->
        report.Skipped(label, "no .sln or .slnx")
        Passed
    | Ok _, Ok target when Directory.Exists target && not (File.Exists(marker target)) ->
        report.Failed(label, $"the folder {target} exists and was not made by fsharp-ballast, or a clone into it was interrupted; it is left alone. Delete it to analyse this repository.")
        Failed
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
                report.Failed(label, message)
                Failed
            | Ok clone -> solutions |> List.map (analyseSolution steps report label selection clone) |> worst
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

/// Runs every selection and returns the exit code: 2 if any repository or solution failed, otherwise 1 if any
/// tripped a gate, otherwise 0. The secrets are removed from every failure message. Clones go under workDir
/// and are kept, or under a temporary folder that is deleted.
let run
    (steps: Steps)
    (secrets: string list)
    (workDir: string option)
    (selections: Selection list)
    (stdout: TextWriter)
    (stderr: TextWriter)
    : int =
    let root =
        workDir
        |> Option.defaultWith (fun () -> Path.Combine(Path.GetTempPath(), "fsharp-ballast", Guid.NewGuid().ToString "N"))

    Directory.CreateDirectory root |> ignore
    let report = Reporter(secrets, stdout, stderr)

    try
        match withCollisions selections |> List.map (runOne steps report root workDir.IsSome) |> worst with
        | Failed -> 2
        | Gated -> 1
        | Passed -> 0
    finally
        if workDir.IsNone then
            deleteDirectory root
