module Ballast.Tests.ReportsTests

open System
open System.Text.Json
open Expecto
open Ballast.Cli

let private report source =
    { HtmlReportTests.report "functional" [ HtmlReportTests.row "App::Store" 0.0 0.1 0.75 None ] with
        Source = source }

[<Tests>]
let tests =
    testList "Reports JSON source" [
        test "a report without a source has no source property" {
            use document = JsonDocument.Parse(Reports.json true (report None))
            let found, _ = document.RootElement.TryGetProperty "source"
            Expect.isFalse found "no source property"
        }

        test "a report with a source describes the repository it came from" {
            let source: Reports.Source =
                { Project = "Project"
                  Repository = "Repo"
                  Url = "https://ado.example/Collection/Project/_git/Repo"
                  Branch = "main"
                  Commit = "0123abcd"
                  Solution = "src/App.sln"
                  AnalysedAt = DateTimeOffset(2026, 12, 13, 10, 30, 0, TimeSpan.Zero) }

            use document = JsonDocument.Parse(Reports.json true (report (Some source)))
            let element = document.RootElement.GetProperty "source"
            let text (name: string) = element.GetProperty(name).GetString()

            Expect.equal
                (text "project", text "repository", text "url", text "branch", text "commit", text "solution", text "analysedAt")
                ("Project", "Repo", "https://ado.example/Collection/Project/_git/Repo", "main", "0123abcd", "src/App.sln", "2026-12-13T10:30:00+00:00")
                "source"
        }
    ]
