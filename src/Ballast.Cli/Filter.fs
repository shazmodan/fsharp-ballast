/// The optional repos.json filter: which of the discovered repositories to analyse, and how.
module Ballast.Cli.Filter

open System
open System.Text.Json
open Ballast.Cli.AzureDevOps

type Entry =
    { /// A case-insensitive glob over the repository name.
      Name: string
      /// A case-insensitive glob over the project name, when given.
      Project: string option
      /// The solution or project to analyse instead of the solutions found.
      Path: string option
      /// The branch to use instead of the default branch.
      Branch: string option }

/// A repository to analyse, with the overrides of the filter entry that selected it.
type Selection =
    { Repository: Repository
      Path: string option
      Branch: string option }

type Selected =
    { Selections: Selection list
      /// Entries without wildcards that match no repository, which are likely typos.
      NotFound: string list
      /// Entries with wildcards that match no repository.
      Unmatched: string list }

let private optionalString (element: JsonElement) (name: string) =
    match element.TryGetProperty name with
    | true, value when value.ValueKind = JsonValueKind.String -> Some(value.GetString())
    | _ -> None

let private analysable (path: string) =
    [ ".sln"; ".slnx"; ".fsproj"; ".csproj" ]
    |> List.exists (fun extension -> path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))

let private entryOf (index: int) (element: JsonElement) : Result<Entry, string> =
    let fail message = Error $"Filter entry {index}: {message}"
    let path = optionalString element "path"

    match optionalString element "name" with
    | None
    | Some "" -> fail "\"name\" is missing."
    | Some _ when path |> Option.exists (Names.staysInside >> not) ->
        fail "\"path\" must be relative and stay inside the repository."
    | Some _ when path |> Option.exists (analysable >> not) -> fail "\"path\" must be a .sln, .slnx, .fsproj or .csproj file."
    | Some name ->
        Ok
            { Name = name
              Project = optionalString element "project"
              Path = path
              Branch = optionalString element "branch" }

/// Parses the filter: a JSON array of { "name", "project"?, "path"?, "branch"? } objects.
let parse (json: string) : Result<Entry list, string> =
    let document =
        try
            Ok(JsonDocument.Parse json)
        with :? JsonException as problem ->
            Error $"The filter is not valid JSON: {problem.Message}"

    match document with
    | Error e -> Error e
    | Ok document ->
        use document = document

        if document.RootElement.ValueKind <> JsonValueKind.Array then
            Error "The filter must be a JSON array of { \"name\" } objects."
        else
            document.RootElement.EnumerateArray()
            |> Seq.mapi entryOf
            |> Seq.fold
                (fun state entry ->
                    match state, entry with
                    | Error e, _
                    | _, Error e -> Error e
                    | Ok entries, Ok entry -> Ok(entry :: entries))
                (Ok [])
            |> Result.map List.rev

let private matches (entry: Entry) (repository: Repository) =
    Names.globMatches entry.Name repository.Name
    && entry.Project |> Option.forall (fun project -> Names.globMatches project repository.Project)

/// The repositories to analyse, in discovery order. Without a filter, all of them; with one, those that some
/// entry matches, each with the overrides of the first entry that matches it.
let select (filter: Entry list option) (repositories: Repository list) : Selected =
    match filter with
    | None ->
        { Selections = repositories |> List.map (fun r -> { Repository = r; Path = None; Branch = None })
          NotFound = []
          Unmatched = [] }
    | Some entries ->
        let unused = entries |> List.filter (fun entry -> not (repositories |> List.exists (matches entry)))

        { Selections =
            repositories
            |> List.choose (fun repository ->
                entries
                |> List.tryFind (fun entry -> matches entry repository)
                |> Option.map (fun entry ->
                    { Repository = repository
                      Path = entry.Path
                      Branch = entry.Branch }))
          NotFound = unused |> List.filter (fun e -> not (Names.hasWildcards e.Name)) |> List.map (fun e -> e.Name)
          Unmatched = unused |> List.filter (fun e -> Names.hasWildcards e.Name) |> List.map (fun e -> e.Name) }
