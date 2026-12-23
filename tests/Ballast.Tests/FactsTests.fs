module Ballast.Tests.FactsTests

open System.IO
open Expecto
open Ballast.Core
open Ballast.Analysis
open Ballast.Tests.Fixtures

let private options: Pipeline.AnalyseOptions =
    { Load = ProjectLoader.defaultLoadOptions
      IncludeExternal = false
      Metrics = MetricsTests.options }

let private factsOf fixture relativePath =
    lazy
        (withFixture fixture (fun directory ->
            Expect.wantOk (Pipeline.facts options (Path.Combine(directory, relativePath))) "facts"))

let private fsharp = factsOf "FSharpFacts" "FSharpFacts.fsproj"
let private csharp = factsOf "CSharpFacts" "CSharpFacts.csproj"
let private chain = factsOf "MixedChain" "MixedChain.slnx"

let private effectsOf owner (facts: Facts) =
    facts.Effects
    |> List.filter (fun e -> e.Owner.Name = owner)
    |> List.map (fun e -> e.Member, e.Kind, e.Place.Line)
    |> List.sort

let private file = EffectKind.Api "System.IO.File"

[<Tests>]
let tests =
    testSequencedGroup MsBuildGroup
    <| testList "Facts" [
        test "each F# function that uses an API has its own effect, at the first use" {
            Expect.equal
                (effectsOf "Files" fsharp.Value)
                (List.sort [ "load", file, 7; "count", file, 11; "cache", EffectKind.MutableState, 13 ])
                "a local function belongs to the function around it"
        }

        test "effects in an F# type belong to its members, let bindings and interfaces" {
            Expect.equal
                (effectsOf "Reader" fsharp.Value)
                (List.sort [ "text", file, 16; "Again", file, 19; "Dispose", file, 22; "Dispose", EffectKind.ReturnsUnit, 22 ])
                "members"
        }

        test "each C# member that uses an API has its own effect, at the first use" {
            Expect.equal
                (effectsOf "Files" csharp.Value)
                (List.sort
                    [ "first", file, 5
                      ".ctor", file, 9
                      "Load", file, 14
                      "Count", file, 18
                      "Name", EffectKind.MutableState, 20 ])
                "members"
        }

        testList "a dependency has the place of its first use" [
            for language, facts, line in [ "F#", fsharp, 35; "C#", csharp, 35 ] do
                test language {
                    let found =
                        facts.Value.Dependencies |> List.filter (fun d -> d.Source.Name = "Main" && d.Target.Name = "Files")

                    Expect.equal (found |> List.map (fun d -> d.Place.Line)) [ line ] "once"
                }
        ]

        testList "a declaration has its component, its abstraction and its place" [
            for language, facts, project, line in [ "F#", fsharp, "FSharpFacts", 24; "C#", csharp, "CSharpFacts", 23 ] do
                test language {
                    let port = facts.Value.Declarations |> List.find (fun d -> d.Key.Name = "IUnused")
                    Expect.equal (port.Component, port.IsAbstract, port.Place.Line) (project + "::Fixture.Store", true, line) "interface"
                    let files = facts.Value.Declarations |> List.find (fun d -> d.Key.Name = "Files")
                    Expect.isFalse files.IsAbstract "concrete"
                }
        ]

        testList "code in a declaration that counts as abstract has its effects, but its signatures have none" [
            for language, facts in [ "F#", fsharp; "C#", csharp ] do
                test language {
                    let certain =
                        effectsOf "Base" facts.Value |> List.map (fun (name, kind, _) -> name, kind)

                    let expected =
                        [ if language = "F#" then
                              "Create", EffectKind.Api "System.IO.StreamWriter"
                          "Wipe", file ]

                    Expect.equal certain expected "only the static members"
                }

            test "a record of functions and a module without members" {
                let kinds owner = effectsOf owner fsharp.Value |> List.map (fun (name, kind, _) -> name, kind)
                Expect.equal (kinds "Commands") [ "Wipe", file ] "record"
                Expect.equal (kinds "Startup") [ "", file ] "module"
            }
        ]

        testList "code that only works in memory has no effect" [
            for language, facts in [ "F#", fsharp; "C#", csharp ] do
                test language { Expect.isEmpty (effectsOf "Memory" facts.Value) "nothing leaves the process" }
        ]

        test "an F# abbreviation of a framework type is a declaration without effects of its own" {
            for name in [ "Problem"; "Table" ] do
                Expect.exists fsharp.Value.Declarations (fun d -> d.Key.Name = name) name
                Expect.isEmpty (effectsOf name fsharp.Value) "its members are not in this code, and have no place"
        }

        test "sources and references of a project are found from its folder, and other options stay as they are" {
            withFixture "FSharpFacts" (fun directory ->
                File.WriteAllText(Path.Combine(directory, "Own.dll"), "")
                let full name = Path.Combine(directory, name)

                Expect.equal
                    (ProjectLoader.fromProjectFolder
                        directory
                        [ "Upper.FS"; "-r:Own.dll"; "--reference:Own.dll"; "-r:System.Xml.dll"; "/warnon:3390"; "--define:X"; "@more.rsp"; "--lib:." ])
                    [ full "Upper.FS"; "-r:" + full "Own.dll"; "--reference:" + full "Own.dll"; "-r:System.Xml.dll"; "/warnon:3390"; "--define:X"; "@more.rsp"; "--lib:" + Path.GetFullPath(".", directory) ]
                    "options")
        }

        testList "code cannot leave the comparison without a word" [
            test "an F# file in obj" {
                withFixture "FSharpFacts" (fun directory ->
                    let write (name: string) (text: string) =
                        let path = Path.Combine(directory, name)
                        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
                        File.WriteAllText(path, text)

                    // The names that the SDK uses are no excuse.
                    write "Features/obj/Store.AssemblyInfo.fs" "module Store\nlet wipe (p: string) = System.IO.File.Delete p\n"
                    write "obj/Hidden.fs" "module Hidden\nlet wipe (p: string) = System.IO.File.Delete p\n"
                    let project = Path.Combine(directory, "FSharpFacts.fsproj")

                    File.WriteAllText(
                        project,
                        (File.ReadAllText project).Replace(
                            "<Compile Include=\"Facts.fs\" />",
                            "<Compile Include=\"Facts.fs\" /><Compile Include=\"obj/Hidden.fs\" /><Compile Include=\"Features/obj/Store.AssemblyInfo.fs\" />"
                        )
                    )

                    let facts = Expect.wantOk (Pipeline.facts options project) "facts"
                    
                    Expect.equal
                        (List.sort facts.Unanalysed)
                        [ GeneratedFile "Features/obj/Store.AssemblyInfo.fs"; GeneratedFile "obj/Hidden.fs" ]
                        "those with code, and none of the SDK"

                    Expect.equal facts.Files [ "Facts.fs" ] "analysed")
            }

            test "a C# file that says it is generated" {
                withFixture "CSharpFacts" (fun directory ->
                    let source = Path.Combine(directory, "Facts.cs")
                    File.WriteAllText(source, "// <auto-generated />\n" + File.ReadAllText source)
                    let hidden = Path.Combine(directory, "Features", "obj", "Store.GlobalUsings.g.cs")
                    Directory.CreateDirectory(Path.GetDirectoryName hidden) |> ignore
                    File.WriteAllText(hidden, "public static class Hidden { public static void Wipe() => File.Delete(\"a\"); }")
                    let facts = Expect.wantOk (Pipeline.facts options (Path.Combine(directory, "CSharpFacts.csproj"))) "facts"
                    
                    Expect.equal
                        (List.sort facts.Unanalysed)
                        [ GeneratedFile "Facts.cs"; GeneratedFile "Features/obj/Store.GlobalUsings.g.cs" ]
                        "those with code, and none of the SDK")
            }

            test "an F# file with another extension is the one of the project, not one in the current folder" {
                withFixture "FSharpFacts" (fun directory ->
                    let name = $"Upper{System.Guid.NewGuid():N}.FS"
                    let code body = $"module Upper\nlet wipe (p: string) = {body}\n"
                    File.WriteAllText(Path.Combine(directory, name), code "System.IO.File.Delete p")
                    let decoy = Path.GetFullPath name
                    let project = Path.Combine(directory, "FSharpFacts.fsproj")
                    let text = File.ReadAllText project
                    File.WriteAllText(project, text.Replace("<Compile Include=\"Facts.fs\" />", $"<Compile Include=\"{name}\" /><Compile Include=\"Facts.fs\" />"))

                    try
                        File.WriteAllText(decoy, code "ignore p")
                        let facts = Expect.wantOk (Pipeline.facts options project) "facts"
                        Expect.contains (effectsOf "Upper" facts |> List.map (fun (name, kind, _) -> name, kind)) ("wipe", file) "the real one"
                        Expect.contains facts.Files name "its path"
                        let report, _ = Expect.wantOk (Pipeline.extract options project) "report"
                        Expect.exists report.Declarations (fun d -> d.Key.Name = "Upper") "reports count it too"
                    finally
                        File.Delete decoy)
            }

            test "a line directive hides nothing" {
                withFixture "FSharpFacts" (fun directory ->
                    let source = Path.Combine(directory, "Facts.fs")
                    let text = (File.ReadAllText source).ReplaceLineEndings "\n"
                    File.WriteAllText(source, text.Replace("    let count (", "# 1 \"nowhere.fs\"\n    let count ("))
                    let facts = Expect.wantOk (Pipeline.facts options (Path.Combine(directory, "FSharpFacts.fsproj"))) "facts"
                    Expect.equal (facts.Effects |> List.map (fun e -> e.Owner, e.Member, e.Kind)) (fsharp.Value.Effects |> List.map (fun e -> e.Owner, e.Member, e.Kind)) "the same")
            }

            test "a test project that analysed code depends on" {
                withFixture "MixedChain" (fun directory ->
                    let project = Path.Combine(directory, "FsCore", "FsCore.fsproj")
                    let text = File.ReadAllText project
                    File.WriteAllText(project, text.Replace("</TargetFramework>", "</TargetFramework><IsTestProject>true</IsTestProject>"))
                    let facts = Expect.wantOk (Pipeline.facts options (Path.Combine(directory, "MixedChain.slnx"))) "facts"
                    Expect.equal facts.Unanalysed [ ReferencedTestProject "FsCore/FsCore.fsproj" ] "named as such")
            }

            test "a test project" {
                let facts = (factsOf "WithTests" "WithTests.sln").Value
                Expect.isNonEmpty facts.Unanalysed "named"
                Expect.isTrue (facts.Unanalysed |> List.forall (fun u -> u.IsTestProject)) "as a test project"
                Expect.isNonEmpty facts.Projects "the others are analysed"
            }
        ]

        test "a project whose output is in a folder called packs is no framework" {
            withFixture "MixedChain" (fun directory ->
                File.WriteAllText(
                    Path.Combine(directory, "Directory.Build.props"),
                    "<Project><PropertyGroup><OutputPath>$(MSBuildProjectDirectory)/packs/</OutputPath></PropertyGroup></Project>"
                )

                let facts = Expect.wantOk (Pipeline.facts options (Path.Combine(directory, "MixedChain.slnx"))) "facts"
                let names (facts: Facts) = facts.Dependencies |> List.map (fun d -> d.Source, d.Target) |> List.sort
                Expect.equal (names facts) (names chain.Value) "the same dependencies")
        }

        test "files are relative to the analysed file, with forward slashes" {
            let files (facts: Facts) =
                [ for d in facts.Declarations do d.Place.File
                  for e in facts.Effects do e.Place.File
                  for d in facts.Dependencies do d.Place.File ]
                |> List.distinct

            Expect.equal (files fsharp.Value) [ "Facts.fs" ] "F#"
            Expect.equal (files csharp.Value) [ "Facts.cs" ] "C#"

            for path in files chain.Value do
                Expect.isTrue (path.Split('/').Length = 2 && not (path.Contains '\\')) path
        }

        test "dependencies between the languages are the same as those the metrics count" {
            withFixture "MixedChain" (fun directory ->
                let extraction, _ = Expect.wantOk (Pipeline.extract options (Path.Combine(directory, "MixedChain.slnx"))) "extract"
                let counted = extraction.Edges |> List.map (fun e -> e.From, e.To) |> List.sort
                Expect.isNonEmpty counted "edges"
                Expect.equal (chain.Value.Dependencies |> List.map (fun d -> d.Source, d.Target) |> List.sort) counted "the same")
        }

        test "a solution compared with itself has no findings" {
            for facts in [ fsharp; csharp; chain ] do
                Expect.isEmpty (Compare.compare facts.Value facts.Value) "nothing is new"
        }
    ]
