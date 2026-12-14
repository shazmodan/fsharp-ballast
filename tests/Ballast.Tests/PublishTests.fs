module Ballast.Tests.PublishTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text
open Expecto
open Ballast.Cli

type private Recorded =
    { Method: string
      Url: string
      Authorization: string option
      ContentType: string
      Body: string }

/// Answers every request with the given status and remembers what it was sent.
type private RecordingHandler(status: HttpStatusCode, responseBody: string) =
    inherit HttpMessageHandler()
    member val Requests = ResizeArray<Recorded>()

    override this.SendAsync(request, _) =
        task {
            let! body = request.Content.ReadAsStringAsync()

            this.Requests.Add
                { Method = request.Method.Method
                  Url = string request.RequestUri
                  Authorization = request.Headers.Authorization |> Option.ofObj |> Option.map string
                  ContentType = string request.Content.Headers.ContentType.MediaType
                  Body = body }

            return new HttpResponseMessage(status, Content = new StringContent(responseBody))
        }

/// An HTTP server on loopback that answers successive requests with the given raw responses (each closing
/// the connection), and hands back each request it received: the head, a blank line, then the body.
let stubServerSequence (responses: string list) =
    let listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> IPEndPoint).Port

    let requests =
        task {
            let heads = ResizeArray<string>()

            for response in responses do
                use! client = listener.AcceptTcpClientAsync()
                use stream = client.GetStream()
                let buffer = Array.zeroCreate<byte> 65536
                let received = StringBuilder()

                while not (received.ToString().Contains "\r\n\r\n") do
                    let! count = stream.ReadAsync(buffer, 0, buffer.Length)
                    received.Append(Encoding.ASCII.GetString(buffer, 0, count)) |> ignore

                // Read the rest of the body, as long as Content-Length says.
                let text = received.ToString()
                let headEnd = text.IndexOf "\r\n\r\n"
                let head = text.Substring(0, headEnd)

                let length =
                    head.Split("\r\n")
                    |> Array.tryPick (fun line ->
                        if line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) then
                            Some(int (line.Substring("Content-Length:".Length).Trim()))
                        else
                            None)
                    |> Option.defaultValue 0

                let body = Collections.Generic.List<byte>(Encoding.ASCII.GetBytes(text.Substring(headEnd + 4)))

                while body.Count < length do
                    let! count = stream.ReadAsync(buffer, 0, buffer.Length)
                    body.AddRange(buffer[.. count - 1])

                let bytes = Encoding.UTF8.GetBytes response
                do! stream.WriteAsync(bytes, 0, bytes.Length)
                heads.Add(head + "\r\n\r\n" + Encoding.UTF8.GetString(body.ToArray()))

            listener.Stop()
            return List.ofSeq heads
        }

    port, requests

/// A raw HTTP response with the given status line and body.
let httpResponse (status: string) (body: string) =
    $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount body}\r\nConnection: close\r\n\r\n{body}"

/// A one-request server; see stubServerSequence.
let stubServer (response: string) =
    let port, requests = stubServerSequence [ response ]
    port, task { let! heads = requests in return List.head heads }

[<Tests>]
let tests =
    testList "Publish" [
        test "a report is sent with the chosen method, as JSON, with the token as Basic authentication" {
            let handler = new RecordingHandler(HttpStatusCode.Created, "")
            use client = new HttpClient(handler)

            let result = Publish.toUrl client HttpMethod.Post (Some "s3cret") "https://reports.example/Repo.json" """{"level":"namespace"}"""

            Expect.isOk result "published"
            let basic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes ":s3cret")

            Expect.equal
                (List.ofSeq handler.Requests)
                [ { Method = "POST"
                    Url = "https://reports.example/Repo.json"
                    Authorization = Some basic
                    ContentType = "application/json"
                    Body = """{"level":"namespace"}""" } ]
                "request"
        }

        test "without a token no Authorization header is sent" {
            let handler = new RecordingHandler(HttpStatusCode.OK, "")
            use client = new HttpClient(handler)

            Publish.toUrl client HttpMethod.Put None "https://reports.example/Repo.json" "{}" |> ignore

            Expect.equal (handler.Requests |> Seq.map (fun r -> r.Method, r.Authorization) |> List.ofSeq) [ "PUT", None ] "request"
        }

        test "a response that is not 2xx is a failure naming the status and the body" {
            let handler = new RecordingHandler(HttpStatusCode.InternalServerError, "server says no")
            use client = new HttpClient(handler)

            let error =
                Expect.wantError (Publish.toUrl client HttpMethod.Put (Some "s3cret") "https://reports.example/Repo.json" "{}") "failed"

            Expect.stringContains error "500" "status"
            Expect.stringContains error "server says no" "body"
            Expect.isFalse (error.Contains "s3cret") "no token in the message"
        }

        test "a failure message shows neither the token, even when the server echoes it, nor the URL's query" {
            let handler =
                new RecordingHandler(HttpStatusCode.Unauthorized, "bad header: " + Publish.basicAuthorization "s3cret" + " token s3cret")

            use client = new HttpClient(handler)

            let error =
                Expect.wantError (Publish.toUrl client HttpMethod.Put (Some "s3cret") "https://reports.example/Repo.json?sig=abc123" "{}") "failed"

            Expect.isFalse (error.Contains "s3cret") "no token"
            Expect.isFalse (error.Contains(Publish.basicAuthorization "s3cret")) "no header"
            Expect.isFalse (error.Contains "abc123") "no query"
            Expect.stringContains error "https://reports.example/Repo.json" "names the endpoint"
        }

        test "a token at the edge of the shortened body is still removed" {
            let handler = new RecordingHandler(HttpStatusCode.BadRequest, String.replicate 196 "x" + "s3cret")
            use client = new HttpClient(handler)

            let error = Expect.wantError (Publish.toUrl client HttpMethod.Put (Some "s3cret") "https://reports.example/r.json" "{}") "failed"
            Expect.isFalse (error.Contains "s3c") "no part of the token"
        }

        test "a redirect is not followed and counts as a failure" {
            let port, _ =
                stubServer "HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:9/elsewhere\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"

            use client = Publish.createClient ()
            let error = Expect.wantError (Publish.toUrl client HttpMethod.Put None $"http://127.0.0.1:{port}/Repo.json" "{}") "failed"
            Expect.stringContains error "302" "status"
        }

    ]
