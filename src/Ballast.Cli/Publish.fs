/// Where batch mode puts each repository's report: a folder, an HTTP endpoint, or both.
module Ballast.Cli.Publish

open System
open System.IO
open System.Net.Http
open System.Net.Http.Headers
open System.Text

/// The value of an Authorization header that Azure DevOps accepts for a personal access token.
let basicAuthorization (token: string) =
    "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + token))

/// Replaces each secret, and the Basic header made from it, wherever they appear in text.
let redact (secrets: string list) (text: string) =
    secrets
    |> List.filter (fun secret -> secret <> "")
    |> List.fold
        (fun (text: string) secret ->
            let header = basicAuthorization secret
            text.Replace(header, "***").Replace(header.Substring "Basic ".Length, "***").Replace(secret, "***"))
        text

/// Fills in {project}, {repo}, {solution} and {commit} in a URL template, URL-encoding each value.
/// A value of . or .. is encoded too, so it cannot move up a level in the URL's path.
let expandUrl (template: string) (project: string) (repo: string) (solution: string) (commit: string) =
    let encode (value: string) =
        if value <> "" && value.Trim('.') = "" then
            String.replicate value.Length "%2E"
        else
            Uri.EscapeDataString value

    template
        .Replace("{project}", encode project)
        .Replace("{repo}", encode repo)
        .Replace("{solution}", encode solution)
        .Replace("{commit}", encode commit)

/// The file name of a solution's report: its path with / as _, made safe, plus .json.
let reportFileName (solution: string) =
    Names.safe (solution.Replace('\\', '/').Replace('/', '_')) + ".json"

let private shortened (text: string) =
    let text = text.Trim()
    if text.Length > 200 then text.Substring(0, 200) + "…" else text

/// The URL without its query or fragment, which may carry secrets, for messages.
let private shown (url: string) =
    match Uri.TryCreate(url, UriKind.Absolute) with
    | true, uri -> uri.GetLeftPart UriPartial.Path
    | _ -> "the publish URL"

/// The client for publishing. It follows no redirects, so a token goes only to the URL given; a redirect
/// is a response that is not 2xx and so a failure.
let createClient () =
    new HttpClient(new HttpClientHandler(AllowAutoRedirect = false))

/// Sends the report to the URL. Any response that is not 2xx is an error.
let toUrl (client: HttpClient) (method: HttpMethod) (token: string option) (url: string) (json: string) : Result<unit, string> =
    let secrets = Option.toList token

    try
        use request = new HttpRequestMessage(method, url)
        request.Content <- new StringContent(json, Encoding.UTF8, "application/json")

        match token with
        | Some token -> request.Headers.Authorization <- AuthenticationHeaderValue.Parse(basicAuthorization token)
        | None -> ()

        use response = client.SendAsync(request).GetAwaiter().GetResult()

        if response.IsSuccessStatusCode then
            Ok()
        else
            let body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            Error $"publishing to {shown url} failed with {int response.StatusCode} {response.ReasonPhrase}: {redact secrets (shortened body)}"
    with
    | :? HttpRequestException
    | :? Threading.Tasks.TaskCanceledException
    | :? UriFormatException
    | :? InvalidOperationException as problem -> Error $"publishing to {shown url} failed: {redact secrets problem.Message}"

/// Writes the report to <directory>/<project>/<repo>/<solution path with / as _>.json and returns that path.
let toDirectory (directory: string) (project: string) (repo: string) (solution: string) (json: string) : Result<string, string> =
    let parts = [ Names.safe project; Names.safe repo; reportFileName solution ]

    match parts |> List.tryFind (Names.usable >> not) with
    | Some name -> Error $"\"{name}\" cannot be used as a folder or file name."
    | None ->

    try
        let folder = Path.Combine(directory, parts[0], parts[1])
        Directory.CreateDirectory folder |> ignore
        let path = Path.Combine(folder, parts[2])
        File.WriteAllText(path, json)
        Ok path
    with
    | :? IOException
    | :? UnauthorizedAccessException as problem -> Error $"writing the report to {directory} failed: {problem.Message}"
