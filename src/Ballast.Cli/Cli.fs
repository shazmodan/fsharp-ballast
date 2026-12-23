module Ballast.Cli.Cli

open System
open System.IO
open System.Text.RegularExpressions
open Argu
open Ballast.Core
open Ballast.Analysis
open Ballast.Analysis.ProjectLoader
open Ballast.Cli.Args

/// Highest distance first, then components with no distance, each group by name.
let private reportOrder (row: ComponentMetrics) =
    (match row.D with
     | Some d -> 0, -d
     | None -> 1, 0.0),
    row.Name

let private describe error =
    match error with
    | ProjectLoadFailed(path, message) -> $"Could not load {path}: {message}"
    | CompilationFailed(project, errors) ->
        $"Project {project} has compile errors:" :: (errors |> List.map (fun e -> "  " + e))
        |> String.concat "\n"


let private render format withRecommendations report =
    match format with
    | Table -> Reports.table withRecommendations report
    | Json -> Reports.json withRecommendations report
    | Csv -> Reports.csv withRecommendations report
    | Html -> HtmlReport.html withRecommendations report
    // executeSingle refuses it before anything is analysed.
    | Sarif -> invalidOp "SARIF is only for --compare."

let private levelOf option =
    match option with
    | LevelOption.Project -> Metrics.Level.Project, "project"
    | LevelOption.Namespace -> Metrics.Level.Namespace, "namespace"
    | LevelOption.Module -> Metrics.Level.Module, "module"

let private profileOf option =
    match option with
    | Functional -> Metrics.Profile.Functional, "functional"
    | Classic -> Metrics.Profile.Classic, "classic"

/// The analysis options shared by both modes, or the name of an option whose value is out of range.
type private Settings =
    { Options: Pipeline.AnalyseOptions
      LevelName: string
      ProfileName: string
      MaxDistance: float option
      FailZones: Zone list
      MinScore: int option
      /// Globs over component names.
      Excluded: string list
      WithRecommendations: bool }

let private settingsOf (arguments: ParseResults<Arguments>) : Result<Settings, string> =
    let level, levelName = levelOf (arguments.GetResult(Level, defaultValue = LevelOption.Namespace))
    let profile, profileName = profileOf (arguments.GetResult(Profile, defaultValue = Functional))
    let threshold = arguments.GetResult(Distance_Threshold, defaultValue = 0.5)
    let maxDistance = arguments.TryGetResult Max_Distance
    let effectThreshold = arguments.GetResult(Effect_Threshold, defaultValue = 0.25)

    let failZones =
        arguments.GetResults Fail_On_Zone
        |> List.map (fun zone ->
            match zone with
            | ZoneOption.Pain -> Pain
            | ZoneOption.Uselessness -> Uselessness)
        |> List.distinct

    let outOfRange =
        [ "--distance-threshold", Some threshold
          "--max-distance", maxDistance
          "--effect-threshold", Some effectThreshold ]
        |> List.tryPick (fun (name, value) ->
            match value with
            // Written so that NaN, which every comparison rejects, is out of range too.
            | Some value when not (value >= 0.0 && value <= 1.0) -> Some name
            | _ -> None)

    let minScore = arguments.TryGetResult Min_Score

    match outOfRange with
    | Some name -> Error $"ERROR: {name} must be between 0 and 1."
    | None when minScore |> Option.exists (fun score -> score < 0 || score > 100) ->
        Error "ERROR: --min-score must be between 0 and 100."
    | None ->
        Ok
            { Options =
                { Load =
                    { Restore = not (arguments.Contains No_Restore)
                      IncludeTests = arguments.Contains Include_Tests
                      Configuration = arguments.TryGetResult Configuration
                      Framework = arguments.TryGetResult Framework }
                  IncludeExternal = arguments.Contains Include_External
                  Metrics =
                    { Level = level
                      Profile = profile
                      DistanceThreshold = threshold
                      EffectThreshold = effectThreshold } }
              LevelName = levelName
              ProfileName = profileName
              MaxDistance = maxDistance
              FailZones = failZones
              MinScore = minScore
              Excluded = arguments.GetResults Exclude
              WithRecommendations = not (arguments.Contains No_Recommendations) }

/// Analyses one project or solution into a report.
let private analyse (settings: Settings) (path: string) : Result<Reports.Report, string> =
    match Pipeline.analyse settings.Options path with
    | Error error -> Error(describe error)
    | Ok components ->
        let shown =
            components
            |> List.filter (fun row -> not (settings.Excluded |> List.exists (fun glob -> Names.globMatches glob row.Name)))

        Ok
            { Level = settings.LevelName
              Profile = settings.ProfileName
              DistanceThreshold = settings.Options.Metrics.DistanceThreshold
              Components = shown |> List.sortBy reportOrder
              Summary = Metrics.summarize shown }

/// The lines that explain why a report trips --max-distance, --fail-on-zone or --min-score; empty when it
/// passes. A report without a balance score does not trip --min-score.
let private gateLines (settings: Settings) (report: Reports.Report) : string list =
    let beyond =
        match settings.MaxDistance with
        | Some limit -> report.Components |> List.filter (fun row -> row.D |> Option.exists (fun d -> d > limit))
        | None -> []

    let zoned =
        report.Components
        |> List.filter (fun row -> row.Zone |> Option.exists (fun z -> List.contains z settings.FailZones))

    [ if not beyond.IsEmpty then
          $"Components beyond --max-distance {settings.MaxDistance.Value}:"

          for row in beyond do
              $"  {row.Name} (D = {Reports.formatNumber row.D})"
      if not zoned.IsEmpty then
          "Components in a zone named by --fail-on-zone:"

          for row in zoned do
              $"  {row.Name} ({Reports.zoneName row.Zone.Value})"
      match settings.MinScore, report.Summary.BalanceScore with
      | Some minimum, Some score when score < minimum -> $"Balance score {score}/100 is below --min-score {minimum}."
      | _ -> () ]

/// Analyses one project or solution into a report and the lines that explain the gates it trips.
let private analyseWithGates (settings: Settings) (path: string) : Result<Reports.Report * string list, string> =
    analyse settings path |> Result.map (fun report -> report, gateLines settings report)

/// The analysis an Azure DevOps run makes of each solution with these arguments, or the error that rejects
/// them.
let batchAnalysis (arguments: ParseResults<Arguments>) : Result<string -> Result<Reports.Report * string list, string>, string> =
    settingsOf arguments |> Result.map analyseWithGates

let private batchOnlyOptions (arguments: ParseResults<Arguments>) =
    [ arguments.Contains Publish_Url, "--publish-url"
      arguments.Contains Publish_Method, "--publish-method"
      arguments.Contains Token_Env, "--token-env"
      arguments.Contains Publish_Token_Env, "--publish-token-env"
      arguments.Contains Work_Dir, "--work-dir"
      arguments.Contains Repo_Filter, "--filter" ]
    |> List.tryPick (fun (given, name) -> if given then Some name else None)

/// The options of a report, which mean nothing for --facts and --compare. They are refused rather than ignored,
/// so that nobody takes a gate for active that is not.
let private reportOnlyOptions (arguments: ParseResults<Arguments>) =
    [ arguments.Contains Profile, "--profile"
      arguments.Contains Include_External, "--include-external"
      arguments.Contains Distance_Threshold, "--distance-threshold"
      arguments.Contains Max_Distance, "--max-distance"
      arguments.Contains Effect_Threshold, "--effect-threshold"
      arguments.Contains Fail_On_Zone, "--fail-on-zone"
      arguments.Contains Min_Score, "--min-score"
      arguments.Contains No_Recommendations, "--no-recommendations" ]
    |> List.tryPick (fun (given, name) -> if given then Some name else None)

/// Whether --format, --output and --fail-on-warning fit the rest.
let private checkComparison (arguments: ParseResults<Arguments>) : Result<unit, string> =
    let format = arguments.TryGetResult Format

    match arguments.Contains Write_Facts, arguments.Contains Compare_With with
    | false, false when arguments.Contains Fail_On_Warning -> Error "ERROR: --fail-on-warning can only be used with --compare."
    | false, false when format = Some Sarif -> Error "ERROR: --format sarif can only be used with --compare."
    | false, false -> Ok()
    | _, compares ->
        match reportOnlyOptions arguments with
        | Some name -> Error $"ERROR: {name} cannot be used with --facts or --compare."
        | None when compares && (format = Some Csv || format = Some Html) ->
            Error "ERROR: --format must be table, json or sarif with --compare."
        | None when not compares && format.IsSome -> Error "ERROR: --format cannot be used with --facts alone; the file is always JSON."
        | None when not compares && arguments.Contains Output ->
            Error "ERROR: --output cannot be used with --facts alone, which names its own file."
        | None when not compares && arguments.Contains Fail_On_Warning ->
            Error "ERROR: --fail-on-warning can only be used with --compare."
        | None -> Ok()

let private tryFile (action: unit -> 'value) (describe: string -> string) : Result<'value, string> =
    try
        Ok(action ())
    with
    | :? IOException
    | :? UnauthorizedAccessException
    | :? ArgumentException
    | :? NotSupportedException as problem -> Error(describe problem.Message)

/// The facts in a file, if they were made with the same settings.
let private readFacts (current: FactsFile.Settings) (file: string) : Result<Facts, string> =
    tryFile (fun () -> File.ReadAllText file) (fun reason -> $"ERROR: could not read {file}: {reason}")
    |> Result.bind (fun text ->
        FactsFile.read text |> Result.mapError (fun reason -> $"ERROR: {file} cannot be used with --compare: {reason}."))
    |> Result.bind (fun (settings, facts) ->
        let differs =
            [ settings.Level <> current.Level, "--level"
              settings.IncludeTests <> current.IncludeTests, "--include-tests"
              settings.Configuration <> current.Configuration, "--configuration"
              settings.Framework <> current.Framework, "--framework" ]
            |> List.tryPick (fun (differs, name) -> if differs then Some name else None)

        match differs with
        | Some name -> Error $"ERROR: {file} was made with another {name}, so it cannot be compared."
        | None -> Ok facts)

/// Runs --facts, --compare or both.
let private executeComparison (arguments: ParseResults<Arguments>) (settings: Settings) (path: string) (stdout: TextWriter) (stderr: TextWriter) =
    let current: FactsFile.Settings =
        { Level = settings.LevelName
          IncludeTests = settings.Options.Load.IncludeTests
          Configuration = settings.Options.Load.Configuration
          Framework = settings.Options.Load.Framework }

    let write (file: string) (text: string) =
        tryFile (fun () -> File.WriteAllText(file, text)) (fun reason -> $"ERROR: could not write {file}: {reason}")

    let report (before: Facts) (after: Facts) =
        let isShown (finding: Compare.Finding) =
            not (settings.Excluded |> List.exists (fun glob -> Names.globMatches glob finding.Component))

        let findings = Compare.compare before after |> List.filter isShown

        let text =
            match arguments.TryGetResult Format with
            | Some Json -> Findings.json findings
            | Some Sarif -> Findings.sarif findings
            | _ -> Findings.text findings

        match arguments.TryGetResult Output with
        | Some file ->
            write file text |> Result.map (fun () -> stdout.WriteLine $"Findings written to {Path.GetFullPath file}")
        | None -> Ok(stdout.Write text)
        |> Result.map (fun () -> Findings.warnings findings)

    // The facts are read first, so that a bad file is known before the analysis, which takes long.
    let result =
        match arguments.TryGetResult Compare_With with
        | Some file -> readFacts current file |> Result.map Some
        | None -> Ok None
        |> Result.bind (fun before ->
            Pipeline.facts settings.Options path
            |> Result.mapError describe
            |> Result.bind (fun after ->
                match arguments.TryGetResult Write_Facts with
                | Some file ->
                    write file (FactsFile.write current after)
                    |> Result.map (fun () ->
                        // With --compare, the output is the findings only.
                        if before.IsNone then
                            stdout.WriteLine $"Facts written to {Path.GetFullPath file}")
                | None -> Ok()
                |> Result.bind (fun () ->
                    match before with
                    | Some before -> report before after
                    | None -> Ok 0)))

    match result with
    | Error message ->
        stderr.WriteLine(Names.printableLines message)
        2
    | Ok warnings when warnings > 0 && arguments.Contains Fail_On_Warning ->
        stderr.WriteLine $"--fail-on-warning: the change has warnings ({warnings})."
        1
    | Ok _ -> 0

let private executeSingle (arguments: ParseResults<Arguments>) (path: string) (stdout: TextWriter) (stderr: TextWriter) =
    match batchOnlyOptions arguments, checkComparison arguments |> Result.bind (fun () -> settingsOf arguments) with
    | Some name, _ ->
        stderr.WriteLine $"ERROR: {name} can only be used with --ado-url."
        2
    | None, Error message ->
        stderr.WriteLine message
        2
    | None, Ok settings when arguments.Contains Write_Facts || arguments.Contains Compare_With ->
        executeComparison arguments settings path stdout stderr
    | None, Ok settings ->
        match analyse settings path with
        | Error message ->
            stderr.WriteLine(Names.printableLines message)
            2
        | Ok report ->
            let text =
                render (arguments.GetResult(Format, defaultValue = Table)) settings.WithRecommendations report

            match arguments.TryGetResult Output with
            | Some file ->
                File.WriteAllText(file, text)
                stdout.WriteLine $"Report written to {Path.GetFullPath file}"
            | None -> stdout.Write text

            match gateLines settings report with
            | [] -> 0
            | lines ->
                for line in lines do
                    stderr.WriteLine line

                1

/// The tokens in the named environment variables, which are then removed from this process's environment so
/// that the restore and MSBuild evaluation of analysed repositories cannot read them. Each is (name given on
/// the command line, name to use); a variable named on the command line must be set, the default one may be
/// missing, which means no token. All values are read before any variable is removed, so one variable may
/// serve as both.
let private takeTokens (variables: (string option * string) list) : Result<string option, string> list =
    let values =
        variables |> List.map (fun (explicitName, name) -> explicitName, name, Environment.GetEnvironmentVariable name)

    for _, name, _ in values do
        Environment.SetEnvironmentVariable(name, null)

    values
    |> List.map (fun (explicitName, name, value) ->
        match value, explicitName with
        | value, _ when not (String.IsNullOrEmpty value) -> Ok(Some value)
        | _, Some _ -> Error $"ERROR: the environment variable {name} is not set."
        | _, None -> Ok None)

/// Whether a URL given for --ado-url or --publish-url is absolute http(s) without credentials; tokens are
/// passed through the environment instead.
let private validServiceUrl (url: string) =
    match Uri.TryCreate(url, UriKind.Absolute) with
    | true, uri -> (uri.Scheme = Uri.UriSchemeHttps || uri.Scheme = Uri.UriSchemeHttp) && uri.UserInfo = ""
    | _ -> false

/// The filter from --filter, or from ./repos.json when that exists, or None.
let private readFilter (explicitFile: string option) (stdout: TextWriter) : Result<Filter.Entry list option, string> =
    let file =
        match explicitFile with
        | Some file -> Some file
        | None when File.Exists "repos.json" ->
            let file = Path.GetFullPath "repos.json"
            stdout.WriteLine $"Using filter {Names.printable file}"
            Some file
        | None -> None

    match file with
    | None -> Ok None
    | Some file ->
        match (try Ok(File.ReadAllText file) with problem -> Error problem.Message) with
        | Ok json -> Filter.parse json |> Result.map Some
        | Error message -> Error $"Could not read the filter {file}: {message}"

let private executeBatch (arguments: ParseResults<Arguments>) (adoUrl: string) (stdout: TextWriter) (stderr: TextWriter) =
    let output = arguments.TryGetResult Output
    let publishUrl = arguments.TryGetResult Publish_Url
    let isHttps (url: string) = Uri(url).Scheme = Uri.UriSchemeHttps

    let checks =
        if arguments.Contains Format then
            Error "ERROR: --format cannot be used with --ado-url; the run's document is always JSON."
        elif arguments.Contains Write_Facts || arguments.Contains Compare_With || arguments.Contains Fail_On_Warning then
            Error "ERROR: --facts, --compare and --fail-on-warning cannot be used with --ado-url."
        elif output.IsNone && publishUrl.IsNone then
            Error "ERROR: --ado-url needs --output, --publish-url or both."
        elif
            publishUrl
            |> Option.exists (fun url -> [ "{project}"; "{repo}"; "{solution}"; "{commit}" ] |> List.exists url.Contains)
        then
            Error "ERROR: --publish-url no longer takes {project}, {repo}, {solution} or {commit}; it receives one document for the whole run."
        elif not (validServiceUrl adoUrl) then
            Error "ERROR: --ado-url must be an absolute http or https URL without credentials."
        elif publishUrl |> Option.exists (validServiceUrl >> not) then
            Error "ERROR: --publish-url must be an absolute http or https URL without credentials; use --publish-token-env for a token."
        else
            // Both tokens are taken before the filter and the settings are checked, so they leave the environment
            // even when one of those checks fails. The argument checks above exit before anything runs.
            let tokenEnv = arguments.TryGetResult Token_Env
            let publishTokenEnv = arguments.TryGetResult Publish_Token_Env

            let tokens =
                takeTokens (
                    (tokenEnv, tokenEnv |> Option.defaultValue "BALLAST_PAT")
                    :: (publishTokenEnv |> Option.map (fun name -> Some name, name) |> Option.toList)
                )

            let token = List.head tokens
            let publishToken = tokens |> List.tryItem 1 |> Option.defaultValue (Ok None)

            match token, publishToken with
            | Error message, _
            | _, Error message -> Error message
            | Ok(Some _), _ when not (isHttps adoUrl) ->
                Error "ERROR: the token is only sent over https; use an https --ado-url."
            | Ok _, Ok(Some _) when publishUrl |> Option.exists (isHttps >> not) ->
                Error "ERROR: the --publish-token-env token is only sent over https; use an https --publish-url."
            | Ok token, Ok publishToken ->
                settingsOf arguments
                |> Result.bind (fun settings ->
                    readFilter (arguments.TryGetResult Repo_Filter) stdout
                    |> Result.map (fun filter -> settings, filter, token, publishToken))

    match checks with
    | Error message ->
        stderr.WriteLine(Names.printable message)
        2
    | Ok(settings, filter, token, publishToken) ->
        use client = Publish.createClient ()
        let secrets = List.choose id [ token; publishToken ]

        match AzureDevOps.listRepositories client adoUrl token with
        | Error message ->
            stderr.WriteLine $"ERROR: {Names.printable (Publish.redact secrets message)}"
            2
        | Ok repositories ->
            let selected = Filter.select filter repositories

            for name in selected.Unmatched do
                stdout.WriteLine $"Filter entry {Names.printable name} matches no repository."

            for name in selected.NotFound do
                stderr.WriteLine $"{Names.printable name}: NOT FOUND: no repository under --ado-url has this name."

            if selected.Selections.IsEmpty then
                stdout.WriteLine "No repositories to analyse."

            let method =
                match arguments.GetResult(Publish_Method, defaultValue = PublishMethodOption.Put) with
                | PublishMethodOption.Put -> Net.Http.HttpMethod.Put
                | PublishMethodOption.Post -> Net.Http.HttpMethod.Post

            let listSolutions (selection: Filter.Selection) =
                AzureDevOps.listSolutions client adoUrl token selection.Repository selection.Branch

            let clone (selection: Filter.Selection) target =
                AzureDevOps.cloneUrl adoUrl selection.Repository
                |> Result.bind (fun url -> Git.clone token url selection.Branch target)

            let steps: Batch.Steps =
                { ListSolutions = listSolutions
                  Clone = clone
                  Analyse = analyseWithGates settings }

            let results = Batch.run steps secrets (arguments.TryGetResult Work_Dir) selected.Selections stdout stderr

            let info: Combined.RunInfo =
                { AdoUrl = adoUrl
                  AnalysedAt = DateTimeOffset.UtcNow
                  Level = settings.LevelName
                  Profile = settings.ProfileName
                  DistanceThreshold = settings.Options.Metrics.DistanceThreshold
                  WithRecommendations = settings.WithRecommendations
                  NotFound = selected.NotFound }

            let document =
                try
                    Ok(Combined.json (Publish.redact secrets) info results)
                with problem ->
                    Error $"could not build the report: {problem.Message}"

            // The document is published even when some repositories failed; the exit code still says so.
            let written =
                match document, output with
                | Error message, _ ->
                    stderr.WriteLine $"ERROR: {Names.printable (Publish.redact secrets message)}"
                    false
                | Ok document, Some file ->
                    try
                        let path = Path.GetFullPath file
                        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
                        File.WriteAllText(path, document)
                        stdout.WriteLine $"Report written to {Names.printable path}"
                        true
                    with problem ->
                        stderr.WriteLine $"ERROR: could not write {Names.printable file}: {Names.printable problem.Message}"
                        false
                | Ok _, None -> true

            let sent =
                match document, publishUrl with
                | Error _, _ -> false
                | Ok document, Some url ->
                    if Uri(url).Scheme = Uri.UriSchemeHttp then
                        stderr.WriteLine "Warning: --publish-url is plain http, so the report is sent unencrypted."

                    match Publish.toUrl client method publishToken url document with
                    | Ok() ->
                        stdout.WriteLine "Report published."
                        true
                    | Error message ->
                        stderr.WriteLine $"ERROR: {Names.printable (Publish.redact secrets message)}"
                        false
                | Ok _, None -> true

            if not selected.NotFound.IsEmpty || not written || not sent then
                2
            else
                Batch.exitCode results

let private execute (arguments: ParseResults<Arguments>) (usage: string) (stdout: TextWriter) (stderr: TextWriter) =
    match arguments.TryGetResult Path, arguments.TryGetResult Ado_Url with
    | Some path, None -> executeSingle arguments path stdout stderr
    | None, Some adoUrl -> executeBatch arguments adoUrl stdout stderr
    | Some _, Some _ ->
        stderr.WriteLine "ERROR: give either a path or --ado-url, not both."
        2
    | None, None ->
        stderr.WriteLine "ERROR: give either a path or --ado-url."
        stderr.Write usage
        2

/// Runs the tool and returns the exit code: 0 success, 1 --max-distance exceeded, a component in a
/// --fail-on-zone zone or the balance score below --min-score, 2 bad arguments or analysis failed. With --ado-url: 2 if any repository or solution
/// failed or a filter entry found nothing, otherwise 1 if any tripped a gate.
let run (argv: string[]) (stdout: TextWriter) (stderr: TextWriter) : int =
    let parser = ArgumentParser.Create<Arguments>(programName = "fsharp-ballast")

    try
        let arguments = parser.Parse argv

        // Argu takes an unknown flag as the main command, so reject it here.
        match arguments.TryGetResult Path with
        | Some path when path.StartsWith "-" ->
            stderr.WriteLine $"ERROR: unrecognized argument: '{path}'."
            stderr.Write(parser.PrintUsage())
            2
        | _ -> execute arguments (parser.PrintUsage()) stdout stderr
    with :? ArguParseException as problem ->
        if problem.ErrorCode = ErrorCode.HelpText then
            stdout.Write problem.Message
            0
        else
            stderr.Write problem.Message
            2
