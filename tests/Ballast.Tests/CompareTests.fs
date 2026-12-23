module Ballast.Tests.CompareTests

open Expecto
open Ballast.Core
open Ballast.Core.Compare

let private key ns name = { Assembly = "App"; Path = ns; Name = name }
let private at line = { File = "src/Code.fs"; Line = line }

let private declared isAbstract ns name : DeclarationFact =
    { Key = key ns name
      Component = "App::" + ns
      IsAbstract = isAbstract
      Place = at 1 }

let private concrete = declared false
let private abstraction = declared true

let private effectAt line (owner: DeclarationFact) memberName kind : Effect =
    { Owner = owner.Key
      Member = memberName
      Kind = kind
      Place = at line }

let private file = EffectKind.Api "System.IO.File"

let private uses line (source: DeclarationFact) (target: DeclarationFact) : Dependency =
    { Source = source.Key
      Target = target.Key
      Place = at line }

let private facts declarations effects dependencies : Facts =
    { Projects = [ "App/App.fsproj" ]
      Files = [ "src/Code.fs"; "src/Part.cs" ]
      Unanalysed = []
      Declarations = declarations
      Effects = effects
      Dependencies = dependencies }

// App.Main uses App.Domain, which uses App.Store, which reads files.
let private main = concrete "Main" "Program"
let private domain = concrete "Domain" "Orders"
let private store = concrete "Store" "OrderStore"
let private load = effectAt 10 store "load" file
let private start = facts [ main; domain; store ] [ load ] [ uses 5 main domain; uses 6 domain store ]

let private withEffects effects (facts: Facts) = { facts with Effects = facts.Effects @ effects }
let private withDependencies more (facts: Facts) = { facts with Dependencies = facts.Dependencies @ more }
let private withDeclarations more (facts: Facts) = { facts with Declarations = facts.Declarations @ more }

let private found before after =
    compare before after |> List.map (fun f -> f.Rule, f.Severity, f.Place.Line)

[<Tests>]
let tests =
    testList "Compare" [
        test "a solution compared with itself has no findings" { Expect.isEmpty (compare start start) "nothing is new" }

        testList "BAL001, a new effect" [
            test "is a warning in a component that others depend on, at the line of the effect" {
                let after = start |> withEffects [ effectAt 42 domain "place" file ]

                match compare start after with
                | [ finding ] ->
                    Expect.equal (finding.Rule, finding.Severity) (Rule.NewEffect, Warning) "rule"
                    Expect.equal finding.Component "App::Domain" "component"
                    Expect.equal finding.Place (at 42) "place"
                    Expect.stringContains finding.Message "Orders.place" "names the member"
                    Expect.stringContains finding.Message "System.IO.File" "names the API"
                    Expect.isFalse (finding.Message.Contains "abstraction") "advice that cannot be met with an empty interface"
                | findings -> failtest $"expected one finding, got {findings}"
            }

            test "is found in a module that has effects already" {
                let after = start |> withEffects [ effectAt 20 store "save" file ]
                Expect.equal (found start after) [ Rule.NewEffect, Warning, 20 ] "another function that uses files"
            }

            test "is silent in a component that nothing depends on" {
                let after = start |> withEffects [ effectAt 20 main "run" file ]
                Expect.isEmpty (found start after) "the edge of the program is where effects belong"
            }

            test "is not hidden by new pure types or abstractions" {
                let more =
                    [ for n in 1..20 do
                          concrete "Domain" $"Data{n}"
                          abstraction "Domain" $"Port{n}" ]

                let used = more |> List.map (uses 7 main)
                let after = start |> withDeclarations more |> withDependencies used |> withEffects [ effectAt 42 domain "place" file ]
                Expect.equal (found start after) [ Rule.NewEffect, Warning, 42 ] "ratios do not count"
            }

            test "counts new mutable state" {
                let after = start |> withEffects [ effectAt 42 domain "cache" EffectKind.MutableState ]
                Expect.equal (found start after) [ Rule.NewEffect, Warning, 42 ] "mutable state"
            }

            testList "is a note when it is only a sign of an effect" [
                for kind in [ EffectKind.ReturnsUnit; EffectKind.ReturnsAsync; EffectKind.TakesUnit ] do
                    test $"{kind}" {
                        let after = start |> withEffects [ effectAt 42 domain "check" kind ]
                        Expect.equal (found start after) [ Rule.NewEffect, Note, 42 ] "a guess"
                    }
            ]

            test "says nothing about signs of an effect in a member that has a certain one" {
                let after =
                    start
                    |> withEffects [ effectAt 42 domain "place" file; effectAt 41 domain "place" EffectKind.ReturnsUnit ]

                Expect.equal (found start after) [ Rule.NewEffect, Warning, 42 ] "only the effect itself"
            }

            test "is silent when only its line changed" {
                let after = { start with Effects = [ { load with Place = at 300 } ] }
                Expect.isEmpty (found start after) "moved in the file"
            }
        ]

        testList "BAL002, a new dependency on effectful code" [
            // Prices is used by main, and is pure in the start.
            let prices = concrete "Prices" "Price"
            let start = start |> withDeclarations [ prices ] |> withDependencies [ uses 8 main prices ]

            test "is a warning at the caller, and the component that is called gets none" {
                let after = start |> withDependencies [ uses 77 prices store ]

                match compare start after with
                | [ finding ] ->
                    Expect.equal (finding.Rule, finding.Severity) (Rule.NewEffectfulDependency, Warning) "rule"
                    Expect.equal finding.Component "App::Prices" "the caller"
                    Expect.equal finding.Place (at 77) "place"
                | findings -> failtest $"expected one finding, got {findings}"
            }

            test "is silent for a caller that nothing depends on" {
                let after = start |> withDependencies [ uses 77 main store ]
                Expect.isEmpty (found start after) "the edge puts the program together"
            }

            test "is silent when the code that is called has no certain effect" {
                let quiet = { start with Effects = [ { load with Kind = EffectKind.ReturnsUnit } ] }
                Expect.isEmpty (found quiet (quiet |> withDependencies [ uses 77 prices store ])) "a guess is not enough"
            }

            test "is silent when the code that is called only has mutable state, such as a data class or a port" {
                let order = concrete "Data" "Order"
                let port = abstraction "Data" "Settings"

                let before =
                    start
                    |> withDeclarations [ order; port ]
                    |> withEffects [ effectAt 3 order "Id" EffectKind.MutableState; effectAt 4 port "Level" EffectKind.MutableState ]

                let after = before |> withDependencies [ uses 77 prices order; uses 78 prices port ]
                Expect.isEmpty (found before after) "using data is no side effect"
            }

            test "is silent in the same component" {
                let sibling = concrete "Store" "Paths"
                let before = start |> withDeclarations [ sibling ]
                Expect.isEmpty (found before (before |> withDependencies [ uses 77 sibling store ])) "no coupling between components"
            }
        ]

        testList "BAL003, a new abstraction" [
            test "is a note when nothing uses it" {
                let port = { abstraction "Domain" "IStore" with Place = at 60 }
                Expect.equal (found start (start |> withDeclarations [ port ])) [ Rule.UnusedAbstraction, Note, 60 ] "unused"
            }

            test "is silent when something uses it, or when it is old" {
                let port = abstraction "Domain" "IStore"
                let unused = start |> withDeclarations [ port ]
                Expect.isEmpty (found start (unused |> withDependencies [ uses 9 main port ])) "used"
                Expect.isEmpty (found unused unused) "old"
            }
        ]

        testList "BAL004, code that is left out" [
            test "is a warning when it was analysed before" {
                let after = { start with Unanalysed = [ GeneratedFile "src/Code.fs"; TestProject "App/App.fsproj" ] }

                Expect.equal
                    (compare start after |> List.map (fun f -> f.Rule, f.Severity, f.Place.File))
                    [ Rule.CodeLeftOut, Warning, "App/App.fsproj"; Rule.CodeLeftOut, Warning, "src/Code.fs" ]
                    "both"
            }

            test "is a warning for a file without a declaration of its own, such as a part of a partial class" {
                let after = { start with Unanalysed = [ GeneratedFile "src/Part.cs" ] }

                match compare start after with
                | [ finding ] ->
                    Expect.equal finding.Severity Warning "analysed before"
                    Expect.stringContains finding.Message "not analysed any more" "says so"
                | findings -> failtest $"expected one finding, got {findings}"
            }

            test "is a warning for new code that can run, and silent when it is old" {
                for item in [ GeneratedFile "src/New.g.cs"; ReferencedTestProject "Lib/Lib.fsproj" ] do
                    let after = { start with Unanalysed = [ item ] }
                    Expect.equal (found start after) [ Rule.CodeLeftOut, Warning, 1 ] $"{item}"
                    Expect.isEmpty (found after after) "old"
            }

            test "is a note for a new test project, and a warning once analysed code depends on it" {
                let tests = { start with Unanalysed = [ TestProject "Tests/Tests.fsproj" ] }
                Expect.equal (found start tests) [ Rule.CodeLeftOut, Note, 1 ] "new"
                Expect.isEmpty (found tests tests) "old"
                let used = { start with Unanalysed = [ ReferencedTestProject "Tests/Tests.fsproj" ] }
                Expect.equal (found tests used) [ Rule.CodeLeftOut, Warning, 1 ] "used"
            }
        ]

        testList "renamed and moved code" [
            /// The facts with a declaration under another key and component.
            let renamed (old: DeclarationFact) (fresh: DeclarationFact) (facts: Facts) =
                let swap key = if key = old.Key then fresh.Key else key

                { facts with
                    Declarations = facts.Declarations |> List.map (fun d -> if d.Key = old.Key then fresh else d)
                    Effects = facts.Effects |> List.map (fun e -> { e with Owner = swap e.Owner })
                    Dependencies =
                        facts.Dependencies |> List.map (fun d -> { d with Source = swap d.Source; Target = swap d.Target }) }

            test "a renamed module, or one in another namespace, has no findings" {
                Expect.isEmpty (found start (renamed store (concrete "Store" "Orders2") start)) "renamed"
                Expect.isEmpty (found start (renamed store (concrete "Storage" "OrderStore") start)) "moved"
                Expect.isEmpty (found start (renamed domain (concrete "Core" "Orders") start)) "a caller that moved"
            }

            test "a new effect in a moved module is still a warning" {
                let fresh = concrete "Storage" "OrderStore"
                let after = renamed store fresh start |> withEffects [ effectAt 20 fresh "save" file ]
                Expect.equal (found start after) [ Rule.NewEffect, Warning, 20 ] "only what is new"
            }

            // Domain uses the store, and the store uses a record: both get new names in one change.
            let order = concrete "Data" "Order"
            let withOrder = start |> withDeclarations [ order ] |> withDependencies [ uses 12 store order ]

            let bothRenamed =
                withOrder |> renamed order (concrete "Data" "Purchase") |> renamed store (concrete "Store" "PurchaseStore")

            test "code that is renamed together with what it depends on has no warning" {
                Expect.isEmpty (found withOrder bothRenamed) "the content is the same, except for names that changed as well"
            }

            test "code that is renamed and gets another effect gives its callers a note" {
                let after = bothRenamed |> withEffects [ effectAt 20 (concrete "Store" "PurchaseStore") "save" file ]

                Expect.equal
                    (found withOrder after)
                    [ Rule.NewEffect, Warning, 20
                      Rule.NewEffectfulDependency, Note, 6
                      Rule.NewEffect, Note, 10 ]
                    "only the added effect is certainly new"
            }

            test "a call to new code with effects is a warning, when the code that is gone had none or others" {
                let old = concrete "Data" "Rates"
                let fresh = concrete "Data" "RateFiles"
                let common = start |> withDependencies [ uses 7 main domain ]

                for effects in [ []; [ effectAt 3 old "get" (EffectKind.Api "System.Net.Http.HttpClient") ] ] do
                    let before = common |> withDeclarations [ old ] |> withDependencies [ uses 70 domain old ] |> withEffects effects

                    let after =
                        common
                        |> withDeclarations [ fresh ]
                        |> withDependencies [ uses 70 domain fresh ]
                        |> withEffects [ effectAt 90 fresh "read" file ]

                    Expect.contains (found before after) (Rule.NewEffectfulDependency, Warning, 70) $"{effects}"
            }

            test "modules that cannot be told apart after a rename give no warning" {
                // Two modules with the same content, of which only the first is used. By name they would cross.
                let pair first second =
                    let used, edge = concrete first "Files", concrete second "Files"

                    facts
                        [ main; used; edge ]
                        [ effectAt 30 used "load" file; effectAt 40 edge "load" file ]
                        [ uses 5 main used ]

                let warnings = compare (pair "Domain" "Start") (pair "Zone" "App") |> List.filter (fun f -> f.Severity = Warning)
                Expect.isEmpty warnings "it is not clear which became which"
            }

            test "code outside of members, in modules that cannot be told apart after a rename, gives no warning" {
                let modules names =
                    let modules = names |> List.map (fun (ns, name) -> concrete ns name)

                    facts
                        (main :: modules)
                        (modules |> List.mapi (fun n m -> effectAt (30 + n) m "" file))
                        (modules |> List.map (uses 5 main))

                let before = modules [ "Domain", "Start"; "Store", "Setup" ]
                let after = modules [ "Core", "Begin"; "Data", "Init" ]
                Expect.equal (found before after |> List.map (fun (rule, severity, _) -> rule, severity) |> List.distinct) [ Rule.NewEffect, Note ] "notes only"
            }

            test "new code outside of members is a warning, when nothing with the same effect is gone" {
                let after = start |> withEffects [ effectAt 30 domain "" file ]
                Expect.equal (found start after) [ Rule.NewEffect, Warning, 30 ] "new"
            }

            test "a renamed function is a note" {
                let after = { start with Effects = [ effectAt 11 store "loadOrder" file ] }
                Expect.equal (found start after) [ Rule.NewEffect, Note, 11 ] "one gone, one new"
            }

            test "a function that moved to another module that others depend on is a note" {
                let after = { start with Effects = [ effectAt 12 domain "load" file ] }
                Expect.equal (found start after) [ Rule.NewEffect, Note, 12 ] "the same effect in another place"
            }

            test "code that moved from the edge into a component that others depend on is a warning" {
                let edge = concrete "Main" "Files"
                let before = start |> withDeclarations [ edge ] |> withEffects [ effectAt 30 edge "read" file ]
                let after = renamed edge (concrete "Domain" "Files") before
                Expect.equal (found before after) [ Rule.NewEffect, Warning, 30 ] "worse, although no effect is new"
            }

            test "one effect that is gone accounts for one new effect at most" {
                let after = { start with Effects = [ for n in 1..5 -> effectAt n store $"load{n}" file ] }

                Expect.equal
                    (found start after |> List.countBy (fun (_, severity, _) -> severity))
                    [ Warning, 4; Note, 1 ]
                    "a removal is no licence"
            }

            test "one dependency that is gone accounts for one new dependency at most" {
                let callers = [ for n in 1..3 -> concrete $"Area{n}" "Caller" ]
                let before = start |> withDeclarations callers |> withDependencies (callers |> List.map (uses 8 main))

                let after =
                    { before with Dependencies = before.Dependencies |> List.filter (fun d -> d.Source <> domain.Key) }
                    |> withDependencies (callers |> List.mapi (fun n caller -> uses (70 + n) caller store))

                // Something still depends on the domain, so its dependency is a real loss.
                Expect.equal
                    (found before after |> List.countBy (fun (_, severity, _) -> severity))
                    [ Warning, 2; Note, 1 ]
                    "one moved, two are new"
            }

            test "a copy is not a move" {
                let copy = concrete "Domain" "OrderStore"
                let after = start |> withDeclarations [ copy ] |> withEffects [ effectAt 50 copy "load" file ]
                Expect.equal (found start after) [ Rule.NewEffect, Warning, 50 ] "the old one is still there"
            }
        ]

        test "findings come with warnings first, then by place" {
            let port = { abstraction "Domain" "IStore" with Place = at 2 }

            let after =
                start
                |> withDeclarations [ port ]
                |> withEffects [ effectAt 42 domain "place" file; effectAt 20 store "save" file ]

            Expect.equal (found start after |> List.map (fun (_, _, line) -> line)) [ 20; 42; 2 ] "order"
        }
    ]
