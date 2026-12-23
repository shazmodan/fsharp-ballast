namespace Ballast.Core

/// A line in a source file. The first line is 1.
type Place = { File: string; Line: int }

[<RequireQualifiedAccess>]
type EffectKind =
    /// A use of an effectful framework API, such as System.IO.File.
    | Api of name: string
    | MutableState
    | ReturnsUnit
    | ReturnsAsync
    | TakesUnit

module EffectKind =
    /// Whether it is an effect. The others are only signs of one: a function that returns unit may do nothing.
    let isCertain kind =
        match kind with
        | EffectKind.Api _
        | EffectKind.MutableState -> true
        | EffectKind.ReturnsUnit
        | EffectKind.ReturnsAsync
        | EffectKind.TakesUnit -> false

    /// The member a signal names, and its kind.
    let ofSignal signal =
        match signal with
        | UsesEffectfulApi(name, api) -> name, EffectKind.Api api
        | EffectSignal.MutableState name -> name, EffectKind.MutableState
        | EffectSignal.ReturnsUnit name -> name, EffectKind.ReturnsUnit
        | EffectSignal.ReturnsAsync name -> name, EffectKind.ReturnsAsync
        | EffectSignal.TakesUnit name -> name, EffectKind.TakesUnit

/// Code that belongs to the solution but is not analysed: a source file, or a project that calls itself a test project.
type Unanalysed =
    | GeneratedFile of path: string
    | TestProject of path: string
    /// A test project that analysed code depends on, so it is not only that.
    | ReferencedTestProject of path: string

/// An effect with the member it is in. Member is empty for code outside of members, such as a do binding.
type Effect =
    { Owner: DeclarationKey
      Member: string
      Kind: EffectKind
      Place: Place }

/// The first place where a declaration depends on another.
type Dependency =
    { Source: DeclarationKey
      Target: DeclarationKey
      Place: Place }

/// Where an extraction found what it found.
type Located =
    { Places: (DeclarationKey * Place) list
      Effects: Effect list
      Dependencies: Dependency list
      /// The source files that were analysed.
      Files: string list
      /// Source files with code that were left out, because they say that they are generated or are in obj.
      Generated: string list }

module Located =
    /// Each effect and each dependency once, at its first place.
    let distinct (located: Located) : Located =
        { located with
            Effects = located.Effects |> List.sortBy (fun e -> e.Place) |> List.distinctBy (fun e -> e.Owner, e.Member, e.Kind)
            Dependencies = located.Dependencies |> List.sortBy (fun d -> d.Place) |> List.distinctBy (fun d -> d.Source, d.Target) }

    let concat (parts: Located list) : Located =
        { Places = parts |> List.collect (fun part -> part.Places)
          Effects = parts |> List.collect (fun part -> part.Effects)
          Dependencies = parts |> List.collect (fun part -> part.Dependencies)
          Files = parts |> List.collect (fun part -> part.Files)
          Generated = parts |> List.collect (fun part -> part.Generated) }

type DeclarationFact =
    { Key: DeclarationKey
      Component: string
      /// Under the functional profile.
      IsAbstract: bool
      Place: Place }

/// What a comparison needs to know about an analysed solution.
type Facts =
    { /// The project files that were analysed.
      Projects: string list
      /// The source files that were analysed.
      Files: string list
      Unanalysed: Unanalysed list
      Declarations: DeclarationFact list
      Effects: Effect list
      Dependencies: Dependency list }
