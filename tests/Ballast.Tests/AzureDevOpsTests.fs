module Ballast.Tests.AzureDevOpsTests

open System.Net
open System.Net.Http
open System.Text
open Expecto
open Ballast.Cli

let private repositoriesJson =
    """{ "count": 4, "value": [
         { "id": "1111", "name": "Orders", "project": { "name": "Shop" }, "remoteUrl": "https://ado.example/DefaultCollection/Shop/_git/Orders", "defaultBranch": "refs/heads/main", "size": 1024, "isDisabled": false },
         { "id": "2222", "name": "Old", "project": { "name": "Shop" }, "remoteUrl": "https://ado.example/DefaultCollection/Shop/_git/Old", "defaultBranch": "refs/heads/main", "size": 10, "isDisabled": true },
         { "id": "3333", "name": "Empty", "project": { "name": "Shop" }, "remoteUrl": "https://ado.example/DefaultCollection/Shop/_git/Empty", "size": 0 },
         { "id": "4444", "name": "Billing", "project": { "name": "Finance" }, "remoteUrl": "https://ado.example/DefaultCollection/Finance/_git/Billing", "defaultBranch": "refs/heads/develop", "size": 2048 } ] }"""

let private itemsJson =
    """{ "count": 6, "value": [
         { "path": "/", "isFolder": true },
         { "path": "/src", "isFolder": true },
         { "path": "/src/Orders.sln", "gitObjectType": "blob" },
         { "path": "/Build.slnx", "gitObjectType": "blob" },
         { "path": "/src/Orders.fsproj", "gitObjectType": "blob" },
         { "path": "/odd.sln", "isFolder": true } ] }"""

let private orders: AzureDevOps.Repository =
    { Id = "1111"
      Name = "Orders"
      Project = "Shop"
      RemoteUrl = "https://ado.example/DefaultCollection/Shop/_git/Orders"
      DefaultBranch = Some "main"
      Disabled = false }

/// Answers every request with the given status and body, and remembers each request's URL and Authorization.
type private Handler(status: HttpStatusCode, body: string) =
    inherit HttpMessageHandler()
    member val Requests = ResizeArray<string * string option>()

    override this.SendAsync(request, _) =
        task {
            this.Requests.Add(string request.RequestUri, request.Headers.Authorization |> Option.ofObj |> Option.map string)
            return new HttpResponseMessage(status, Content = new StringContent(body, Encoding.UTF8, "application/json"))
        }

[<Tests>]
let tests =
    testList "AzureDevOps" [
        test "the repository list gives every repository with its project, default branch and whether it is disabled" {
            let repositories = Expect.wantOk (AzureDevOps.parseRepositories repositoriesJson) "parses"

            Expect.equal
                (repositories |> List.map (fun r -> r.Name, r.Project, r.DefaultBranch, r.Disabled))
                [ "Orders", "Shop", Some "main", false
                  "Old", "Shop", Some "main", true
                  "Empty", "Shop", None, false
                  "Billing", "Finance", Some "develop", false ]
                "repositories"

            Expect.equal repositories.Head orders "all fields"
        }

        test "a repository whose size is missing is still listed when it has a default branch" {
            let json =
                """{ "value": [ { "id": "1", "name": "R", "project": { "name": "P" }, "remoteUrl": "https://ado.example/C/P/_git/R", "defaultBranch": "refs/heads/main" } ] }"""

            Expect.equal (AzureDevOps.parseRepositories json |> Result.map (List.map (fun r -> r.DefaultBranch))) (Ok [ Some "main" ]) "listed"
        }

        test "the item list gives the solution files, relative and sorted" {
            Expect.equal (AzureDevOps.parseSolutionPaths itemsJson) (Ok [ "Build.slnx"; "src/Orders.sln" ]) "solutions"
        }

        test "a response that is not the expected JSON is an error" {
            Expect.isError (AzureDevOps.parseRepositories "<html>login</html>") "not JSON"
            Expect.isError (AzureDevOps.parseSolutionPaths """{ "nothing": 1 }""") "no value array"
        }

        test "repositories are listed from the given URL with the token" {
            let handler = new Handler(HttpStatusCode.OK, repositoriesJson)
            use client = new HttpClient(handler)

            let result = AzureDevOps.listRepositories client "https://ado.example/DefaultCollection/" (Some "s3cret")

            Expect.equal (result |> Result.map List.length) (Ok 4) "four repositories"

            Expect.equal
                (List.ofSeq handler.Requests)
                [ "https://ado.example/DefaultCollection/_apis/git/repositories?api-version=7.0", Some(Publish.basicAuthorization "s3cret") ]
                "request"
        }

        test "solutions are listed for the repository, on the chosen branch" {
            let handler = new Handler(HttpStatusCode.OK, itemsJson)
            use client = new HttpClient(handler)

            AzureDevOps.listSolutions client "https://ado.example/DefaultCollection" (Some "s3cret") orders (Some "release/1.0")
            |> ignore

            Expect.equal
                (handler.Requests |> Seq.map fst |> List.ofSeq)
                [ "https://ado.example/DefaultCollection/_apis/git/repositories/1111/items?recursionLevel=Full&versionDescriptor.versionType=branch&versionDescriptor.version=release%2F1.0&api-version=7.0" ]
                "request"
        }

        test "a refused token gives a message about the token" {
            let handler = new Handler(HttpStatusCode.Unauthorized, "")
            use client = new HttpClient(handler)

            let error = Expect.wantError (AzureDevOps.listRepositories client "https://ado.example/DefaultCollection" (Some "s3cret")) "refused"
            Expect.stringContains error "Code (Read)" "says what the token needs"
        }

        test "a token is not sent to the API over plain http" {
            let handler = new Handler(HttpStatusCode.OK, repositoriesJson)
            use client = new HttpClient(handler)

            let error = Expect.wantError (AzureDevOps.listRepositories client "http://ado.example/DefaultCollection" (Some "s3cret")) "refused"
            Expect.stringContains error "https" "says why"
            Expect.isEmpty handler.Requests "nothing sent"
        }

        testList "a repository is only cloned from the host of the Azure DevOps URL" [
            test "same host" {
                Expect.equal (AzureDevOps.cloneUrl "https://ado.example/DefaultCollection" orders) (Ok orders.RemoteUrl) "allowed"
            }

            test "another host" {
                let elsewhere = { orders with RemoteUrl = "https://evil.example/x/_git/Orders" }
                let error = Expect.wantError (AzureDevOps.cloneUrl "https://ado.example/DefaultCollection" elsewhere) "refused"
                Expect.stringContains error "evil.example" "names the host"
            }

            test "same host, with a user name in the clone URL, which is dropped" {
                let withUser = { orders with RemoteUrl = "https://org@ado.example/DefaultCollection/Shop/_git/Orders" }
                Expect.equal (AzureDevOps.cloneUrl "https://ado.example/DefaultCollection" withUser) (Ok orders.RemoteUrl) "allowed, without the user"
            }

            test "another port" {
                let elsewhere = { orders with RemoteUrl = "https://ado.example:8443/DefaultCollection/Shop/_git/Orders" }
                Expect.isError (AzureDevOps.cloneUrl "https://ado.example/DefaultCollection" elsewhere) "refused"
            }
        ]
    ]
