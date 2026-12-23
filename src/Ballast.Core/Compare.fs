/// Finds what a change made worse, from the facts of the solution before and after it.
module Ballast.Core.Compare

type Severity =
    | Warning
    | Note

[<RequireQualifiedAccess>]
type Rule =
    /// BAL001
    | NewEffect
    /// BAL002
    | NewEffectfulDependency
    /// BAL003
    | UnusedAbstraction
    /// BAL004
    | CodeLeftOut

type Finding =
    { Rule: Rule
      Severity: Severity
      Component: string
      Place: Place
      Message: string
      /// The names of what it is about, without its place.
      Identity: string }

let ruleId rule =
    match rule with
    | Rule.NewEffect -> "BAL001"
    | Rule.NewEffectfulDependency -> "BAL002"
    | Rule.UnusedAbstraction -> "BAL003"
    | Rule.CodeLeftOut -> "BAL004"

/// Facts with what a comparison looks up in them.
type private Side(facts: Facts) =
    let components = facts.Declarations |> List.map (fun d -> d.Key, d.Component) |> Map.ofList
    let componentOf key = Map.tryFind key components

    let dependents =
        facts.Dependencies
        |> List.choose (fun d ->
            match componentOf d.Source, componentOf d.Target with
            | Some source, Some target when source <> target -> Some(target, source)
            | _ -> None)
        |> List.distinct
        |> List.countBy fst
        |> Map.ofList

    member _.Facts = facts
    member _.Has key = components.ContainsKey key
    member _.ComponentOf key = componentOf key

    /// How many other components depend on the one that a declaration is in.
    member _.Dependents key =
        componentOf key |> Option.bind dependents.TryFind |> Option.defaultValue 0

    /// Whether others depend on its component. Only there does an effect spread to other code.
    member side.IsDependedOn key = side.Dependents key > 0

/// What makes a declaration recognisable under another name: its effects, and the names of what it depends on. Names
/// that are only on one side may be renamed as well, so of those only the number counts.
let private contentOf (isOnBothSides: DeclarationKey -> bool) (facts: Facts) =
    let effects = facts.Effects |> List.groupBy (fun e -> e.Owner) |> Map.ofList
    let dependencies = facts.Dependencies |> List.groupBy (fun d -> d.Source) |> Map.ofList

    fun key ->
        effects |> Map.tryFind key |> Option.defaultValue [] |> List.map (fun e -> e.Member, e.Kind) |> set,
        dependencies
        |> Map.tryFind key
        |> Option.defaultValue []
        |> List.map (fun d -> d.Target)
        |> List.distinct
        |> List.map (fun target -> if isOnBothSides target then target.Name else "")
        |> List.sort

/// The new keys of declarations that were renamed or moved. Those with the same name elsewhere come first, then
/// those with the same content. When several fit, and it is not clear which became which, none is matched.
let private renames (before: Side) (after: Side) : Map<DeclarationKey, DeclarationKey> =
    let keysNotIn (other: Side) (side: Side) =
        side.Facts.Declarations |> List.map (fun d -> d.Key) |> List.distinct |> List.filter (other.Has >> not)

    let pair identityBefore identityAfter removed added =
        let added = added |> List.groupBy identityAfter |> Map.ofList

        removed
        |> List.groupBy identityBefore
        |> List.collect (fun (identity, olds) ->
            match identity, Map.tryFind identity added with
            | Some _, Some [ fresh ] when List.length olds = 1 -> [ List.head olds, fresh ]
            | _ -> [])

    let removed = before |> keysNotIn after
    let added = after |> keysNotIn before

    let byName =
        let unique (keys: DeclarationKey list) =
            let counts = keys |> List.countBy (fun key -> key.Name) |> Map.ofList
            fun (key: DeclarationKey) -> if counts[key.Name] = 1 then Some key.Name else None

        pair (unique removed) (unique added) removed added

    let byContent =
        // What was not analysed is on neither side, and keeps its name.
        let isOnBothSides key = before.Has key = after.Has key

        let content facts =
            let contentOf = contentOf isOnBothSides facts

            fun key ->
                let effects, dependencies = contentOf key
                if Set.isEmpty effects && dependencies |> List.forall (fun name -> name = "") then None else Some(effects, dependencies)

        let matchedOld = byName |> List.map fst |> set
        let matchedNew = byName |> List.map snd |> set

        pair
            (content before.Facts)
            (content after.Facts)
            (removed |> List.filter (matchedOld.Contains >> not))
            (added |> List.filter (matchedNew.Contains >> not))

    Map.ofList (byName @ byContent)

let private shortName (key: DeclarationKey) =
    if key.Path = "global" then key.Name else key.Path + "." + key.Name

let private describeEffect kind =
    match kind with
    | EffectKind.Api name -> $"uses {name}"
    | EffectKind.MutableState -> "is mutable state"
    | EffectKind.ReturnsUnit -> "returns nothing, which is a sign of a side effect"
    | EffectKind.ReturnsAsync -> "is asynchronous, which is a sign of a side effect"
    | EffectKind.TakesUnit -> "takes no input, which is a sign of a side effect"

/// The new items that something which disappeared accounts for, each one for at most one of them. Without that, one
/// removed effect would excuse any number of new ones. The first fits come first.
let private excused (fits: ('gone -> 'item -> bool) list) (gone: 'gone list) (items: 'item list) : Set<'item> =
    let takeOne fit (gone, found) item =
        if Set.contains item found then
            gone, found
        else
            match gone |> List.tryFindIndex (fun g -> fit g item) with
            | Some index -> List.removeAt index gone, Set.add item found
            | None -> gone, found

    fits
    |> List.fold (fun state fit -> items |> List.fold (takeOne fit) state) (gone, Set.empty)
    |> snd

/// The findings about what is in after and not in before, warnings first and then by place. What the change moved,
/// or may have moved, is at most a note, unless it moved into a component that others depend on.
let compare (before: Facts) (after: Facts) : Finding list =
    let before = Side before
    let after = Side after
    let renamed = renames before after
    let now key = renamed |> Map.tryFind key |> Option.defaultValue key

    // A declaration that moved from the edge of the program to a component that others depend on brings its effects
    // along, so they are as good as new there.
    let stillCounts key = now key = key || before.IsDependedOn key

    let finding rule severity key place identity message =
        { Rule = rule
          Severity = severity
          Component = after.ComponentOf key |> Option.defaultValue ""
          Place = place
          Message = message
          Identity = identity }

    let others key =
        match after.Dependents key with
        | 1 -> "another component depends"
        | n -> $"{n} other components depend"

    let effects =
        let identity (e: Effect) = e.Owner, e.Member, e.Kind
        let identityNow (e: Effect) = now e.Owner, e.Member, e.Kind
        let current = after.Facts.Effects |> List.map identity |> set
        let old = before.Facts.Effects |> List.filter (fun e -> stillCounts e.Owner) |> List.map identityNow |> set

        let gone =
            before.Facts.Effects
            |> List.filter (fun e -> before.IsDependedOn e.Owner && not (current.Contains(identityNow e)))
            |> List.distinctBy identity

        // The signs of an effect say nothing more about a member with a certain one.
        let certain =
            after.Facts.Effects
            |> List.filter (fun e -> EffectKind.isCertain e.Kind)
            |> List.map (fun e -> e.Owner, e.Member)
            |> set

        let isRedundant (e: Effect) = not (EffectKind.isCertain e.Kind) && certain.Contains(e.Owner, e.Member)

        let fresh =
            after.Facts.Effects
            |> List.distinctBy identity
            |> List.filter (fun e -> after.IsDependedOn e.Owner && not (old.Contains(identity e)) && not (isRedundant e))

        // A function that was renamed in its module, or that moved to another one with its name.
        let mayHaveMoved =
            excused
                [ fun g e -> g.Kind = e.Kind && now g.Owner = e.Owner
                  fun g e -> g.Kind = e.Kind && g.Member <> "" && g.Member = e.Member
                  // Code outside of members has no name to go by, only that one owner is gone and the other is new.
                  fun g e ->
                      g.Kind = e.Kind
                      && g.Member = e.Member
                      && not (after.Has g.Owner)
                      && not (before.Has e.Owner) ]
                gone
                fresh

        [ for e in fresh do
              let severity = if EffectKind.isCertain e.Kind && not (mayHaveMoved.Contains e) then Warning else Note
              let name = if e.Member = "" then shortName e.Owner else shortName e.Owner + "." + e.Member

              finding Rule.NewEffect severity e.Owner e.Place $"{name}\n{e.Kind}"
                  $"{name} {describeEffect e.Kind}, and {others e.Owner} on its component. Move the side effect to the code that calls it, at the edge of the program, and pass the result in as a value." ]

    let dependencies =
        // Not mutable state: every class with a settable property has that, and using data is no side effect.
        let apisOf (facts: Facts) =
            let apis =
                facts.Effects
                |> List.filter (fun e -> e.Kind.IsApi)
                |> List.groupBy (fun e -> e.Owner)
                |> List.map (fun (owner, effects) -> owner, effects |> List.map (fun e -> e.Kind) |> set)
                |> Map.ofList

            fun key -> apis |> Map.tryFind key |> Option.defaultValue Set.empty

        let apisBefore = apisOf before.Facts
        let apisAfter = apisOf after.Facts

        let identity (d: Dependency) = d.Source, d.Target
        let identityNow (d: Dependency) = now d.Source, now d.Target
        let current = after.Facts.Dependencies |> List.map identity |> set
        let old = before.Facts.Dependencies |> List.filter (fun d -> stillCounts d.Source) |> List.map identityNow |> set

        let gone =
            before.Facts.Dependencies
            |> List.filter (fun d -> before.IsDependedOn d.Source && not (current.Contains(identityNow d)))
            |> List.distinctBy identity

        let fresh =
            after.Facts.Dependencies
            |> List.distinctBy identity
            |> List.filter (fun d ->
                not (Set.isEmpty (apisAfter d.Target))
                && after.ComponentOf d.Source <> after.ComponentOf d.Target
                && after.IsDependedOn d.Source
                && not (old.Contains(identity d)))

        // The target may be the one that is gone, with a new name and other changes.
        let mayBeRenamed (g: Dependency) (d: Dependency) =
            not (after.Has g.Target)
            && not (before.Has d.Target)
            && not (Set.isEmpty (Set.intersect (apisBefore g.Target) (apisAfter d.Target)))

        let mayHaveMoved =
            excused
                [ fun g d -> now g.Target = d.Target
                  fun g d -> now g.Source = d.Source && mayBeRenamed g d
                  mayBeRenamed ]
                gone
                fresh

        [ for d in fresh do
              let severity = if mayHaveMoved.Contains d then Note else Warning

              finding Rule.NewEffectfulDependency severity d.Source d.Place $"{shortName d.Source}\n{shortName d.Target}"
                  $"{shortName d.Source} now depends on {shortName d.Target}, which has side effects, and {others d.Source} on its component. Call it at the edge of the program instead, and pass the result in as a value." ]

    let abstractions =
        let known = before.Facts.Declarations |> List.map (fun d -> now d.Key) |> set
        let used = after.Facts.Dependencies |> List.filter (fun d -> d.Source <> d.Target) |> List.map (fun d -> d.Target) |> set

        [ for d in after.Facts.Declarations do
              if d.IsAbstract && not (known.Contains d.Key) && not (used.Contains d.Key) then
                  finding Rule.UnusedAbstraction Note d.Key d.Place (shortName d.Key)
                      $"Nothing that was analysed uses {shortName d.Key}. Remove it, or add it in the change that needs it." ]

    // Code that is not analysed any more takes its effects out of the comparison, so that is never silent.
    let leftOut =
        let known = set before.Facts.Unanalysed
        let projects = set before.Facts.Projects
        let files = set before.Facts.Files

        [ for item in after.Facts.Unanalysed |> List.distinct do
              if not (known.Contains item) then
                  // Only a new test project that nothing depends on is ordinary. The others can hide code that runs.
                  let severity, path, wasAnalysed, reason =
                      match item with
                      | GeneratedFile path ->
                          Warning, path, files.Contains path, "says that it is generated, or is in an obj folder"
                      | ReferencedTestProject path ->
                          Warning, path, projects.Contains path, "calls itself a test project, although analysed code depends on it"
                      | TestProject path ->
                          let wasAnalysed = projects.Contains path
                          (if wasAnalysed then Warning else Note), path, wasAnalysed, "calls itself a test project"

                  let change = if wasAnalysed then "is not analysed any more" else "is not analysed"

                  { Rule = Rule.CodeLeftOut
                    Severity = severity
                    Component = ""
                    Place = { File = path; Line = 1 }
                    Message = $"{path} {change}, because it {reason}. Its effects are not in this comparison."
                    Identity = path } ]

    effects @ dependencies @ abstractions @ leftOut
    |> List.sortBy (fun f -> f.Severity, f.Place.File, f.Place.Line, ruleId f.Rule, f.Message)
