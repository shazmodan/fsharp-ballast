module Ballast.Analysis.ProjectLoader

open System
open System.Diagnostics
open System.IO
open Microsoft.CodeAnalysis
open Microsoft.CodeAnalysis.Emit
open Microsoft.CodeAnalysis.MSBuild
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open Ionide.ProjInfo
open Ionide.ProjInfo.Types

type LoadOptions =
    { Restore: bool
      IncludeTests: bool
      Configuration: string option
      Framework: string option }

let defaultLoadOptions =
    { Restore = true
      IncludeTests = false
      Configuration = None
      Framework = None }

type AnalysisError =
    | ProjectLoadFailed of path: string * message: string
    | CompilationFailed of project: string * errors: string list

type LoadedSolution =
    { Projects: FSharpProjectOptions list
      CSharpProjects: string list
      /// The projects of the solution that are left out because they call themselves test projects.
      TestProjects: string list
      /// MSBuild global properties from the options, such as Configuration, for loading C# projects the same way.
      Properties: (string * string) list
      /// F# projects left out of the analysis, such as test projects, that a C# project may still reference.
      UnanalysedFSharp: FSharpProjectOptions list
      /// For each project, the assembly paths a compiler option may use for it.
      AssemblyPaths: Map<string, string list>
      /// For each project, the projects it references directly.
      References: Map<string, string list>
      Checker: FSharpChecker }

let private pathKey (path: string) = Path.GetFullPath(path).ToLowerInvariant()

let private samePath (a: string) (b: string) = pathKey a = pathKey b

let private restore (path: string) =
    let info = ProcessStartInfo("dotnet", RedirectStandardOutput = true, RedirectStandardError = true)
    info.ArgumentList.Add "restore"
    info.ArgumentList.Add path
    use dotnet = Process.Start info
    let output = dotnet.StandardOutput.ReadToEndAsync()
    let errors = dotnet.StandardError.ReadToEndAsync()
    dotnet.WaitForExit()
    dotnet.ExitCode, output.Result + errors.Result

/// Whether a compiler option is an F# source file, whatever the case of its extension.
let isSourceFile (option: string) =
    not (option.StartsWith '-')
    && [ ".fs"; ".fsx"; ".fsscript"; ".ml" ]
       |> List.contains (Path.GetExtension(option).ToLowerInvariant())

/// Compiler options with full paths for source files, references and folders of references. Ionide only knows .fs in
/// lower case as a source file. It leaves others, such as .FS and .fsx, in the options as the project names them, and
/// the compiler would look for them in the current folder, where another file can have that name. MSBuild takes them
/// from the folder of the project. A reference that is not there is one that the compiler finds in the framework.
let fromProjectFolder (folder: string) (options: string list) : string list =
    let full (path: string) = Path.GetFullPath(path, folder)

    let prefixes = [ "-r:"; "--reference:"; "-I:"; "--lib:" ]

    options
    |> List.map (fun option ->
        match prefixes |> List.tryFind option.StartsWith with
        | _ when isSourceFile option -> full option
        | Some prefix ->
            let paths =
                option.Substring(prefix.Length).Split ','
                |> Array.map (fun path -> if Path.Exists(full path) then full path else path)

            prefix + String.concat "," paths
        | None -> option)

let private withFullSourcePaths (project: ProjectOptions) : ProjectOptions =
    let folder = Path.GetDirectoryName(Path.GetFullPath project.ProjectFileName)
    { project with OtherOptions = project.OtherOptions |> fromProjectFolder folder }

let load (options: LoadOptions) (path: string) : Result<LoadedSolution, AnalysisError> =
    let fullPath = Path.GetFullPath path

    let isProjectFile (file: string) = file.EndsWith ".fsproj" || file.EndsWith ".csproj"

    let isSupported =
        [ ".fsproj"; ".csproj"; ".sln"; ".slnx" ] |> List.contains (Path.GetExtension(fullPath).ToLowerInvariant())

    let exitCode, restoreOutput =
        if File.Exists fullPath && isSupported && options.Restore then
            restore fullPath
        else
            0, ""

    if not (File.Exists fullPath) then
        Error(ProjectLoadFailed(fullPath, "File not found."))
    elif not isSupported then
        Error(ProjectLoadFailed(fullPath, "Expected a .fsproj, .csproj, .sln or .slnx file."))
    elif exitCode <> 0 then
        Error(ProjectLoadFailed(fullPath, $"dotnet restore failed:\n{restoreOutput.Trim()}"))
    else
        let tools = Init.init (DirectoryInfo(Path.GetDirectoryName fullPath)) None
        let globalProperties =
            [ yield! options.Configuration |> Option.map (fun value -> "Configuration", value) |> Option.toList
              yield! options.Framework |> Option.map (fun value -> "TargetFramework", value) |> Option.toList ]

        let loader = WorkspaceLoader.Create(tools, globalProperties)

        let everything =
            if isProjectFile fullPath then
                loader.LoadProjects [ fullPath ]
            else
                loader.LoadSln fullPath
            |> Seq.filter (fun p -> isProjectFile p.ProjectFileName)
            |> Seq.map (fun p -> if p.ProjectFileName.EndsWith ".fsproj" then withFullSourcePaths p else p)
            |> Seq.toList

        let loaded = everything |> List.filter (fun p -> options.IncludeTests || not p.ProjectSdkInfo.IsTestProject)

        // Ionide evaluates an unrestored project without reporting a failure, and RestoreSuccess stays true.
        // Roslyn does not report it either, so this check covers C# projects too.
        let csharp = loaded |> List.filter (fun p -> p.ProjectFileName.EndsWith ".csproj")

        match loaded |> List.tryFind (fun (p: ProjectOptions) -> not (File.Exists p.ProjectSdkInfo.ProjectAssetsFile)) with
        | Some unrestored ->
            Error(ProjectLoadFailed(unrestored.ProjectFileName, "Project is not restored. Run 'dotnet restore' first."))
        | None when loaded.IsEmpty -> Error(ProjectLoadFailed(fullPath, "No F# or C# projects found."))
        | None ->
            let isAnalysed (project: FSharpProjectOptions) =
                loaded |> List.exists (fun p -> samePath p.ProjectFileName project.ProjectFileName)

            let projects, unanalysed =
                everything
                |> List.filter (fun p -> p.ProjectFileName.EndsWith ".fsproj")
                |> FCS.mapManyOptions
                |> Seq.toList
                |> List.partition isAnalysed

            let byProject (value: ProjectOptions -> string list) =
                everything |> List.map (fun p -> pathKey p.ProjectFileName, value p) |> Map.ofList

            Ok
                { Projects = projects
                  CSharpProjects = csharp |> List.map (fun p -> p.ProjectFileName)
                  TestProjects =
                    everything
                    |> List.filter (fun p -> not (List.contains p loaded))
                    |> List.map (fun p -> p.ProjectFileName)
                  Properties = globalProperties
                  UnanalysedFSharp = unanalysed
                  AssemblyPaths = byProject (fun p -> p.TargetPath :: Option.toList p.TargetRefPath)
                  References = byProject (fun p -> p.ReferencedProjects |> List.map (fun r -> r.ProjectFileName))
                  Checker = FSharpChecker.Create(projectCacheSize = max 1 (projects.Length + unanalysed.Length)) }

type CheckedSolution =
    { FSharp: FSharpCheckProjectResults list
      CSharp: Compilation list }

/// Metadata of one project, which projects in the other language compile against.
type private Image =
    { Bytes: byte[]
      /// A copy on disk, for the F# compiler, which reads -r: options from files.
      File: Lazy<string>
      Reference: PortableExecutableReference }

let private createImage (directory: string) (assemblyFile: string) (bytes: byte[]) =
    { Bytes = bytes
      // Two projects can share an assembly name, so each image has its own folder.
      File =
        lazy
            (let folder = Directory.CreateDirectory(Path.Combine(directory, Guid.NewGuid().ToString "N"))
             let file = Path.Combine(folder.FullName, assemblyFile)
             File.WriteAllBytes(file, bytes)
             file)
      Reference = MetadataReference.CreateFromImage bytes }

let private referencePath (option: string) =
    if option.StartsWith "-r:" then Some(option.Substring 3) else None

let private describeFSharp (diagnostic: FSharpDiagnostic) =
    let range = diagnostic.Range
    let file = Path.GetFileName range.FileName
    $"{file}({range.StartLine},{range.StartColumn}): {diagnostic.ErrorNumberText}: {diagnostic.Message}"

let private describeCSharp (diagnostic: Diagnostic) =
    let span = diagnostic.Location.GetLineSpan()
    let position = span.StartLinePosition
    $"{Path.GetFileName span.Path}({position.Line + 1},{position.Character}): {diagnostic.Id}: {diagnostic.GetMessage()}"

let private errorsOf (project: FSharpProjectOptions) (diagnostics: FSharpDiagnostic seq) =
    match diagnostics |> Seq.filter (fun d -> d.Severity = FSharpDiagnosticSeverity.Error) |> Seq.toList with
    | [] -> Ok()
    | errors ->
        let name = Path.GetFileNameWithoutExtension project.ProjectFileName
        Error(CompilationFailed(name, errors |> List.map describeFSharp))

/// Options that write extra files, or read files that only a build creates. Metadata needs none of them.
let private isDroppedOption (option: string) =
    option = "-g"
    || [ "-o:"; "--out:"; "--refout:"; "--doc:"; "--pdb:"; "--debug"; "--embed"; "--sourcelink:"; "--sig:"
         "--resource:"; "--linkresource:"; "--win32res:"; "--win32icon:"; "--win32manifest:" ]
       |> List.exists option.StartsWith

/// Compiles an F# project to a metadata-only assembly in a temporary folder, leaving its own folders alone.
let private compileFSharp (checker: FSharpChecker) directory (images: Map<string, Image>) (project: FSharpProjectOptions) outputFile =
    let folder = Directory.CreateDirectory(Path.Combine(directory, Guid.NewGuid().ToString "N"))
    let output = Path.Combine(folder.FullName, outputFile)

    let options =
        project.OtherOptions
        |> Array.filter (isDroppedOption >> not)
        |> Array.map (fun option ->
            match referencePath option |> Option.bind (fun path -> images.TryFind(pathKey path)) with
            | Some image -> "-r:" + image.File.Value
            | None -> option)

    let arguments = [| "fsc.exe"; $"-o:{output}"; "--refonly"; yield! options; yield! project.SourceFiles |]
    let diagnostics, failure = checker.Compile arguments |> Async.RunSynchronously

    errorsOf project diagnostics
    |> Result.bind (fun () ->
        match failure with
        | Some error -> Error(ProjectLoadFailed(project.ProjectFileName, error.Message))
        | None -> Ok(createImage directory outputFile (File.ReadAllBytes output)))

/// Hands FCS metadata from memory, under the path its -r: option already names, so nothing is built.
/// Referenced F# projects get the same treatment, because FCS type-checks those too.
let rec private withImages (stamp: DateTime) (images: Map<string, Image>) (project: FSharpProjectOptions) : FSharpProjectOptions =
    let referenced =
        project.ReferencedProjects
        |> Array.map (function
            | FSharpReferencedProject.FSharpReference(output, options) ->
                FSharpReferencedProject.FSharpReference(output, withImages stamp images options)
            | other -> other)

    let covered = referenced |> Array.map (fun r -> pathKey r.OutputFile) |> set

    let references =
        project.OtherOptions
        |> Array.choose referencePath
        |> Array.filter (fun path -> not (covered.Contains(pathKey path)))
        |> Array.choose (fun path ->
            images.TryFind(pathKey path)
            |> Option.map (fun image ->
                FSharpReferencedProject.PEReference(
                    (fun () -> stamp),
                    DelayedILModuleReader(path, fun _ -> Some(new MemoryStream(image.Bytes) :> Stream))
                )))

    { project with ReferencedProjects = Array.append referenced references }

/// Every project a project references, directly or through others.
let private allReferences (solution: LoadedSolution) (project: string) =
    let rec visit (seen: Set<string>) (project: string) : Set<string> =
        solution.References
        |> Map.tryFind (pathKey project)
        |> Option.defaultValue []
        |> List.map pathKey
        |> List.fold (fun (seen: Set<string>) next -> if seen.Contains next then seen else visit (seen.Add next) next) seen

    visit Set.empty project

/// Whether an analysed project references a project, directly or through others.
let referencedByAnalysed (solution: LoadedSolution) : string -> bool =
    let references =
        (solution.Projects |> List.map (fun p -> p.ProjectFileName)) @ solution.CSharpProjects
        |> List.map (allReferences solution)
        |> Set.unionMany

    fun project -> references.Contains(pathKey project)

/// Projects ordered so that each comes after the ones it references, and otherwise as given.
let private inDependencyOrder (solution: LoadedSolution) (projects: string list) =
    let rec visit (ordered: string list, seen: Set<string>) (project: string) =
        if seen.Contains project then
            ordered, seen
        else
            let references = solution.References |> Map.tryFind project |> Option.defaultValue [] |> List.map pathKey
            let ordered, seen = references |> List.fold visit (ordered, seen.Add project)
            project :: ordered, seen

    projects |> List.map pathKey |> List.fold visit ([], Set.empty) |> fst |> List.rev

/// Roslyn lists a referenced F# project but cannot compile it, so its metadata image takes its place.
let private withFSharpReferences (images: (string list * Image) list) (project: Project) : Project =
    let solution = project.Solution

    let isFSharp (reference: Microsoft.CodeAnalysis.ProjectReference) =
        match solution.GetProject reference.ProjectId with
        | null -> false
        | referenced -> referenced.Language = LanguageNames.FSharp

    let replaced = project.ProjectReferences |> Seq.filter isFSharp |> Seq.toList

    let aliasesOf (paths: string list) =
        replaced
        |> List.tryFind (fun reference ->
            let file = solution.GetProject(reference.ProjectId).OutputFilePath
            not (isNull file) && List.contains (pathKey file) paths)
        |> Option.map (fun reference -> reference.Aliases)

    // An F# project that has been built is also referenced by file, which may be out of date.
    let isStale (reference: MetadataReference) =
        match reference with
        | :? PortableExecutableReference as file when not (isNull file.FilePath) ->
            images |> List.exists (fun (paths, _) -> List.contains (pathKey file.FilePath) paths)
        | _ -> false

    let kept = project.MetadataReferences |> Seq.filter (isStale >> not)

    let added =
        images
        |> List.map (fun (paths, image) ->
            match aliasesOf paths with
            | Some aliases -> image.Reference.WithAliases aliases :> MetadataReference
            | None -> image.Reference)

    let withoutProjects = replaced |> List.fold (fun (p: Project) reference -> p.RemoveProjectReference reference) project
    withoutProjects.WithMetadataReferences(Seq.append kept added)

let private openCSharp (workspace: MSBuildWorkspace) (paths: string list) =
    // Opening a project also opens the projects it references, so reuse those.
    let openProject (path: string) =
        match
            workspace.CurrentSolution.Projects
            |> Seq.tryFind (fun p -> not (isNull p.FilePath) && samePath p.FilePath path)
        with
        | Some project -> project.Id
        | None -> workspace.OpenProjectAsync(path).Result.Id

    let rec openAll opened remaining =
        match remaining with
        | [] -> Ok(Map.ofList opened)
        | path :: rest ->
            match (try Ok(openProject path) with e -> Error(e.GetBaseException().Message)) with
            | Error message -> Error(ProjectLoadFailed(path, message))
            | Ok id -> openAll ((pathKey path, id) :: opened) rest

    openAll [] paths

/// What has been checked so far, by project path key.
type private Progress =
    { Roslyn: Solution option
      Compilations: Map<string, Compilation>
      Results: Map<string, FSharpCheckProjectResults>
      /// Metadata by project.
      ProjectImages: Map<string, Image>
      /// The same metadata under every assembly path a compiler option may use for it.
      PathImages: Map<string, Image> }

let private checkIn (directory: string) (solution: LoadedSolution) (roslyn: Solution option) (csharpIds: Map<string, ProjectId>) =
    let stamp = DateTime.UtcNow
    let analysedFSharp = solution.Projects |> List.map (fun p -> pathKey p.ProjectFileName, p) |> Map.ofList
    let unanalysedFSharp = solution.UnanalysedFSharp |> List.map (fun p -> pathKey p.ProjectFileName, p) |> Map.ofList

    let csharpReferences =
        solution.CSharpProjects |> List.map (allReferences solution) |> Set.unionMany

    let pathsOf project = solution.AssemblyPaths[project] |> List.map pathKey

    let addImage project image progress =
        { progress with
            ProjectImages = progress.ProjectImages.Add(project, image)
            PathImages = pathsOf project |> List.fold (fun images path -> images.Add(path, image)) progress.PathImages }

    let assemblyFile project = Path.GetFileName solution.AssemblyPaths[project].Head

    let checkCSharp progress project =
        let images =
            allReferences solution project
            |> Set.toList
            |> List.filter (fun reference -> reference.EndsWith ".fsproj")
            |> List.choose (fun reference ->
                progress.ProjectImages.TryFind reference |> Option.map (fun image -> pathsOf reference, image))

        // Later projects must see this one with its F# references, so the changed solution is carried on.
        let roslynProject = progress.Roslyn.Value.GetProject csharpIds[project]

        let roslynProject =
            if images.IsEmpty then roslynProject else withFSharpReferences images roslynProject

        let compilation = roslynProject.GetCompilationAsync().Result

        match compilation.GetDiagnostics() |> Seq.filter (fun d -> d.Severity = DiagnosticSeverity.Error) |> Seq.toList with
        | [] ->
            use stream = new MemoryStream()
            compilation.Emit(stream, options = EmitOptions(metadataOnly = true)) |> ignore

            { progress with
                Roslyn = Some roslynProject.Solution
                Compilations = progress.Compilations.Add(project, compilation) }
            |> addImage project (createImage directory (assemblyFile project) (stream.ToArray()))
            |> Ok
        | errors -> Error(CompilationFailed(roslynProject.Name, errors |> List.map describeCSharp))

    let checkFSharp progress project (options: FSharpProjectOptions) =
        let options = withImages stamp progress.PathImages options

        let checkedProgress =
            if analysedFSharp.ContainsKey project then
                let results = solution.Checker.ParseAndCheckProject options |> Async.RunSynchronously

                // HasCriticalErrors stays false for ordinary type errors, so read the diagnostics.
                errorsOf options results.Diagnostics
                |> Result.map (fun () -> { progress with Results = progress.Results.Add(project, results) })
            else
                Ok progress

        checkedProgress
        |> Result.bind (fun progress ->
            if csharpReferences.Contains project then
                compileFSharp solution.Checker directory progress.PathImages options (assemblyFile project)
                |> Result.map (fun image -> addImage project image progress)
            else
                Ok progress)

    let step progress project =
        match analysedFSharp.TryFind project |> Option.orElse (unanalysedFSharp.TryFind project) with
        | Some options -> checkFSharp progress project options
        | None when csharpIds.ContainsKey project -> checkCSharp progress project
        | None -> Ok progress

    let start =
        { Roslyn = roslyn
          Compilations = Map.empty
          Results = Map.empty
          ProjectImages = Map.empty
          PathImages = Map.empty }

    solution.CSharpProjects @ (solution.Projects |> List.map (fun p -> p.ProjectFileName))
    |> inDependencyOrder solution
    |> List.fold (fun progress project -> progress |> Result.bind (fun progress -> step progress project)) (Ok start)
    |> Result.map (fun progress ->
        { FSharp = solution.Projects |> List.map (fun p -> progress.Results[pathKey p.ProjectFileName])
          CSharp = solution.CSharpProjects |> List.map (fun p -> progress.Compilations[pathKey p]) })

/// Checks each project after the ones it references, with Roslyn for C# and FCS for F#, failing on the first errors.
/// Where nothing else decides the order, C# comes first.
let check (solution: LoadedSolution) : Result<CheckedSolution, AnalysisError> =
    let directory = Directory.CreateTempSubdirectory "ballast-"

    try
        if solution.CSharpProjects.IsEmpty then
            checkIn directory.FullName solution None Map.empty
        else
            // Disposing the workspace stops its build host; the compilations stay usable.
            use workspace = MSBuildWorkspace.Create(dict solution.Properties)

            openCSharp workspace solution.CSharpProjects
            |> Result.bind (fun ids -> checkIn directory.FullName solution (Some workspace.CurrentSolution) ids)
    finally
        try
            directory.Delete true
        with _ ->
            ()
