module Ballast.Analysis.SymbolExtractor

open System
open System.Collections.Generic
open System.IO
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Symbols
open FSharp.Compiler.Text
open Ballast.Core
open Ballast.Analysis.ProjectLoader

let private isInGeneratedFolder (path: string) =
    path.Split([| '\\'; '/' |]) |> Array.exists (fun part -> part.Equals("obj", StringComparison.OrdinalIgnoreCase))

/// Any other source file, whatever its extension. A signature file has no scopes, so it adds nothing.
let private isAnalysedFile (path: string) = not (isInGeneratedFolder path)

/// The files that the compiler gets. The project loader passes those that do not end with .fs in lower case, such as
/// .FS and .fsx, on with the options.
let private sourceFiles (project: FSharpProjectOptions) : string[] =
    Array.append project.SourceFiles (project.OtherOptions |> Array.filter isSourceFile) |> Array.distinct

let private keyOf (entity: FSharpEntity) =
    { Assembly = entity.Assembly.SimpleName
      Path = entity.AccessPath
      Name = entity.CompiledName }

/// The abbreviation's own declaration carries the edge to its target, so abbreviations are not expanded.
let rec private namedTypesIn (fsharpType: FSharpType) : FSharpEntity list =
    if fsharpType.IsGenericParameter then
        []
    else
        [ if fsharpType.HasTypeDefinition then
              fsharpType.TypeDefinition

          for argument in fsharpType.GenericArguments do
              yield! namedTypesIn argument ]

let private targetsOf (symbolUse: FSharpSymbolUse) : FSharpEntity list =
    match symbolUse.Symbol with
    | :? FSharpEntity as entity when not entity.IsNamespace -> [ entity ]
    | :? FSharpMemberOrFunctionOrValue as value ->
        [ yield! Option.toList value.DeclaringEntity

          // Inferred types leave no symbol use in the source, only a signature.
          if symbolUse.IsFromDefinition then
              yield! namedTypesIn value.FullType ]
    | :? FSharpUnionCase as unionCase -> [ unionCase.DeclaringEntity ]
    | :? FSharpField as field -> Option.toList field.DeclaringEntity
    | :? FSharpActivePatternCase as case -> Option.toList case.Group.DeclaringEntity
    | _ -> []

let private lastSegment (name: string) = name.Substring(name.LastIndexOf '.' + 1)

let rec private namespaceOf (entity: FSharpEntity) =
    match entity.Namespace, entity.DeclaringEntity with
    | Some path, _ -> path
    | None, Some parent -> namespaceOf parent
    | None, None -> "<global>"

let private fullModulePath (entity: FSharpEntity) =
    if entity.AccessPath = "global" then
        entity.DisplayName
    else
        entity.AccessPath + "." + entity.DisplayName

let rec private modulePathOf (entity: FSharpEntity) =
    if entity.IsFSharpModule then
        Some(fullModulePath entity)
    else
        entity.DeclaringEntity |> Option.bind modulePathOf

let rec private withoutAbbreviations (fsharpType: FSharpType) =
    if fsharpType.IsAbbreviation then
        withoutAbbreviations fsharpType.AbbreviatedType
    else
        fsharpType

let private definitionName (fsharpType: FSharpType) =
    let fsharpType = withoutAbbreviations fsharpType

    if fsharpType.HasTypeDefinition then
        fsharpType.TypeDefinition.AccessPath + "." + fsharpType.TypeDefinition.CompiledName
    else
        ""

let private asyncTypes =
    set
        [ "Microsoft.FSharp.Control.FSharpAsync`1"
          "System.Threading.Tasks.Task"
          "System.Threading.Tasks.Task`1"
          "System.Threading.Tasks.ValueTask"
          "System.Threading.Tasks.ValueTask`1" ]

let private isUnit fsharpType = definitionName fsharpType = "Microsoft.FSharp.Core.Unit"

let private placeOf (range: range) = { File = range.FileName; Line = range.StartLine }

/// Signals, with their places, from the members and fields a declaration defines itself. Locals inside function bodies are not members.
/// An attribute's settable properties are named arguments the runtime sets once, so they are not mutable state.
let private memberSignals (entity: FSharpEntity) =
    let attribute = entity.IsAttributeType

    // The members of an abbreviation of a framework type are in no source file, so they have no place.
    let placeOf (symbol: FSharpSymbol) =
        symbol.DeclarationLocation |> Option.defaultValue entity.DeclarationLocation |> placeOf

    [ for value in entity.MembersFunctionsAndValues do
          if not value.IsCompilerGenerated && not value.IsConstructor then
              let name = value.DisplayName
              let place = placeOf value

              if value.IsPropertySetterMethod
                 || value.IsMutable
                 || definitionName value.FullType = "Microsoft.FSharp.Core.FSharpRef`1" then
                  if not attribute then
                      MutableState name, place
              else
                  let returned = value.ReturnParameter.Type

                  if isUnit returned then
                      ReturnsUnit name, place

                  if asyncTypes.Contains(definitionName returned) then
                      ReturnsAsync name, place

                  // `let now () = ...` in a module. A parameterless method is not flagged.
                  if not value.IsMember
                     && value.CurriedParameterGroups |> Seq.exists (fun group -> group.Count = 1 && isUnit group[0].Type) then
                      TakesUnit name, place

      for field in entity.FSharpFields do
          if field.IsMutable && not attribute then
              MutableState field.Name, placeOf field ]

/// The effectful framework API a symbol use refers to, if any.
let private effectfulApiOf (symbol: FSharpSymbol) =
    try
        match symbol with
        | :? FSharpMemberOrFunctionOrValue as value ->
            value.DeclaringEntity
            |> Option.bind (fun entity -> EffectfulApis.classify entity.AccessPath entity.DisplayName (Some value.DisplayName))
        | :? FSharpEntity as entity when not entity.IsNamespace ->
            EffectfulApis.classify entity.AccessPath entity.DisplayName None
        | _ -> None
    with _ ->
        None

let private declare project projectPath (entity: FSharpEntity) (apiSignals: EffectSignal list) : Declaration =
    let functional, classic, isData = Classifier.classify entity

    // Interfaces and abstract classes are ports: their effects belong to whoever implements them.
    let signals =
        if functional = Abstract && classic = Abstract then
            []
        else
            (memberSignals entity |> List.map fst) @ apiSignals |> List.distinct

    { Key = keyOf entity
      Project = project
      ProjectPath = projectPath
      NamespacePath = namespaceOf entity
      ModulePath = modulePathOf entity
      FunctionalAbstraction = functional
      ClassicAbstraction = classic
      IsData = isData
      EffectSignals = signals }

/// The effects of a declaration. One that counts as abstract can have code too, such as a static member of an abstract
/// class. There only calls count, because its signatures name types such as Stream, and none of its signs of effects,
/// because those are what a port looks like.
let private effectsOf (entity: FSharpEntity) (apiUses: (string * string * Place * bool) list) : Effect list =
    let functional, _, _ = Classifier.classify entity
    let isConcrete = functional = Concrete

    let effect (name, kind) place =
        { Owner = keyOf entity
          Member = name
          Kind = kind
          Place = place }

    let abstractMembers =
        entity.MembersFunctionsAndValues
        |> Seq.filter (fun value -> value.IsDispatchSlot)
        |> Seq.map (fun value -> value.DisplayName)
        |> set

    // An abbreviation has no code of its own: its members are those of the other type.
    let ownSignals = if entity.IsFSharpAbbreviation then [] else memberSignals entity

    [ for signal, place in ownSignals do
          let name, kind = EffectKind.ofSignal signal

          if isConcrete || (EffectKind.isCertain kind && not (abstractMembers.Contains name)) then
              effect (name, kind) place
      for name, api, place, isCall in apiUses do
          if (isConcrete || isCall) && not (EffectfulApis.staysInMemory api) then
              effect (name, EffectKind.Api api) place ]

/// The .NET reference packs and FSharp.Core, which never count as dependencies.
let private isFramework (analysed: Set<string>) (entity: FSharpEntity) =
    let inReferencePack =
        entity.Assembly.FileName
        |> Option.exists (fun file -> file.Split([| '\\'; '/' |]) |> Array.contains "packs")

    // A project can put its output in a folder with that name too.
    not (analysed.Contains entity.Assembly.SimpleName) && (entity.Assembly.SimpleName = "FSharp.Core" || inReferencePack)

let private extractProject (checker: FSharpChecker) (analysed: Set<string>) (project: FSharpProjectOptions) (results: FSharpCheckProjectResults) =
    let parsingOptions, _ = checker.GetParsingOptionsFromProjectOptions project
    let indexes = Dictionary<string, ScopeIndex.ScopeIndex>(StringComparer.OrdinalIgnoreCase)

    let analysedFiles, otherFiles = sourceFiles project |> Array.partition isAnalysedFile

    let parse (file: string) =
        checker.ParseFile(file, SourceText.ofString (File.ReadAllText file), parsingOptions)
        |> Async.RunSynchronously

    for file in analysedFiles do
        let parsed = parse file

        indexes[file] <- ScopeIndex.ofParseTree parsed.ParseTree

    let uses =
        results.GetAllUsesOfAllSymbols()
        |> Array.filter (fun symbolUse -> indexes.ContainsKey symbolUse.Range.FileName)

    // Names are not unique: a type and module can share one, and so can generic types of different arity.
    let entitiesByScope = Dictionary<range, FSharpEntity>()
    let entitiesByName = Dictionary<string * ScopeIndex.ScopeKind, FSharpEntity>()

    for symbolUse in uses do
        match symbolUse.Symbol with
        | :? FSharpEntity as entity when symbolUse.IsFromDefinition && not entity.IsNamespace ->
            match ScopeIndex.enclosing indexes[symbolUse.Range.FileName] symbolUse.Range with
            | Some scope when lastSegment scope.Name = entity.DisplayName ->
                entitiesByScope[scope.Range] <- entity
                entitiesByName[(scope.Name, scope.Kind)] <- entity
            | _ -> ()
        | _ -> ()

    // An intrinsic augmentation has no definition of its own, so it is found through its type's name.
    let entityOf (scope: ScopeIndex.Scope) =
        match entitiesByScope.TryGetValue scope.Range with
        | true, entity -> Some entity
        | false, _ ->
            match entitiesByName.TryGetValue((scope.Name, scope.Kind)) with
            | true, entity -> Some entity
            | false, _ -> None

    let projectName = Path.GetFileNameWithoutExtension project.ProjectFileName
    let projectPath = Path.GetFullPath project.ProjectFileName

    // Effectful API uses are framework uses, so they are found here, before the framework filter.
    let apiSignals = Dictionary<DeclarationKey, ResizeArray<EffectSignal>>()

    let apiUses = Dictionary<DeclarationKey, ResizeArray<string * string * Place * bool>>()

    let dependencies: Dependency list =
        [ for symbolUse in uses do
              let index = indexes[symbolUse.Range.FileName]

              if not (ScopeIndex.isInOpen index symbolUse.Range) then
                  match ScopeIndex.enclosing index symbolUse.Range |> Option.bind entityOf with
                  | Some source ->
                      match effectfulApiOf symbolUse.Symbol with
                      | Some api ->
                          let key = keyOf source

                          if not (apiSignals.ContainsKey key) then
                              apiSignals[key] <- ResizeArray()
                              apiUses[key] <- ResizeArray()

                          apiSignals[key].Add(UsesEffectfulApi(source.DisplayName, api))
                          apiUses[key].Add(ScopeIndex.enclosingMember index symbolUse.Range, api, placeOf symbolUse.Range, not (symbolUse.Symbol :? FSharpEntity))
                      | None -> ()

                      for target in targetsOf symbolUse |> List.filter (isFramework analysed >> not) do
                          { Source = keyOf source
                            Target = keyOf target
                            Place = placeOf symbolUse.Range }
                  | None -> () ]

    let apiSignalsOf entity =
        match apiSignals.TryGetValue(keyOf entity) with
        | true, signals -> List.ofSeq signals
        | false, _ -> []

    let apiUsesOf entity =
        match apiUses.TryGetValue(keyOf entity) with
        | true, uses -> List.ofSeq uses
        | false, _ -> []

    let entities = List.ofSeq entitiesByScope.Values

    let extraction =
        { Declarations = entities |> List.map (fun entity -> declare projectName projectPath entity (apiSignalsOf entity))
          Edges = dependencies |> List.map (fun d -> { From = d.Source; To = d.Target }) }

    extraction,
    Located.distinct
        { Places = entities |> List.map (fun entity -> keyOf entity, placeOf entity.DeclarationLocation)
          Effects = entities |> List.collect (fun entity -> effectsOf entity (apiUsesOf entity))
          Dependencies = dependencies
          Files = List.ofArray analysedFiles
          Generated =
            otherFiles
            |> Array.filter (fun file -> ScopeIndex.hasCode (parse file).ParseTree)
            |> List.ofArray }

/// Classified declarations and every dependency outside the framework, NuGet packages included.
/// Extraction.merge decides which dependencies count. Also says where everything was found.
let extractLocated (solution: LoadedSolution) (results: FSharpCheckProjectResults list) : Extraction * Located =
    let analysed =
        solution.AssemblyPaths |> Map.toList |> List.collect snd |> List.map Path.GetFileNameWithoutExtension |> set

    let extracted =
        List.zip solution.Projects results
        |> List.map (fun (project, projectResults) -> extractProject solution.Checker analysed project projectResults)

    { Declarations = extracted |> List.collect (fun (extraction, _) -> extraction.Declarations)
      Edges = extracted |> List.collect (fun (extraction, _) -> extraction.Edges) |> List.distinct },
    extracted |> List.map snd |> Located.concat

/// The same without the places.
let extract (solution: LoadedSolution) (results: FSharpCheckProjectResults list) : Extraction =
    extractLocated solution results |> fst
