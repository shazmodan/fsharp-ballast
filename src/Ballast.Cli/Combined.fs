/// The one JSON document an Azure DevOps run produces: every selected repository and solution, with its
/// status, and the analysis of each solution that was analysed.
module Ballast.Cli.Combined

open System
open System.Globalization
open System.Text.Encodings.Web
open Ballast.Cli.Batch

type RunInfo =
    { AdoUrl: string
      AnalysedAt: DateTimeOffset
      Level: string
      Profile: string
      DistanceThreshold: float
      WithRecommendations: bool
      /// Filter entries without wildcards that matched no repository.
      NotFound: string list }

let private statusName status =
    match status with
    | Passed -> "ok"
    | Gated -> "gate"
    | Failed -> "failed"
    | Skipped -> "skipped"

/// The statuses that are counted: each solution's, and a repository's own when it has no solutions.
let private countedStatuses (results: RepositoryResult list) =
    [ for repository in results do
          match repository.Solutions with
          | [] -> repository.Status
          | solutions -> yield! solutions |> List.map (fun s -> s.Status) ]

/// The components of a repository's analysed solutions, with each project counted once, identified by the path
/// of its project file: a name does not tell two projects apart. A project's numbers differ between solutions,
/// since Ca counts only dependents in the solution, so its components come from the solution where its Ca,
/// summed over its components, is highest; of two copies with the same Ca, the one whose solution path sorts
/// first. Dependents inside the project count the same in every solution, so those outside it decide.
let private repositoryComponents (repository: RepositoryResult) =
    // Lowercased as the loader compares project paths. All of a repository's solutions are in one clone.
    let projectOf (c: Ballast.Core.ComponentMetrics) = c.ProjectPath.ToLowerInvariant()
    let dependents (components: Ballast.Core.ComponentMetrics list) = components |> List.sumBy (fun c -> c.Ca)

    repository.Solutions
    |> List.choose (fun solution -> solution.Report |> Option.map (fun report -> solution.Solution, report.Components))
    |> List.collect (fun (solution, components) ->
        components |> List.groupBy projectOf |> List.map (fun (project, own) -> project, (solution, own)))
    |> List.groupBy fst
    |> List.collect (fun (_, copies) ->
        copies
        |> List.map snd
        |> List.sortWith (fun (solutionA, copyA) (solutionB, copyB) ->
            match compare (dependents copyB) (dependents copyA) with
            | 0 -> String.CompareOrdinal(solutionA, solutionB)
            | more -> more)
        |> List.head
        |> snd)

/// A URL without user info, query or fragment, which may carry secrets.
let private bareUrl (url: string) =
    match Uri.TryCreate(url, UriKind.Absolute) with
    | true, uri -> uri.GetComponents(UriComponents.SchemeAndServer ||| UriComponents.Path, UriFormat.UriEscaped)
    | _ -> ""

/// The document as JSON. Every string from outside goes through redact, and is made well-formed so that it
/// cannot stop the document being written; the default encoder escapes markup characters, so the document
/// is safe to show in a web page.
let json (redact: string -> string) (info: RunInfo) (results: RepositoryResult list) : string =
    let clean (text: string) = Names.wellFormed (redact text)

    Reports.writeJsonWith JavaScriptEncoder.Default (fun writer ->
        let string (name: string) (value: string) = writer.WriteString(name, clean value)

        let optionalString (name: string) (value: string option) =
            match value with
            | Some value -> string name value
            | None -> writer.WriteNull name

        writer.WriteStartObject()
        string "adoUrl" (bareUrl info.AdoUrl)
        writer.WriteString("analysedAt", info.AnalysedAt.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture))
        writer.WriteString("level", info.Level)
        writer.WriteString("profile", info.Profile)
        writer.WriteNumber("distanceThreshold", info.DistanceThreshold)

        let counted = countedStatuses results
        let count status = counted |> List.filter ((=) status) |> List.length
        writer.WriteStartObject "summary"
        writer.WriteNumber("repositories", results.Length)
        // Solution entries only; the status counts below also hold repositories that failed or were skipped
        // before any solution was analysed.
        writer.WriteNumber("solutions", results |> List.sumBy (fun r -> r.Solutions.Length))
        writer.WriteNumber("ok", count Passed)
        writer.WriteNumber("gate", count Gated)
        writer.WriteNumber("failed", count Failed)
        writer.WriteNumber("skipped", count Skipped)
        // Components of different repositories are never merged, even when their names are the same.
        Reports.writeScore writer (results |> List.collect repositoryComponents |> Ballast.Core.Metrics.balanceScore)
        writer.WriteEndObject()

        writer.WriteStartArray "notFound"

        for name in info.NotFound do
            writer.WriteStringValue(clean name)

        writer.WriteEndArray()
        writer.WriteStartArray "repositories"

        for repository in results do
            let selection = repository.Selection
            writer.WriteStartObject()
            string "project" selection.Repository.Project
            string "repository" selection.Repository.Name
            string "url" (bareUrl selection.Repository.RemoteUrl)
            optionalString "branch" (selection.Branch |> Option.orElse selection.Repository.DefaultBranch)
            optionalString "commit" repository.Commit
            writer.WriteString("status", statusName repository.Status)
            optionalString "reason" repository.Reason
            Reports.writeScore writer (repositoryComponents repository |> Ballast.Core.Metrics.balanceScore)
            writer.WriteStartArray "solutions"

            for solution in repository.Solutions do
                writer.WriteStartObject()
                string "solution" solution.Solution
                writer.WriteString("status", statusName solution.Status)
                optionalString "reason" solution.Reason

                match solution.Report with
                | Some report -> Reports.writeAnalysisWith clean writer info.WithRecommendations report
                | None ->
                    writer.WriteNull "components"
                    writer.WriteNull "summary"

                writer.WriteEndObject()

            writer.WriteEndArray()
            writer.WriteEndObject()

        writer.WriteEndArray()
        writer.WriteEndObject())
