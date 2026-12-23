module Ballast.Core.Metrics

[<RequireQualifiedAccess>]
type Level =
    | Project
    | Namespace
    | Module

[<RequireQualifiedAccess>]
type Profile =
    | Functional
    | Classic

type Options =
    { Level: Level
      Profile: Profile
      DistanceThreshold: float
      /// Under the functional profile, the Zone of Pain also needs E beyond this.
      EffectThreshold: float }

type Summary =
    { Components: int
      MeanDistance: float option
      Isolated: int
      /// See balanceScore.
      BalanceScore: int option }

/// The component a declaration is in at a level.
let componentName level (declaration: Declaration) =
    match level with
    | Level.Project -> declaration.Project
    | Level.Namespace -> declaration.Project + "::" + declaration.NamespacePath
    | Level.Module ->
        declaration.Project + "::" + (declaration.ModulePath |> Option.defaultValue declaration.NamespacePath)

let calculate (options: Options) (declarations: Declaration list) (edges: Edge list) : ComponentMetrics list =
    let nameOf = componentName options.Level
    let owner = declarations |> List.map (fun d -> d.Key, nameOf d) |> Map.ofList
    let ownerOf key = Map.tryFind key owner

    declarations
    |> List.groupBy nameOf
    |> List.map (fun (name, members) ->
        let abstraction (d: Declaration) =
            match options.Profile with
            | Profile.Functional -> d.FunctionalAbstraction
            | Profile.Classic -> d.ClassicAbstraction

        let nc = members |> List.filter (fun d -> abstraction d <> NotCounted) |> List.length
        let na = members |> List.filter (fun d -> abstraction d = Abstract) |> List.length
        let here = Some name
        let couplingSources (crossing: Edge -> bool) =
            edges |> List.filter crossing |> List.map (fun e -> e.From) |> List.distinct |> List.length

        let ca = couplingSources (fun e -> ownerOf e.To = here && ownerOf e.From <> here)
        let ce = couplingSources (fun e -> ownerOf e.From = here && ownerOf e.To <> here)

        let a = if nc = 0 then None else Some(float na / float nc)
        let i = if ca + ce = 0 then None else Some(float ce / float (ca + ce))
        let d = Option.map2 (fun a i -> abs (a + i - 1.0)) a i
        let data = members |> List.filter (fun d -> d.IsData && abstraction d = Concrete) |> List.length
        let dataShare = if nc = 0 then None else Some(float data / float nc)

        let effectfulCount =
            members |> List.filter (fun d -> abstraction d = Concrete && not d.EffectSignals.IsEmpty) |> List.length

        let e = if nc = 0 then None else Some(float effectfulCount / float nc)

        // Under the functional profile, stable concrete code is only a problem when it is also effectful.
        let painful =
            match options.Profile with
            | Profile.Classic -> true
            | Profile.Functional -> e |> Option.exists (fun e -> e > options.EffectThreshold)

        let zone =
            match a, i, d with
            | Some a, Some i, Some d when d > options.DistanceThreshold ->
                if a < 0.5 && i < 0.5 then (if painful then Some Pain else None)
                elif a > 0.5 && i > 0.5 then Some Uselessness
                else None
            | _ -> None

        // Pure concrete code is not a problem under the functional profile, so below the main sequence, on the
        // Zone of Pain's side, distance only counts as far as the component is effectful, in full once E
        // reaches the effect threshold. On the line D is 0, so the penalty does not jump there.
        let penalty =
            match options.Profile, a, i, d, e with
            | Profile.Functional, Some a, Some i, Some d, Some e when a + i < 1.0 ->
                let share =
                    if options.EffectThreshold <= 0.0 then (if e > 0.0 then 1.0 else 0.0)
                    else min 1.0 (e / options.EffectThreshold)

                Some(d * share)
            | _ -> d

        { Name = name
          // Every component name starts with its project's name, so, as long as project names are unique within
          // the solution, all its members are in one project.
          ProjectPath = (List.head members).ProjectPath
          Nc = nc
          Na = na
          Ca = ca
          Ce = ce
          A = a
          I = i
          D = d
          E = e
          DataShare = dataShare
          Zone = zone
          Penalty = penalty })

/// 100 times one minus the components' penalties averaged over their counted declarations, rounded; None
/// when no component has a penalty.
let balanceScore (components: ComponentMetrics list) : int option =
    let weighted = components |> List.choose (fun c -> c.Penalty |> Option.map (fun p -> float c.Nc, p))
    let weight = weighted |> List.sumBy fst

    if weight = 0.0 then
        None
    else
        let penalty = (weighted |> List.sumBy (fun (w, p) -> w * p)) / weight
        let score = int (System.Math.Round(100.0 * (1.0 - penalty), System.MidpointRounding.AwayFromZero))
        Some(max 0 (min 100 score))

let summarize (components: ComponentMetrics list) : Summary =
    let distances = components |> List.choose (fun c -> c.D)

    { Components = components.Length
      MeanDistance = if distances.IsEmpty then None else Some(List.average distances)
      Isolated = components |> List.filter (fun c -> c.I.IsNone) |> List.length
      BalanceScore = balanceScore components }
