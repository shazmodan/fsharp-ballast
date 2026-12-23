module Ballast.Analysis.Pipeline

open System.IO
open Ballast.Core
open Ballast.Analysis.ProjectLoader

type AnalyseOptions =
    { Load: LoadOptions
      IncludeExternal: bool
      Metrics: Metrics.Options }

let private extractSolution (options: AnalyseOptions) (path: string) : Result<LoadedSolution * Extraction * Located, AnalysisError> =
    load options.Load path
    |> Result.bind (fun solution ->
        check solution
        |> Result.map (fun results ->
            let fsharp, fsharpPlaces = SymbolExtractor.extractLocated solution results.FSharp
            // check gives the compilations in the order of CSharpProjects.
            let csharp, csharpPlaces = CSharpExtractor.extractLocated (List.zip solution.CSharpProjects results.CSharp)
            let resolve = Extraction.resolveGenerated fsharp.Declarations

            let merged =
                Extraction.merge options.IncludeExternal [ fsharp; { csharp with Edges = resolve csharp.Edges } ]

            let counted = merged.Edges |> set

            // resolveGenerated keeps the order, so each dependency gets its own edge back.
            let resolved =
                csharpPlaces.Dependencies
                |> List.map (fun d -> { From = d.Source; To = d.Target })
                |> resolve
                |> List.map2 (fun (d: Dependency) edge -> { d with Target = edge.To }) csharpPlaces.Dependencies

            let located = Located.concat [ fsharpPlaces; { csharpPlaces with Dependencies = resolved } ]

            solution,
            merged,
            Located.distinct
                { located with
                    Dependencies =
                        located.Dependencies
                        |> List.filter (fun d -> counted.Contains { From = d.Source; To = d.Target }) }))

/// Loads, type-checks and extracts the projects at a path, merged across the languages, with the places of
/// what was found.
let extract (options: AnalyseOptions) (path: string) : Result<Extraction * Located, AnalysisError> =
    extractSolution options path |> Result.map (fun (_, merged, located) -> merged, located)

/// Loads, type-checks, extracts and measures the projects at a path.
let analyse (options: AnalyseOptions) (path: string) : Result<ComponentMetrics list, AnalysisError> =
    extract options path
    |> Result.map (fun (merged, _) -> Metrics.calculate options.Metrics merged.Declarations merged.Edges)

/// What a comparison needs to know about the projects at a path. The files in it are relative to the folder of
/// that path, with forward slashes.
let facts (options: AnalyseOptions) (path: string) : Result<Facts, AnalysisError> =
    let folder = Path.GetDirectoryName(Path.GetFullPath path)

    let relativePath (file: string) = Path.GetRelativePath(folder, file).Replace('\\', '/')
    let relative (place: Place) = { place with File = relativePath place.File }

    // Declarations of two projects with the same assembly name can have the same key. One would hide the other.
    let collision (extraction: Extraction) =
        extraction.Declarations
        |> List.groupBy (fun d -> d.Key)
        |> List.tryPick (fun (key, declarations) ->
            match declarations |> List.map (fun d -> d.ProjectPath) |> List.distinct with
            | first :: second :: _ ->
                Some(
                    ProjectLoadFailed(
                        second,
                        $"it and {first} both have the assembly name {key.Assembly} and declare {key.Path}.{key.Name}, so they cannot be compared."
                    )
                )
            | _ -> None)

    extractSolution { options with IncludeExternal = false } path
    |> Result.bind (fun (solution, extraction, located) ->
        match collision extraction with
        | Some error -> Error error
        | None -> Ok(solution, extraction, located))
    |> Result.map (fun (solution, extraction, located) ->
        let places = Map.ofList located.Places

        { Projects =
            (solution.Projects |> List.map (fun p -> p.ProjectFileName)) @ solution.CSharpProjects
            |> List.map relativePath
          Files = located.Files |> List.map relativePath |> List.distinct
          Unanalysed =
            let referenced = ProjectLoader.referencedByAnalysed solution

            [ for file in located.Generated do
                  GeneratedFile(relativePath file)
              for project in solution.TestProjects do
                  if referenced project then
                      ReferencedTestProject(relativePath project)
                  else
                      TestProject(relativePath project) ]
            |> List.distinct
          Declarations =
            extraction.Declarations
            |> List.map (fun d ->
                { Key = d.Key
                  Component = Metrics.componentName options.Metrics.Level d
                  IsAbstract = d.FunctionalAbstraction = Abstract
                  Place = relative places[d.Key] })
          Effects = located.Effects |> List.map (fun e -> { e with Place = relative e.Place })
          Dependencies = located.Dependencies |> List.map (fun d -> { d with Place = relative d.Place }) })
