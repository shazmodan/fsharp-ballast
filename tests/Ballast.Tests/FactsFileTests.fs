module Ballast.Tests.FactsFileTests

open Expecto
open Ballast.Core
open Ballast.Cli

let private settings: FactsFile.Settings =
    { Level = "namespace"
      IncludeTests = false
      Configuration = Some "Release"
      Framework = None }

let private key name = { Assembly = "App"; Path = "App.Store"; Name = name }
let private at line = { File = "src/Störe.fs"; Line = line }

let private facts: Facts =
    { Projects = [ "src/App/App.fsproj" ]
      Files = [ "src/Störe.fs" ]
      Unanalysed =
        [ GeneratedFile "src/App/Made.g.cs"
          TestProject "tests/T/T.fsproj"
          ReferencedTestProject "tests/U/U.fsproj" ]
      Declarations =
        [ { Key = key "Files"; Component = "App::App.Store"; IsAbstract = false; Place = at 1 }
          { Key = key "Box`1"; Component = "App::App.Store"; IsAbstract = true; Place = at 2 } ]
      Effects =
        [ for n, kind in
              List.indexed
                  [ EffectKind.Api "System.IO.File"; EffectKind.MutableState; EffectKind.ReturnsUnit
                    EffectKind.ReturnsAsync; EffectKind.TakesUnit ] do
              { Owner = key "Files"; Member = $"``m \"{n}``"; Kind = kind; Place = at (n + 3) } ]
      Dependencies = [ { Source = key "Files"; Target = key "Box`1"; Place = at 9 } ] }

let private text = FactsFile.write settings facts

[<Tests>]
let tests =
    testList "FactsFile" [
        test "what is written can be read again" {
            let sorted: Facts =
                { facts with
                    Declarations = List.sort facts.Declarations
                    Effects = List.sort facts.Effects }

            Expect.equal (FactsFile.read text) (Ok(settings, sorted)) "the same"
        }

        test "the order of the facts does not change the file" {
            let reversed =
                { Projects = List.rev facts.Projects
                  Files = List.rev facts.Files
                  Unanalysed = List.rev facts.Unanalysed
                  Declarations = List.rev facts.Declarations
                  Effects = List.rev facts.Effects
                  Dependencies = List.rev facts.Dependencies }

            Expect.equal (FactsFile.write settings reversed) text "sorted"
        }

        testList "a damaged file is an error, never a file without facts" [
            for scenario, damaged in
                [ "no text", ""
                  "no JSON", "facts"
                  "a file cut short", text.Substring(0, text.Length / 2)
                  "another kind of document", "{}"
                  "a list", "[]"
                  "a report", """{ "level": "namespace", "components": [] }"""
                  "another format version", text.Replace("\"format\": 1", "\"format\": 2")
                  "a missing list", text.Replace("\"effects\"", "\"effect\"")
                  "an unknown property", text.Replace("\"format\": 1", "\"format\": 1, \"more\": true")
                  "a property that is there twice", text.Replace("\"format\": 1", "\"format\": 1, \"format\": 1")
                  "an unknown kind of effect", text.Replace("\"mutable-state\"", "\"mutable\"")
                  "an effect on an API without its name", text.Replace("\"api\": \"System.IO.File\"", "\"api\": null")
                  "an unknown kind of unanalysed code", text.Replace("\"test-project\"", "\"project\"")
                  "a line that is no number", text.Replace("\"line\": 9", "\"line\": \"9\"")
                  "a line that is not in a file", text.Replace("\"line\": 9", "\"line\": 0")
                  "a name that is null", text.Replace("\"name\": \"Files\"", "\"name\": null")
                  "more after the document", text + "{}" ] do
                test scenario {
                    Expect.notEqual damaged text "the test changed something"
                    Expect.isError (FactsFile.read damaged) scenario
                }
        ]
    ]
