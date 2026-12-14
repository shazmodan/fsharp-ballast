module Ballast.Tests.FilterTests

open Expecto
open Ballast.Cli
open Ballast.Cli.AzureDevOps

let private repository project name : Repository =
    { Id = $"{project}-{name}"
      Name = name
      Project = project
      RemoteUrl = $"https://ado.example/C/{project}/_git/{name}"
      DefaultBranch = Some "main"
      Disabled = false }

let private all =
    [ repository "Shop" "Orders"
      repository "Shop" "Shop-Web"
      repository "Shop" "Shop-Api"
      repository "Finance" "Billing"
      repository "Finance" "Common"
      repository "Shop" "Common" ]

let private names (selected: Filter.Selected) =
    selected.Selections |> List.map (fun s -> $"{s.Repository.Project}/{s.Repository.Name}")

let private parse json = Expect.wantOk (Filter.parse json) "parses"

[<Tests>]
let tests =
    testList "Filter" [
        test "without a filter every repository is selected, with no overrides" {
            let selected = Filter.select None all

            Expect.equal (names selected) [ "Shop/Orders"; "Shop/Shop-Web"; "Shop/Shop-Api"; "Finance/Billing"; "Finance/Common"; "Shop/Common" ] "all"
            Expect.isTrue (selected.Selections |> List.forall (fun s -> s.Path.IsNone && s.Branch.IsNone)) "no overrides"
        }

        test "names are case-insensitive globs and only matching repositories are selected" {
            let selected = Filter.select (Some(parse """[ { "name": "shop-*" }, { "name": "ORDERS" } ]""")) all
            Expect.equal (names selected) [ "Shop/Orders"; "Shop/Shop-Web"; "Shop/Shop-Api" ] "selected, in discovery order"
        }

        test "project tells apart repositories with the same name" {
            let selected = Filter.select (Some(parse """[ { "name": "Common", "project": "finance" } ]""")) all
            Expect.equal (names selected) [ "Finance/Common" ] "selected"
        }

        test "an entry's path and branch are carried to the repositories it selects, and the first matching entry wins" {
            let filter =
                parse """[ { "name": "Orders", "path": "src/Orders.sln", "branch": "release" }, { "name": "*", "branch": "other" } ]"""

            let selected = Filter.select (Some filter) all
            let orders = selected.Selections |> List.find (fun s -> s.Repository.Name = "Orders")
            let billing = selected.Selections |> List.find (fun s -> s.Repository.Name = "Billing")

            Expect.equal (orders.Path, orders.Branch) (Some "src/Orders.sln", Some "release") "first entry"
            Expect.equal (billing.Path, billing.Branch) (None, Some "other") "second entry"
        }

        test "an entry without wildcards that matches nothing is reported as not found" {
            let selected = Filter.select (Some(parse """[ { "name": "Ordres" }, { "name": "Orders" } ]""")) all

            Expect.equal (names selected) [ "Shop/Orders" ] "selected"
            Expect.equal selected.NotFound [ "Ordres" ] "not found"
            Expect.isEmpty selected.Unmatched "no unmatched wildcards"
        }

        test "an entry with wildcards that matches nothing is only noted" {
            let selected = Filter.select (Some(parse """[ { "name": "Legacy-*" }, { "name": "Orders" } ]""")) all

            Expect.isEmpty selected.NotFound "not found"
            Expect.equal selected.Unmatched [ "Legacy-*" ] "unmatched"
        }

        testList "invalid filters are rejected with a message naming the problem" [
            for label, json, expected in
                [ "missing name", """[ { "path": "a.sln" } ]""", "entry 0: \"name\" is missing"
                  "empty name", """[ { "name": "" } ]""", "entry 0: \"name\" is missing"
                  "path leaving the clone", """[ { "name": "R", "path": "../outside.sln" } ]""", "entry 0: \"path\" must be relative and stay inside the repository"
                  "rooted path", """[ { "name": "R", "path": "/etc/a.sln" } ]""", "entry 0: \"path\" must be relative and stay inside the repository"
                  "Windows rooted path", """[ { "name": "R", "path": "C:\\a.sln" } ]""", "entry 0: \"path\" must be relative and stay inside the repository"
                  "not a solution or project", """[ { "name": "R", "path": "src/readme.md" } ]""", "entry 0: \"path\" must be a .sln, .slnx, .fsproj or .csproj file"
                  "not JSON", "[ {", "not valid JSON"
                  "not an array", """{ "name": "x" }""", "must be a JSON array" ] do
                test label {
                    let error = Expect.wantError (Filter.parse json) "rejected"
                    Expect.stringContains error expected "message"
                }
        ]
    ]
