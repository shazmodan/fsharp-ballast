module Ballast.Tests.BatchTests

open System.IO
open System.Text.Json
open Expecto
open Ballast.Cli
open Ballast.Cli.AzureDevOps
open Ballast.Cli.Filter

let private selection name : Selection =
    { Repository =
        { Id = name
          Name = name
          Project = "Shop"
          RemoteUrl = $"https://ado.example/C/Shop/_git/{name}"
          DefaultBranch = Some "main"
          Disabled = false }
      Path = None
      Branch = None }

let private emptyReport = HtmlReportTests.report "functional" []

type private Outcome =
    { ExitCode: int
      Output: string
      Errors: string
      Results: Batch.RepositoryResult list
      Cloned: string list }

/// A fake world. Repositories have the solutions in `solutions` (default one, App.sln); a repository named
/// "NoClone" fails to clone, "Throws" throws while analysing, "Echo" fails to clone with the token in the
/// message, "Command" fails with a logging command in the message, "Undiscoverable" fails to list its files.
/// A solution named Gated.sln trips a gate and Broken.sln fails to analyse.
let private runBatchIn workDir (solutions: Map<string, string list>) (selections: Selection list) =
    let cloned = ResizeArray()

    let steps: Batch.Steps =
        { ListSolutions =
            fun s ->
                if s.Repository.Name = "Undiscoverable" then
                    Error "listing the files failed with 500"
                else
                    Ok(solutions |> Map.tryFind s.Repository.Name |> Option.defaultValue [ "App.sln" ])
          Clone =
            fun s target ->
                if s.Repository.Name = "NoClone" then
                    Error "git clone failed with exit code 128: repository not found"
                elif s.Repository.Name = "Echo" then
                    Error("git clone failed: server echoed s3cret and " + Publish.basicAuthorization "s3cret")
                elif s.Repository.Name = "Command" then
                    Error "server said ##vso[task.setvariable variable=x]y"
                elif s.Repository.Name = "MarkerBlocked" then
                    // A folder where the marker file goes makes writing the marker fail.
                    Directory.CreateDirectory(Path.Combine(target, ".git", "fsharp-ballast-clone")) |> ignore
                    Ok { Directory = target; Commit = "c0ffee" }
                elif s.Repository.Name = "PartialClone" then
                    Directory.CreateDirectory(Path.Combine(target, "half")) |> ignore
                    Error "git clone failed part-way"
                elif Directory.Exists target && not (Seq.isEmpty (Directory.EnumerateFileSystemEntries target)) then
                    Error $"git clone failed: destination path '{target}' already exists and is not an empty directory"
                else
                    Directory.CreateDirectory target |> ignore
                    cloned.Add s.Repository.Name
                    Ok { Directory = target; Commit = "c0ffee" }
          Analyse =
            fun path ->
                match Path.GetFileName path with
                | _ when path.Contains "Throws" -> failwith "MSBuild blew up"
                | "Broken.sln" -> Error "Project Broken has compile errors"
                | "Gated.sln" -> Ok(emptyReport, [ "  Gated::Core (D = 0.900)" ])
                | _ -> Ok(emptyReport, []) }

    use output = new StringWriter()
    use errors = new StringWriter()
    let results = Batch.run steps [ "s3cret" ] workDir selections output errors

    { ExitCode = Batch.exitCode results
      Output = output.ToString()
      Errors = errors.ToString()
      Results = results
      Cloned = List.ofSeq cloned }

let private runBatch solutions names = runBatchIn None solutions (names |> List.map selection)

/// (repository, solution) for each solution that was analysed.
let private publishedPairs outcome =
    [ for repository in outcome.Results do
          for solution in repository.Solutions do
              if solution.Report.IsSome then
                  repository.Selection.Repository.Name, solution.Solution ]

let private statuses outcome =
    outcome.Results |> List.map (fun r -> r.Selection.Repository.Name, r.Status, r.Reason)

[<Tests>]
let tests =
    testList "Batch" [
        test "each solution in a repository gives its own report, from one clone" {
            let outcome = runBatch (Map [ "Orders", [ "Build.slnx"; "src/Orders.sln" ] ]) [ "Orders"; "Billing" ]

            Expect.equal outcome.ExitCode 0 $"exit code, errors: {outcome.Errors}"
            Expect.equal (publishedPairs outcome) [ "Orders", "Build.slnx"; "Orders", "src/Orders.sln"; "Billing", "App.sln" ] "published"
            Expect.equal outcome.Cloned [ "Orders"; "Billing" ] "one clone each"
            Expect.stringContains outcome.Output "Shop/Orders src/Orders.sln: OK" "progress"
        }

        test "each repository's result has its commit, status and solutions" {
            let outcome = runBatch (Map [ "Orders", [ "App.sln"; "Gated.sln"; "Broken.sln" ] ]) [ "Orders"; "Docs"; "NoClone" ]
            let solutionsOf name = (outcome.Results |> List.find (fun r -> r.Selection.Repository.Name = name)).Solutions

            Expect.equal
                (outcome.Results |> List.map (fun r -> r.Selection.Repository.Name, r.Commit, r.Status))
                [ "Orders", Some "c0ffee", Batch.Failed; "Docs", Some "c0ffee", Batch.Passed; "NoClone", None, Batch.Failed ]
                "repositories"

            Expect.equal
                (solutionsOf "Orders" |> List.map (fun s -> s.Solution, s.Status, s.Reason, s.Report.IsSome))
                [ "App.sln", Batch.Passed, None, true
                  "Gated.sln", Batch.Gated, Some "  Gated::Core (D = 0.900)", true
                  "Broken.sln", Batch.Failed, Some "Project Broken has compile errors", false ]
                "solutions"
        }

        test "a repository without solutions is skipped, not cloned, and does not fail the run" {
            let outcome = runBatch (Map [ "Docs", [] ]) [ "Docs"; "Orders" ]

            Expect.equal outcome.ExitCode 0 "exit code"
            Expect.stringContains outcome.Output "Shop/Docs: SKIPPED: no .sln or .slnx" "progress"
            Expect.equal outcome.Cloned [ "Orders" ] "only Orders cloned"
            Expect.equal (statuses outcome |> List.head) ("Docs", Batch.Skipped, Some "no .sln or .slnx") "in the result"
        }

        test "a filter path is analysed instead of the solutions found" {
            let outcome =
                runBatchIn None (Map [ "Orders", [ "Other.sln" ] ]) [ { selection "Orders" with Path = Some "src/Orders.fsproj" } ]

            Expect.equal (publishedPairs outcome) [ "Orders", "src/Orders.fsproj" ] "analysed"
        }

        test "a repository whose files cannot be listed fails and the rest continue" {
            let outcome = runBatch Map.empty [ "Undiscoverable"; "Orders" ]

            Expect.equal outcome.ExitCode 2 "exit code"
            Expect.stringContains outcome.Errors "Shop/Undiscoverable: FAILED: listing the files failed with 500" "failure"
            Expect.equal (publishedPairs outcome) [ "Orders", "App.sln" ] "published"
        }

        test "a repository that fails to clone is reported, the rest are still published, and the exit code is 2" {
            let outcome = runBatch Map.empty [ "Orders"; "NoClone"; "Billing" ]

            Expect.equal outcome.ExitCode 2 "exit code"
            Expect.equal (publishedPairs outcome) [ "Orders", "App.sln"; "Billing", "App.sln" ] "published"
            Expect.stringContains outcome.Errors "Shop/NoClone: FAILED: git clone failed" "failure"
            Expect.equal (List.item 1 (statuses outcome)) ("NoClone", Batch.Failed, Some "git clone failed with exit code 128: repository not found") "in the result"
        }

        test "the worst outcome of a repository's solutions decides the exit code" {
            let gated = runBatch (Map [ "Orders", [ "App.sln"; "Gated.sln" ] ]) [ "Orders" ]
            Expect.equal gated.ExitCode 1 "a gate gives 1"
            Expect.stringContains gated.Output "Shop/Orders Gated.sln: GATE" "progress"
            Expect.stringContains gated.Errors "Gated::Core (D = 0.900)" "gate details"
            Expect.equal (publishedPairs gated) [ "Orders", "App.sln"; "Orders", "Gated.sln" ] "a gated solution is still analysed"

            let broken = runBatch (Map [ "Orders", [ "Gated.sln"; "Broken.sln"; "App.sln" ] ]) [ "Orders" ]
            Expect.equal broken.ExitCode 2 "a failure gives 2"
            Expect.stringContains broken.Errors "Shop/Orders Broken.sln: FAILED: Project Broken has compile errors" "failure"
            Expect.equal (publishedPairs broken) [ "Orders", "Gated.sln"; "Orders", "App.sln" ] "the other solutions are still analysed"
        }

        test "a step that throws fails only that repository" {
            let outcome = runBatch Map.empty [ "Throws"; "Orders" ]

            Expect.equal outcome.ExitCode 2 "exit code"
            Expect.equal (publishedPairs outcome) [ "Orders", "App.sln" ] "published"
            Expect.stringContains outcome.Errors "MSBuild blew up" "failure"
        }

        test "no failure message shows a token, on the console or in the result" {
            let outcome = runBatch Map.empty [ "Echo" ]

            Expect.equal outcome.ExitCode 2 "exit code"
            Expect.stringContains outcome.Errors "Shop/Echo: FAILED: git clone failed" "failure"
            let reason = (List.head outcome.Results).Reason |> Option.defaultValue ""

            for text in [ outcome.Output + outcome.Errors; reason ] do
                Expect.isFalse (text.Contains "s3cret") "no token"
                Expect.isFalse (text.Contains(Publish.basicAuthorization "s3cret")) "no header"
        }

        test "a failure message cannot issue an Azure Pipelines logging command" {
            let outcome = runBatch Map.empty [ "Command" ]

            Expect.isFalse (outcome.Errors.Contains "##vso[") "no logging command"
            Expect.stringContains outcome.Errors "task.setvariable" "the message is still shown"
        }

        test "a second run into the same --work-dir replaces the earlier clones" {
            GitTests.withTempDirectory (fun workDir ->
                let earlier = Path.Combine(workDir, "Shop_Orders")
                Directory.CreateDirectory(Path.Combine(earlier, ".git")) |> ignore
                File.WriteAllText(Path.Combine(earlier, "left-over.txt"), "from the last run")
                File.WriteAllText(Path.Combine(earlier, ".git", "fsharp-ballast-clone"), "")

                let outcome = runBatchIn (Some workDir) Map.empty [ selection "Orders" ]

                Expect.equal outcome.ExitCode 0 $"exit code, errors: {outcome.Errors}"
                Expect.isFalse (File.Exists(Path.Combine(earlier, "left-over.txt"))) "old clone replaced"
                Expect.isTrue (Directory.Exists earlier) "new clone kept")
        }

        test "a work folder given with a trailing separator still holds the clones" {
            GitTests.withTempDirectory (fun workDir ->
                let outcome = runBatchIn (Some(workDir + string Path.DirectorySeparatorChar)) Map.empty [ selection "Orders" ]
                Expect.equal outcome.ExitCode 0 $"exit code, errors: {outcome.Errors}"
                Expect.isTrue (Directory.Exists(Path.Combine(workDir, "Shop_Orders"))) "clone kept")
        }

        test "a folder in --work-dir that the tool did not make is left alone and the repository fails" {
            GitTests.withTempDirectory (fun workDir ->
                let someone = Path.Combine(workDir, "Shop_Orders")
                Directory.CreateDirectory someone |> ignore
                File.WriteAllText(Path.Combine(someone, "important.txt"), "keep me")

                let outcome = runBatchIn (Some workDir) Map.empty [ selection "Orders" ]

                Expect.equal outcome.ExitCode 2 "exit code"
                Expect.stringContains outcome.Errors "was not made by fsharp-ballast" "says why"
                Expect.isTrue (File.Exists(Path.Combine(someone, "important.txt"))) "left alone")
        }

        test "disabled and empty repositories are skipped" {
            let disabled = selection "Old"
            let empty = selection "Empty"

            let outcome =
                runBatchIn
                    None
                    Map.empty
                    [ { disabled with Repository = { disabled.Repository with Disabled = true } }
                      { empty with Repository = { empty.Repository with DefaultBranch = None } } ]

            Expect.equal outcome.ExitCode 0 "exit code"
            Expect.stringContains outcome.Output "Shop/Old: SKIPPED: disabled" "disabled"
            Expect.stringContains outcome.Output "Shop/Empty: SKIPPED: empty" "empty"
            Expect.isEmpty outcome.Cloned "nothing cloned"
        }

        test "a solution path that leaves the clone fails the repository before it is cloned" {
            for path in [ "../outside.sln"; "C:/outside.sln"; "a/..\\..\\outside.sln" ] do
                let outcome = runBatch (Map [ "Orders", [ path ] ]) [ "Orders" ]
                Expect.equal outcome.ExitCode 2 $"exit code for {path}"
                Expect.stringContains outcome.Errors "outside the repository" $"says why for {path}"
                Expect.isEmpty outcome.Cloned $"not cloned for {path}"
        }

        test "names from the server cannot break a line or issue a logging command" {
            let outcome = runBatch (Map [ "Orders", [ "x\n##vso[task.prependpath]/tmp\n.sln"; "Gated.sln" ] ]) [ "Orders" ]
            let lines = (outcome.Output + outcome.Errors).Split('\n') |> Array.map (fun line -> line.TrimEnd '\r')

            Expect.isFalse (lines |> Array.exists (fun line -> line.StartsWith "##")) "no logging command"
            Expect.stringContains outcome.Output "Shop/Orders x?# #vso[task.prependpath]/tmp?.sln: OK" "shown safely"
        }

        test "repositories whose folder names would collide fail instead of overwriting each other" {
            let outcome = runBatch Map.empty [ "a b"; "a_b"; "Orders" ]

            Expect.equal outcome.ExitCode 2 "exit code"
            Expect.equal (publishedPairs outcome) [ "a b", "App.sln"; "Orders", "App.sln" ] "the first one and the rest are published"
            Expect.stringContains outcome.Errors "Shop/a_b: FAILED: its folder name Shop_a_b is also used by Shop/a b" "says why"
        }

        test "a clone that fails part-way leaves no folder that would block the next run" {
            GitTests.withTempDirectory (fun workDir ->
                let first = runBatchIn (Some workDir) Map.empty [ selection "PartialClone" ]
                Expect.equal first.ExitCode 2 "the clone fails"
                Expect.isFalse (Directory.Exists(Path.Combine(workDir, "Shop_PartialClone"))) "nothing left behind")
        }

        test "repository names that differ only by a trailing dot share a folder, so the second fails" {
            let outcome = runBatch Map.empty [ "a"; "a." ]
            Expect.equal outcome.ExitCode 2 "exit code"
            Expect.stringContains outcome.Errors "Shop/a.: FAILED: its folder name" "says why"
        }

        test "a skipped repository does not claim a folder name" {
            let disabled = selection "a b"
            let outcome = runBatchIn None Map.empty [ { disabled with Repository = { disabled.Repository with Disabled = true } }; selection "a_b" ]

            Expect.equal outcome.ExitCode 0 $"exit code, errors: {outcome.Errors}"
            Expect.equal (publishedPairs outcome) [ "a_b", "App.sln" ] "the enabled one is published"
        }

        test "a marker that cannot be written fails only that repository" {
            let outcome = runBatch Map.empty [ "MarkerBlocked"; "Orders" ]

            Expect.equal outcome.ExitCode 2 "exit code"
            Expect.stringContains outcome.Errors "Shop/MarkerBlocked: FAILED" "failure"
            Expect.equal (publishedPairs outcome) [ "Orders", "App.sln" ] "the rest continue"
        }
    ]
