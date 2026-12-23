/// The findings of --compare as text, JSON and SARIF.
module Ballast.Cli.Findings

open System
open System.Security.Cryptography
open System.Text
open System.Text.Json
open Ballast.Core
open Ballast.Core.Compare

let private severityName severity =
    match severity with
    | Warning -> "warning"
    | Note -> "note"

let private count severity (findings: Finding list) =
    findings |> List.filter (fun f -> f.Severity = severity) |> List.length

let warnings findings = count Warning findings

let private counted (number: int) (noun: string) =
    if number = 1 then $"1 {noun}" else $"{number} {noun}s"

/// One line for each finding, in the form that editors and build logs link to.
let text (findings: Finding list) : string =
    [ for f in findings do
          // One line, whatever is in the names.
          $"{f.Place.File}({f.Place.Line}): {severityName f.Severity} {ruleId f.Rule}: {f.Message}"
          |> Names.printable
          |> Names.printableLines

      if not findings.IsEmpty then
          ""

      $"""{counted (count Warning findings) "warning"}, {counted (count Note findings) "note"}""" ]
    |> String.concat "\n"
    |> fun lines -> lines + "\n"

/// JSON without "##", which Azure Pipelines reads as a command wherever it is in a line. "#" is only in texts, where the
/// escape means the same.
let private withoutCommands (json: string) = json.Replace("##", "\\u0023\\u0023")

let json (findings: Finding list) : string =
    Reports.writeJson (fun writer ->
        writer.WriteStartObject()
        writer.WriteStartArray "findings"

        for f in findings do
            writer.WriteStartObject()
            writer.WriteString("rule", ruleId f.Rule)
            writer.WriteString("severity", severityName f.Severity)
            writer.WriteString("component", Names.wellFormed f.Component)
            writer.WriteString("file", Names.wellFormed f.Place.File)
            writer.WriteNumber("line", f.Place.Line)
            writer.WriteString("message", Names.wellFormed f.Message)
            writer.WriteEndObject()

        writer.WriteEndArray()
        writer.WriteStartObject "summary"
        writer.WriteNumber("warnings", count Warning findings)
        writer.WriteNumber("notes", count Note findings)
        writer.WriteEndObject()
        writer.WriteEndObject())
    |> withoutCommands

let private rules =
    [ Rule.NewEffect, "NewEffect", "A new side effect in a component that others depend on."
      Rule.NewEffectfulDependency, "NewEffectfulDependency",
      "A new dependency on code with side effects, from a component that others depend on."
      Rule.UnusedAbstraction, "UnusedAbstraction", "A new abstraction that nothing uses."
      Rule.CodeLeftOut, "CodeLeftOut", "Code that is not analysed, and was or is new." ]

let private uriOf (path: string) =
    path.Split '/' |> Array.map (Names.wellFormed >> Uri.EscapeDataString) |> String.concat "/"

/// The same for a finding that only moved to another line.
let private fingerprint (f: Finding) =
    $"{ruleId f.Rule}\n{f.Identity}" |> Encoding.UTF8.GetBytes |> SHA256.HashData |> Convert.ToHexStringLower

/// SARIF 2.1.0. The files are relative to the folder of the analysed solution or project.
let sarif (findings: Finding list) : string =
    Reports.writeJson (fun writer ->
        let message (name: string) (text: string) =
            writer.WriteStartObject name
            writer.WriteString("text", Names.wellFormed text)
            writer.WriteEndObject()

        writer.WriteStartObject()
        writer.WriteString("$schema", "https://json.schemastore.org/sarif-2.1.0.json")
        writer.WriteString("version", "2.1.0")
        writer.WriteStartArray "runs"
        writer.WriteStartObject()
        writer.WriteStartObject "tool"
        writer.WriteStartObject "driver"
        writer.WriteString("name", "fsharp-ballast")
        writer.WriteString("informationUri", "https://github.com/shazmodan/fsharp-ballast")
        writer.WriteStartArray "rules"

        for rule, name, description in rules do
            writer.WriteStartObject()
            writer.WriteString("id", ruleId rule)
            writer.WriteString("name", name)
            message "shortDescription" description
            writer.WriteEndObject()

        writer.WriteEndArray()
        writer.WriteEndObject()
        writer.WriteEndObject()
        writer.WriteStartArray "invocations"
        writer.WriteStartObject()
        writer.WriteBoolean("executionSuccessful", true)
        writer.WriteEndObject()
        writer.WriteEndArray()
        writer.WriteStartArray "results"

        for f in findings do
            writer.WriteStartObject()
            writer.WriteString("ruleId", ruleId f.Rule)
            writer.WriteString("level", severityName f.Severity)
            message "message" f.Message
            writer.WriteStartArray "locations"
            writer.WriteStartObject()
            writer.WriteStartObject "physicalLocation"
            writer.WriteStartObject "artifactLocation"
            writer.WriteString("uri", uriOf f.Place.File)
            writer.WriteEndObject()
            writer.WriteStartObject "region"
            writer.WriteNumber("startLine", f.Place.Line)
            writer.WriteEndObject()
            writer.WriteEndObject()
            writer.WriteEndObject()
            writer.WriteEndArray()
            writer.WriteStartObject "partialFingerprints"
            writer.WriteString("ballast/v1", fingerprint f)
            writer.WriteEndObject()
            writer.WriteEndObject()

        writer.WriteEndArray()
        writer.WriteEndObject()
        writer.WriteEndArray()
        writer.WriteEndObject())
    |> withoutCommands
