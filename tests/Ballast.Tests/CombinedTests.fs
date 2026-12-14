module Ballast.Tests.CombinedTests

open System
open System.Text.Json
open Expecto
open Ballast.Core
open Ballast.Cli
open Ballast.Cli.Batch

let private repository project name : AzureDevOps.Repository =
    { Id = name
      Name = name
      Project = project
      RemoteUrl = $"https://ado.example/C/{project}/_git/{name}"
      DefaultBranch = Some "main"
      Disabled = false }

let private selection project name : Filter.Selection =
    { Repository = repository project name
      Path = None
      Branch = None }

let private report =
    HtmlReportTests.report "functional" [ HtmlReportTests.row "App::Store" 0.0 0.1 0.75 (Some Pain) ]

let private solution name status reason analysed =
    { Solution = name
      Status = status
      Reason = reason
      Report = if analysed then Some report else None }

let private results: RepositoryResult list =
    [ { Selection = { selection "Shop" "Orders" with Branch = Some "release" }
        Commit = Some "0123abcd"
        Status = Failed
        Reason = None
        Solutions =
          [ solution "src/Orders.sln" Gated (Some "Components in a zone named by --fail-on-zone:\n  App::Store (pain)") true
            solution "Build.slnx" Failed (Some "Project Build has compile errors") false
            solution "Other.sln" Passed None true ] }
      { Selection = selection "Shop" "Docs"
        Commit = None
        Status = Skipped
        Reason = Some "no .sln or .slnx"
        Solutions = [] }
      { Selection = selection "Finance" "Billing"
        Commit = None
        Status = Failed
        Reason = Some "git clone failed with exit code 128"
        Solutions = [] } ]

let private info withRecommendations : Combined.RunInfo =
    { AdoUrl = "https://ado.example/C"
      AnalysedAt = DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero)
      Level = "namespace"
      Profile = "functional"
      DistanceThreshold = 0.5
      WithRecommendations = withRecommendations
      NotFound = [ "Ordres" ] }

let private render withRecommendations =
    JsonDocument.Parse(Combined.json id (info withRecommendations) results)

let private text (element: JsonElement) (name: string) =
    match element.GetProperty name with
    | value when value.ValueKind = JsonValueKind.Null -> None
    | value -> Some(value.GetString())

[<Tests>]
let tests =
    testList "Combined" [
        test "the document says what was analysed and how" {
            use document = render true
            let root = document.RootElement

            Expect.equal
                (text root "adoUrl", text root "analysedAt", text root "level", text root "profile", root.GetProperty("distanceThreshold").GetDouble())
                (Some "https://ado.example/C", Some "2026-12-14T08:00:00+00:00", Some "namespace", Some "functional", 0.5)
                "run"

            Expect.equal
                (root.GetProperty("notFound").EnumerateArray() |> Seq.map (fun e -> e.GetString()) |> List.ofSeq)
                [ "Ordres" ]
                "not found"
        }

        test "the summary counts repositories and solutions by status" {
            use document = render true
            let summary = document.RootElement.GetProperty "summary"
            let count (name: string) = summary.GetProperty(name).GetInt32()

            Expect.equal
                (count "repositories", count "solutions", count "ok", count "gate", count "failed", count "skipped")
                (3, 3, 1, 1, 2, 1)
                "repositories 3; solutions 3; ok Other; gate Orders; failed Build and Billing; skipped Docs"
        }

        test "each repository has its source, status and reason" {
            use document = render true
            let repositories = document.RootElement.GetProperty("repositories").EnumerateArray() |> List.ofSeq

            Expect.equal
                (repositories
                 |> List.map (fun r ->
                     text r "project", text r "repository", text r "url", text r "branch", text r "commit", text r "status", text r "reason"))
                [ Some "Shop", Some "Orders", Some "https://ado.example/C/Shop/_git/Orders", Some "release", Some "0123abcd", Some "failed", None
                  Some "Shop", Some "Docs", Some "https://ado.example/C/Shop/_git/Docs", Some "main", None, Some "skipped", Some "no .sln or .slnx"
                  Some "Finance", Some "Billing", Some "https://ado.example/C/Finance/_git/Billing", Some "main", None, Some "failed", Some "git clone failed with exit code 128" ]
                "repositories"
        }

        test "each solution has its status and reason, and the analysis when there is one" {
            use document = render true
            let orders = document.RootElement.GetProperty("repositories")[0]
            let solutions = orders.GetProperty("solutions").EnumerateArray() |> List.ofSeq

            Expect.equal
                (solutions |> List.map (fun s -> text s "solution", text s "status", text s "reason"))
                [ Some "src/Orders.sln", Some "gate", Some "Components in a zone named by --fail-on-zone:\n  App::Store (pain)"
                  Some "Build.slnx", Some "failed", Some "Project Build has compile errors"
                  Some "Other.sln", Some "ok", None ]
                "solutions"

            Expect.equal (solutions[1].GetProperty("components").ValueKind) JsonValueKind.Null "a failed solution has no components"
            Expect.equal (solutions[1].GetProperty("summary").ValueKind) JsonValueKind.Null "nor a summary"
        }

        test "an analysed solution has the same components, summary and recommendations as a single report" {
            use document = render true
            let analysed = (document.RootElement.GetProperty("repositories")[0]).GetProperty("solutions")[0]
            use single = JsonDocument.Parse(Reports.json true report)

            for name in [ "components"; "summary"; "recommendations" ] do
                // Compared without indentation, which differs with the depth in the document.
                let compact (element: JsonElement) = JsonSerializer.Serialize element
                Expect.equal (compact (analysed.GetProperty name)) (compact (single.RootElement.GetProperty name)) name
        }

        test "recommendations are left out with --no-recommendations" {
            use document = render false
            let analysed = (document.RootElement.GetProperty("repositories")[0]).GetProperty("solutions")[0]
            let found, _ = analysed.TryGetProperty "recommendations"
            Expect.isFalse found "no recommendations"
        }

        test "strings from the server cannot break the document, leak a secret or carry markup" {
            let hostile =
                { Selection =
                    { selection "Shop" "Orders\uD800<script>s3cret</script>" with
                        Repository =
                            { repository "Shop" "x" with
                                Name = "Orders\uD800<script>s3cret</script>"
                                RemoteUrl = "https://me:s3cret@ado.example/C/Shop/_git/Orders?token=abc#frag" } }
                  Commit = None
                  Status = Skipped
                  Reason = Some "no .sln or .slnx"
                  Solutions = [] }

            let hostileInfo = { info true with AdoUrl = "https://ado.example/C?sig=abc#frag" }
            let text = Combined.json (fun s -> s.Replace("s3cret", "***")) hostileInfo [ hostile ]

            Expect.isFalse (text.Contains "s3cret") "redacted everywhere"
            Expect.isFalse (text.Contains "<script>") "markup escaped"
            Expect.isFalse (text.Contains "abc") "no query"
            Expect.isFalse (text.Contains "frag") "no fragment"
            Expect.isFalse (text.Contains "me:") "no user info"

            use document = JsonDocument.Parse text
            let repository = document.RootElement.GetProperty("repositories")[0]
            Expect.equal (document.RootElement.GetProperty("adoUrl").GetString()) "https://ado.example/C" "ado url"
            Expect.equal (repository.GetProperty("url").GetString()) "https://ado.example/C/Shop/_git/Orders" "clone url"
            Expect.equal (repository.GetProperty("repository").GetString()) "Orders\uFFFD<script>***</script>" "a lone surrogate becomes U+FFFD"
        }

        test "component names from an analysed repository are cleaned too" {
            let hostileReport =
                HtmlReportTests.report "functional" [ HtmlReportTests.row "App::Bad\uDC00s3cret" 0.0 0.1 0.75 (Some Pain) ]

            let result =
                { List.head results with
                    Status = Passed
                    Solutions = [ { solution "App.sln" Passed None true with Report = Some hostileReport } ] }

            let text = Combined.json (fun s -> s.Replace("s3cret", "***")) (info true) [ result ]
            use document = JsonDocument.Parse text
            let components = ((document.RootElement.GetProperty("repositories")[0]).GetProperty("solutions")[0]).GetProperty("components")

            Expect.equal (components[0].GetProperty("name").GetString()) "App::Bad\uFFFD***" "cleaned"
        }

        test "each repository and the whole run have a balance score over their components" {
            let row name nc penalty =
                { HtmlReportTests.row name 0.0 0.0 0.0 None with Nc = nc; Penalty = Some penalty }

            let analysed name rows =
                { solution name Passed None true with Report = Some(HtmlReportTests.report "functional" rows) }

            let repositoryWith name solutions =
                { List.head results with
                    Selection = selection "Shop" name
                    Status = Passed
                    Solutions = solutions }

            let scored =
                // Shared appears in both of Orders' solutions and counts once for each: 100 * (1 - 4/7).
                [ repositoryWith "Orders" [ analysed "A.sln" [ row "Shared" 2 1.0; row "Api" 2 0.0 ]
                                            analysed "B.sln" [ row "Shared" 2 1.0; row "Cli" 1 0.0 ]
                                            solution "C.sln" Failed (Some "compile errors") false ]
                  repositoryWith "Billing" [ analysed "Billing.sln" [ row "Shared" 5 0.0 ] ]
                  List.item 1 results ] // Docs, skipped

            use document = JsonDocument.Parse(Combined.json id (info true) scored)
            let root = document.RootElement
            let score (element: JsonElement) =
                match element.GetProperty "balanceScore" with
                | value when value.ValueKind = JsonValueKind.Null -> None
                | value -> Some(value.GetInt32())

            Expect.equal
                (root.GetProperty("repositories").EnumerateArray() |> Seq.map score |> List.ofSeq)
                [ Some 43; Some 100; None ]
                "per repository; none without an analysed solution"

            // Every repository's components, Billing's Shared included: 100 * (1 - 4/12).
            Expect.equal (score (root.GetProperty "summary")) (Some 67) "whole run"
        }
    ]
