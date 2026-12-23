module Ballast.Tests.CompareCliTests

open System.IO
open System.Text.Json
open Expecto
open Ballast.Cli
open Ballast.Tests.Fixtures

let private run (args: string list) =
    use output = new StringWriter()
    use errors = new StringWriter()
    let code = Cli.run (Array.ofList args) output errors
    code, output.ToString(), errors.ToString()

let private succeeds args =
    let code, output, errors = run args
    Expect.equal (code, errors) (0, "") output
    output

/// Facts of the fixture, and then an effect in a module that Fixture.App uses.
let private withChange (work: string -> string -> unit) =
    withFixture "FSharpFacts" (fun directory ->
        let project = Path.Combine(directory, "FSharpFacts.fsproj")
        let facts = Path.Combine(directory, "base.json")
        succeeds [ project; "--facts"; facts ] |> ignore
        let source = Path.Combine(directory, "Facts.fs")

        File.WriteAllText(
            source,
            (File.ReadAllText source).ReplaceLineEndings("\n").Replace(
                "    let mutable cache = \"\"\n",
                "    let mutable cache = \"\"\n    let save (path: string) = File.WriteAllText(path, cache)\n"
            )
        )

        work project facts)

[<Tests>]
let tests =
    testSequencedGroup MsBuildGroup
    <| testList "Compare on the command line" [
        test "a new effect is a warning, and fails the command only with --fail-on-warning" {
            withChange (fun project facts ->
                let output = succeeds [ project; "--no-restore"; "--compare"; facts ]
                Expect.stringContains output "Facts.fs(14): warning BAL001: Fixture.Store.Files.save uses System.IO.File" "the line"
                Expect.stringContains output "1 warning" "the sum"

                let code, _, errors = run [ project; "--no-restore"; "--compare"; facts; "--fail-on-warning" ]
                Expect.equal code 1 errors
                Expect.stringContains errors "--fail-on-warning" "says why")
        }

        test "a solution compared with its own facts has no findings" {
            withFixture "MixedChain" (fun directory ->
                let solution = Path.Combine(directory, "MixedChain.slnx")
                let facts = Path.Combine(directory, "base.json")
                succeeds [ solution; "--facts"; facts ] |> ignore

                Expect.stringContains
                    (succeeds [ solution; "--no-restore"; "--compare"; facts; "--fail-on-warning" ])
                    "0 warnings, 0 notes"
                    "nothing")
        }

        test "JSON and SARIF have the finding with its place" {
            withChange (fun project facts ->
                let next = facts + ".next"
                use json = JsonDocument.Parse(succeeds [ project; "--no-restore"; "--compare"; facts; "--format"; "json" ])
                let finding = json.RootElement.GetProperty("findings").EnumerateArray() |> Seq.exactlyOne |> fun f -> f.Clone()
                let text (name: string) = finding.GetProperty(name).GetString()
                Expect.equal (text "rule", text "severity", text "file") ("BAL001", "warning", "Facts.fs") "JSON"
                Expect.equal (finding.GetProperty("line").GetInt32()) 14 "line"

                let sarif = Path.Combine(Path.GetDirectoryName project, "out.sarif")
                // Both in one run, as a tool that keeps the facts of every commit needs it.
                run [ project; "--no-restore"; "--compare"; facts; "--facts"; next; "--format"; "sarif"; "--output"; sarif ]
                |> fun (code, _, errors) -> Expect.equal (code, errors) (0, "") "SARIF"

                Expect.isTrue (File.Exists next) "the facts are written too"
                use document = JsonDocument.Parse(File.ReadAllText sarif)
                Expect.equal (document.RootElement.GetProperty("version").GetString()) "2.1.0" "version"
                let sarifRun = document.RootElement.GetProperty("runs")[0]
                let result = sarifRun.GetProperty("results")[0]
                Expect.equal (result.GetProperty("ruleId").GetString()) "BAL001" "rule"
                Expect.equal (result.GetProperty("level").GetString()) "warning" "level"
                let location = result.GetProperty("locations")[0]
                let place = location.GetProperty("physicalLocation")
                Expect.equal (place.GetProperty("artifactLocation").GetProperty("uri").GetString()) "Facts.fs" "file"
                Expect.equal (place.GetProperty("region").GetProperty("startLine").GetInt32()) 14 "line"

                Expect.equal
                    [ for rule in sarifRun.GetProperty("tool").GetProperty("driver").GetProperty("rules").EnumerateArray() ->
                          rule.GetProperty("id").GetString() ]
                    [ "BAL001"; "BAL002"; "BAL003"; "BAL004" ]
                    "every rule")
        }

        test "names in the code cannot give commands to a build log" {
            withFixture "FSharpFacts" (fun directory ->
                let project = Path.Combine(directory, "FSharpFacts.fsproj")
                let facts = Path.Combine(directory, "base.json")
                succeeds [ project; "--facts"; facts ] |> ignore
                let source = Path.Combine(directory, "Facts.fs")

                File.WriteAllText(
                    source,
                    (File.ReadAllText source).ReplaceLineEndings("\n").Replace(
                        "    let mutable cache = \"\"\n",
                        "    let mutable cache = \"\"\n    let ``###vso[task.x]v`` () = File.Delete \"a\"\n"
                    )
                )

                for format in [ "table"; "json"; "sarif" ] do
                    let output = succeeds [ project; "--no-restore"; "--compare"; facts; "--format"; format ]
                    Expect.stringContains output "vso[task.x]" format
                    Expect.isFalse (output.Contains "##") format

                use json = JsonDocument.Parse(succeeds [ project; "--no-restore"; "--compare"; facts; "--format"; "json" ])
                let message = json.RootElement.GetProperty("findings")[0]
                Expect.stringContains (message.GetProperty("message").GetString()) "###vso[task.x]v" "the text itself is kept"

                File.WriteAllText(source, "module M\nlet a = ``##vso[task.x]``\n")
                let code, _, errors = run [ project; "--no-restore"; "--compare"; facts ]
                Expect.equal code 2 errors
                Expect.stringContains errors "vso[task.x]" "names it"
                Expect.isFalse (errors.Contains "##") errors)
        }

        test "--exclude leaves out the findings of a component" {
            withChange (fun project facts ->
                let output = succeeds [ project; "--no-restore"; "--compare"; facts; "--exclude"; "*Store" ]
                Expect.stringContains output "0 warnings" "excluded")
        }

        test "facts that were made with other settings are refused" {
            withChange (fun project facts ->
                let code, _, errors = run [ project; "--no-restore"; "--compare"; facts; "--level"; "module" ]
                Expect.equal code 2 errors
                Expect.stringContains errors "--level" "names the setting")
        }

        test "facts that are missing or damaged are an error" {
            withChange (fun project facts ->
                let code, _, errors = run [ project; "--no-restore"; "--compare"; facts + ".none" ]
                Expect.equal code 2 errors
                File.WriteAllText(facts, "{}")
                let code, _, errors = run [ project; "--no-restore"; "--compare"; facts ]
                Expect.equal code 2 errors
                Expect.stringContains errors "base.json" "names the file")
        }

        testList "options that do not go together are refused" [
            for args, named in
                [ [ "a.sln"; "--fail-on-warning" ], "--fail-on-warning"
                  [ "a.sln"; "--format"; "sarif" ], "sarif"
                  [ "a.sln"; "--facts"; "f.json"; "--format"; "json" ], "--format"
                  [ "a.sln"; "--compare"; "f.json"; "--format"; "html" ], "--format"
                  [ "a.sln"; "--compare"; "f.json"; "--format"; "csv" ], "--format"
                  [ "a.sln"; "--facts"; "f.json"; "--output"; "o.json" ], "--output"
                  [ "a.sln"; "--compare"; "f.json"; "--max-distance"; "0.5" ], "--max-distance"
                  [ "a.sln"; "--compare"; "f.json"; "--min-score"; "50" ], "--min-score"
                  [ "a.sln"; "--compare"; "f.json"; "--fail-on-zone"; "pain" ], "--fail-on-zone"
                  [ "a.sln"; "--facts"; "f.json"; "--profile"; "classic" ], "--profile"
                  [ "--ado-url"; "https://example.com/c"; "--output"; "o.json"; "--facts"; "f.json" ], "--facts"
                  [ "--ado-url"; "https://example.com/c"; "--output"; "o.json"; "--compare"; "f.json" ], "--compare" ] do
                test (String.concat " " args) {
                    let code, _, errors = run args
                    Expect.equal code 2 errors
                    Expect.stringContains errors named "names the option"
                }
        ]
    ]
