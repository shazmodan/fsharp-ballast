/// The file that --facts writes and --compare reads.
module Ballast.Cli.FactsFile

open System
open System.Text.Json
open Ballast.Core

/// The options that decide what the facts are. Facts can only be compared when these are the same.
type Settings =
    { Level: string
      IncludeTests: bool
      Configuration: string option
      Framework: string option }

/// Another number for every change that an older version would read wrongly.
let private version = 1

let private kindName kind =
    match kind with
    | EffectKind.Api _ -> "api"
    | EffectKind.MutableState -> "mutable-state"
    | EffectKind.ReturnsUnit -> "returns-unit"
    | EffectKind.ReturnsAsync -> "returns-async"
    | EffectKind.TakesUnit -> "takes-unit"

let write (settings: Settings) (facts: Facts) : string =
    Reports.writeJson (fun writer ->
        let optional (name: string) (value: string option) =
            match value with
            | Some value -> writer.WriteString(name, value)
            | None -> writer.WriteNull name

        let key (name: string) (key: DeclarationKey) =
            writer.WriteStartObject name
            writer.WriteString("assembly", key.Assembly)
            writer.WriteString("path", key.Path)
            writer.WriteString("name", key.Name)
            writer.WriteEndObject()

        let place (place: Place) =
            writer.WriteString("file", place.File)
            writer.WriteNumber("line", place.Line)

        let list (name: string) (items: 'item list) (writeItem: 'item -> unit) =
            writer.WriteStartArray name

            for item in List.sort items do
                writer.WriteStartObject()
                writeItem item
                writer.WriteEndObject()

            writer.WriteEndArray()

        writer.WriteStartObject()
        writer.WriteNumber("format", version)
        writer.WriteString("level", settings.Level)
        writer.WriteBoolean("includeTests", settings.IncludeTests)
        optional "configuration" settings.Configuration
        optional "framework" settings.Framework

        list "projects" facts.Projects (fun path -> writer.WriteString("path", path))

        list "files" facts.Files (fun path -> writer.WriteString("path", path))

        list "unanalysed" facts.Unanalysed (fun item ->
            let kind, path =
                match item with
                | GeneratedFile path -> "generated-file", path
                | TestProject path -> "test-project", path
                | ReferencedTestProject path -> "referenced-test-project", path

            writer.WriteString("kind", kind)
            writer.WriteString("path", path))

        list "declarations" facts.Declarations (fun d ->
            key "key" d.Key
            writer.WriteString("component", d.Component)
            writer.WriteBoolean("abstract", d.IsAbstract)
            place d.Place)

        list "effects" facts.Effects (fun e ->
            key "owner" e.Owner
            writer.WriteString("member", e.Member)
            writer.WriteString("kind", kindName e.Kind)

            optional
                "api"
                (match e.Kind with
                 | EffectKind.Api name -> Some name
                 | _ -> None)

            place e.Place)

        list "dependencies" facts.Dependencies (fun d ->
            key "source" d.Source
            key "target" d.Target
            place d.Place)

        writer.WriteEndObject())

exception private Invalid of string

/// The values of an object that has exactly these properties.
let private propertiesOf where (names: string list) (element: JsonElement) : string -> JsonElement =
    if element.ValueKind <> JsonValueKind.Object then
        raise (Invalid $"{where} is not an object")

    let found = [ for property in element.EnumerateObject() -> property.Name, property.Value ]

    match found |> List.countBy fst |> List.tryFind (fun (name, count) -> count > 1 || not (List.contains name names)) with
    | Some(name, _) -> raise (Invalid $"{where} has '{name}', which is unknown or there twice")
    | None -> ()

    let found = Map.ofList found

    fun name ->
        match found.TryFind name with
        | Some value -> value
        | None -> raise (Invalid $"{where} has no '{name}'")

let private textOf where (element: JsonElement) =
    if element.ValueKind = JsonValueKind.String then
        element.GetString()
    else
        raise (Invalid $"a text of {where} is not a string")

let private optionalTextOf where (element: JsonElement) =
    if element.ValueKind = JsonValueKind.Null then None else Some(textOf where element)

let private boolOf where (element: JsonElement) =
    match element.ValueKind with
    | JsonValueKind.True -> true
    | JsonValueKind.False -> false
    | _ -> raise (Invalid $"a value of {where} is not true or false")

let private listOf where (element: JsonElement) (read: JsonElement -> 'item) =
    if element.ValueKind = JsonValueKind.Array then
        [ for item in element.EnumerateArray() -> read item ]
    else
        raise (Invalid $"{where} is not a list")

let private keyOf where (element: JsonElement) : DeclarationKey =
    let get = propertiesOf where [ "assembly"; "path"; "name" ] element

    { Assembly = textOf where (get "assembly")
      Path = textOf where (get "path")
      Name = textOf where (get "name") }

let private placeOf where (get: string -> JsonElement) : Place =
    let line = get "line"

    let number =
        if line.ValueKind = JsonValueKind.Number then
            match line.TryGetInt32() with
            | true, number when number >= 1 -> Some number
            | _ -> None
        else
            None

    match number with
    | Some number ->
        { File = textOf where (get "file")
          Line = number }
    | None -> raise (Invalid $"a line of {where} is not a line number")

let private kindOf (kind: string) (api: string option) =
    match kind, api with
    | "api", Some name -> EffectKind.Api name
    | "mutable-state", None -> EffectKind.MutableState
    | "returns-unit", None -> EffectKind.ReturnsUnit
    | "returns-async", None -> EffectKind.ReturnsAsync
    | "takes-unit", None -> EffectKind.TakesUnit
    | _ -> raise (Invalid $"an effect has the kind '{kind}', which is unknown or does not fit its API")

let private readDocument (root: JsonElement) : Settings * Facts =
    // The version comes first, so that a file of another version is not called damaged.
    match root.ValueKind with
    | JsonValueKind.Object ->
        match root.TryGetProperty "format" with
        | true, format when format.ValueKind = JsonValueKind.Number && format.GetRawText() = string version -> ()
        | true, _ -> raise (Invalid "it was written by another version of the tool; make it again with this one")
        | false, _ -> raise (Invalid "it is not a file that --facts wrote")
    | _ -> raise (Invalid "it is not a file that --facts wrote")

    let get =
        propertiesOf
            "the file"
            [ "format"; "level"; "includeTests"; "configuration"; "framework"; "projects"; "files"; "unanalysed"; "declarations"; "effects"; "dependencies" ]
            root

    { Level = textOf "the file" (get "level")
      IncludeTests = boolOf "the file" (get "includeTests")
      Configuration = optionalTextOf "the file" (get "configuration")
      Framework = optionalTextOf "the file" (get "framework") },
    { Projects =
        listOf "projects" (get "projects") (fun element ->
            let where = "a project"
            textOf where (propertiesOf where [ "path" ] element "path"))
      Files =
        listOf "files" (get "files") (fun element ->
            let where = "a file"
            textOf where (propertiesOf where [ "path" ] element "path"))
      Unanalysed =
        listOf "unanalysed" (get "unanalysed") (fun element ->
            let where = "an item of unanalysed"
            let get = propertiesOf where [ "kind"; "path" ] element
            let path = textOf where (get "path")

            match textOf where (get "kind") with
            | "generated-file" -> GeneratedFile path
            | "test-project" -> TestProject path
            | "referenced-test-project" -> ReferencedTestProject path
            | kind -> raise (Invalid $"{where} has the kind '{kind}', which is unknown"))
      Declarations =
        listOf "declarations" (get "declarations") (fun element ->
            let where = "a declaration"
            let get = propertiesOf where [ "key"; "component"; "abstract"; "file"; "line" ] element

            { Key = keyOf where (get "key")
              Component = textOf where (get "component")
              IsAbstract = boolOf where (get "abstract")
              Place = placeOf where get })
      Effects =
        listOf "effects" (get "effects") (fun element ->
            let where = "an effect"
            let get = propertiesOf where [ "owner"; "member"; "kind"; "api"; "file"; "line" ] element

            { Owner = keyOf where (get "owner")
              Member = textOf where (get "member")
              Kind = kindOf (textOf where (get "kind")) (optionalTextOf where (get "api"))
              Place = placeOf where get })
      Dependencies =
        listOf "dependencies" (get "dependencies") (fun element ->
            let where = "a dependency"
            let get = propertiesOf where [ "source"; "target"; "file"; "line" ] element

            { Source = keyOf where (get "source")
              Target = keyOf where (get "target")
              Place = placeOf where get }) }

/// Reads what write wrote. Anything else is an error, because missing facts would look like new code.
let read (text: string) : Result<Settings * Facts, string> =
    try
        use document = JsonDocument.Parse text
        Ok(readDocument document.RootElement)
    with
    | Invalid message -> Error message
    | :? JsonException as problem -> Error $"it is not valid JSON: {problem.Message}"
    // A text with half of a surrogate pair.
    | :? InvalidOperationException as problem -> Error problem.Message
