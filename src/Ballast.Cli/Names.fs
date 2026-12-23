/// Rules for names and paths that come from outside: repository names, project names and paths in a filter.
module Ballast.Cli.Names

open System
open System.IO
open System.Text.RegularExpressions

/// Keeps the characters that are safe in a file name and replaces the rest with '_'. Trailing dots are
/// dropped, as Windows drops them from folder and file names.
let safe (name: string) =
    (name |> String.map (fun c -> if Char.IsAsciiLetterOrDigit c || c = '.' || c = '_' || c = '-' then c else '_')).TrimEnd '.'


let private reservedNames =
    set [ "CON"; "PRN"; "AUX"; "NUL"; for i in 1..9 do $"COM{i}"; $"LPT{i}" ]

/// Whether a name can be a folder or file name: not empty, not only dots, and not a Windows device name.
let usable (name: string) =
    let stem = name.Split('.').[0].ToUpperInvariant()
    name <> "" && name.Trim('.') <> "" && not (reservedNames.Contains stem)

/// Whether a path is relative and has no .. segment, so it stays inside the folder it is relative to.
let staysInside (path: string) =
    not (Path.IsPathRooted path)
    && not (path.StartsWith "/" || path.StartsWith "\\")
    && not (path.Contains ':')
    && not (path.Split([| '/'; '\\' |]) |> Array.contains "..")

/// Whether text matches a case-insensitive glob, where * matches any run of characters and ? any single one.
/// A pattern that takes too long to match counts as no match.
let globMatches (pattern: string) (text: string) =
    let regex =
        Regex(
            "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
            RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds 200.0
        )

    try
        regex.IsMatch text
    with :? RegexMatchTimeoutException ->
        false

/// Text from outside made safe to print on one log line: control characters, line breaks included, become
/// '?', and "##" is broken up, because Azure Pipelines reads "##vso[" and "##[" in the log as commands.
let printable (text: string) =
    let breaksLine (c: char) = Char.IsControl c || c = '\u2028' || c = '\u2029'
    let mutable text = text |> String.map (fun c -> if breaksLine c then '?' else c)

    // One pass leaves "##" behind in runs of three or more, so repeat until none is left.
    while text.Contains "##" do
        text <- text.Replace("##", "# #")

    text

/// Text of one or more lines made safe for a build log. As printable, and no line starts with "::", which GitHub
/// Actions reads as a command.
let printableLines (text: string) =
    text.ReplaceLineEndings("\n").Split '\n'
    |> Array.map (fun line ->
        let line = printable line
        let start = line.TrimStart()

        if start.StartsWith "::" then
            line.Substring(0, line.Length - start.Length) + ": :" + start.Substring 2
        else
            line)
    |> String.concat "\n"

let hasWildcards (pattern: string) = pattern.Contains '*' || pattern.Contains '?'

/// Text with every unpaired surrogate replaced by U+FFFD, so that it can be written as UTF-8 and JSON.
let wellFormed (text: string) =
    let builder = Text.StringBuilder(text.Length)
    let mutable i = 0

    while i < text.Length do
        let c = text[i]

        if Char.IsHighSurrogate c && i + 1 < text.Length && Char.IsLowSurrogate text[i + 1] then
            builder.Append(c).Append(text[i + 1]) |> ignore
            i <- i + 2
        else
            builder.Append(if Char.IsSurrogate c then '\uFFFD' else c) |> ignore
            i <- i + 1

    builder.ToString()
