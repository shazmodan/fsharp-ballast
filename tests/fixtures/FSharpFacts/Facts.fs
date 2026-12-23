namespace Fixture.Store

open System.IO

module Files =
    let load (path: string) =
        let read () = File.ReadAllText path
        read ()

    let count (path: string) =
        (File.ReadAllLines path).Length

    let mutable cache = ""

type Reader(path: string) =
    let text = File.ReadAllText path

    member _.Text = text
    member _.Again(suffix: string) = File.ReadAllText(path + suffix)

    interface System.IDisposable with
        member _.Dispose() = File.Delete path

type IUnused =
    abstract Read: string -> string

type Port = { Read: string -> string }

namespace Fixture.App

module Main =
    let title = "facts"

    let run (path: string) =
        Fixture.Store.Files.load path
        + string (Fixture.Store.Files.count path)

namespace Fixture.Abstract

open System.IO

[<AbstractClass>]
type Base() =
    static member Wipe(path: string) = File.Delete path
    static member Create(path: string) = (new StreamWriter(path)).AutoFlush
    abstract Open: string -> Stream
    abstract Value: int with get, set

type Commands =
    { Run: string -> Stream }

    static member Wipe(path: string) = File.Delete path

module Startup =
    do File.Delete "startup"

type Problem = string * string list

type Table = System.Collections.Generic.Dictionary<string, int>

module Memory =
    let text (lines: string list) =
        use writer = new StringWriter()

        for line in lines do
            writer.WriteLine line

        use stream = new MemoryStream()
        stream.WriteByte 1uy
        writer.ToString()

    let isMissing (error: exn) = error :? FileNotFoundException
