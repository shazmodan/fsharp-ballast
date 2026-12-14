/// The Azure DevOps Server REST API calls that find repositories and the solutions in them.
module Ballast.Cli.AzureDevOps

open System
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text.Json

type Repository =
    { Id: string
      Name: string
      Project: string
      RemoteUrl: string
      /// The default branch without refs/heads/; None for an empty repository.
      DefaultBranch: string option
      Disabled: bool }

let private apiVersion = "api-version=7.0"

let private parseJson (json: string) (read: JsonElement -> 'a) : Result<'a, string> =
    try
        use document = JsonDocument.Parse json

        match document.RootElement.ValueKind, document.RootElement.TryGetProperty "value" with
        | JsonValueKind.Object, (true, value) when value.ValueKind = JsonValueKind.Array -> Ok(read value)
        | _ -> Error "the response has no \"value\" list."
    with
    | :? JsonException
    | :? InvalidOperationException
    | :? Collections.Generic.KeyNotFoundException as problem -> Error $"the response is not the expected JSON: {problem.Message}"

let private stringOf (element: JsonElement) (name: string) =
    match element.TryGetProperty name with
    | true, value when value.ValueKind = JsonValueKind.String -> Some(value.GetString())
    | _ -> None

let private isTrue (element: JsonElement) (name: string) =
    match element.TryGetProperty name with
    | true, value -> value.ValueKind = JsonValueKind.True
    | _ -> false

/// The repositories in a git/repositories response, disabled and empty ones included.
let parseRepositories (json: string) : Result<Repository list, string> =
    parseJson json (fun value ->
        [ for repo in value.EnumerateArray() do
              match stringOf repo "id", stringOf repo "name", stringOf repo "remoteUrl" with
              | Some id, Some name, Some remoteUrl ->
                  let project =
                      match repo.TryGetProperty "project" with
                      | true, project -> stringOf project "name"
                      | _ -> None

                  { Id = id
                    Name = name
                    Project = project |> Option.defaultValue ""
                    RemoteUrl = remoteUrl
                    DefaultBranch =
                      stringOf repo "defaultBranch"
                      |> Option.map (fun branch ->
                          if branch.StartsWith "refs/heads/" then branch.Substring "refs/heads/".Length else branch)
                    Disabled = isTrue repo "isDisabled" }
              | _ -> () ])

/// The .sln and .slnx files in an items response, relative to the repository root and sorted.
let parseSolutionPaths (json: string) : Result<string list, string> =
    parseJson json (fun value ->
        [ for item in value.EnumerateArray() do
              match stringOf item "path" with
              | Some path when
                  not (isTrue item "isFolder")
                  && (path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
                      || path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
                  ->
                  path.TrimStart '/'
              | _ -> () ]
        |> List.sort)

let private isHttps (url: string) =
    match Uri.TryCreate(url, UriKind.Absolute) with
    | true, uri -> uri.Scheme = Uri.UriSchemeHttps
    | _ -> false

/// The URL without its query, for messages.
let private shown (url: string) =
    match Uri.TryCreate(url, UriKind.Absolute) with
    | true, uri -> uri.GetLeftPart UriPartial.Path
    | _ -> url

let private get (client: HttpClient) (token: string option) (url: string) : Result<string, string> =
    if token.IsSome && not (isHttps url) then
        Error "the token is only sent over https; use an https --ado-url."
    else
        try
            use request = new HttpRequestMessage(HttpMethod.Get, url)

            token
            |> Option.iter (fun token -> request.Headers.Authorization <- AuthenticationHeaderValue.Parse(Publish.basicAuthorization token))

            use response = client.SendAsync(request).GetAwaiter().GetResult()
            let body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult()

            match response.StatusCode with
            | status when response.IsSuccessStatusCode -> Ok body
            | HttpStatusCode.Unauthorized
            | HttpStatusCode.Forbidden ->
                Error
                    $"{shown url} refused the token ({int response.StatusCode}); it needs Code (Read) on the repositories, from the variable in --token-env (default BALLAST_PAT)."
            | status -> Error $"{shown url} answered {int status} {response.ReasonPhrase}."
        with
        | :? HttpRequestException
        | :? Threading.Tasks.TaskCanceledException
        | :? UriFormatException
        | :? InvalidOperationException as problem -> Error $"{shown url} could not be reached: {problem.Message}"
        |> Result.mapError (Publish.redact (Option.toList token))

let private apiRoot (adoUrl: string) = adoUrl.TrimEnd '/'

/// The repositories under a collection or project URL. The same route lists every project's repositories
/// at a collection and one project's at a project.
let listRepositories (client: HttpClient) (adoUrl: string) (token: string option) : Result<Repository list, string> =
    get client token $"{apiRoot adoUrl}/_apis/git/repositories?{apiVersion}"
    |> Result.bind (fun json -> parseRepositories json |> Result.mapError (fun e -> $"Listing repositories: {e}"))

/// The solution files in a repository, on the given branch or else its default branch.
let listSolutions
    (client: HttpClient)
    (adoUrl: string)
    (token: string option)
    (repository: Repository)
    (branch: string option)
    : Result<string list, string> =
    let version =
        match branch with
        | Some branch -> $"&versionDescriptor.versionType=branch&versionDescriptor.version={Uri.EscapeDataString branch}"
        | None -> ""

    let id = Uri.EscapeDataString repository.Id

    get client token $"{apiRoot adoUrl}/_apis/git/repositories/{id}/items?recursionLevel=Full{version}&{apiVersion}"
    |> Result.bind (fun json -> parseSolutionPaths json |> Result.mapError (fun e -> $"Listing the files of {repository.Name}: {e}"))

/// The repository's clone URL, provided it is on the same scheme, host and port as the Azure DevOps URL,
/// so that an API response cannot send the token to another server.
let cloneUrl (adoUrl: string) (repository: Repository) : Result<string, string> =
    match Uri.TryCreate(adoUrl, UriKind.Absolute), Uri.TryCreate(repository.RemoteUrl, UriKind.Absolute) with
    | (true, ado), (true, remote) when ado.GetLeftPart UriPartial.Authority = UriBuilder(remote, UserName = "", Password = "").Uri.GetLeftPart UriPartial.Authority ->
        // The token goes in a header, so a user name in the URL is not needed; it is dropped.
        Ok(UriBuilder(remote, UserName = "", Password = "").Uri.AbsoluteUri)
    | _, (true, remote) ->
        Error $"its clone URL is on {Names.printable (remote.GetLeftPart UriPartial.Authority)}, not on the --ado-url server; it is not cloned."
    | _ -> Error "its clone URL is not a valid URL."
