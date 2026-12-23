module Ballast.Tests.NamesTests

open Expecto
open Ballast.Cli

[<Tests>]
let tests =
    testList "Names" [
        test "a name is reduced to characters that are safe in a file name" {
            Expect.equal (Names.safe "../we!rd name") ".._we_rd_name" "name"
        }

        testList "names that cannot be a folder or file name" [
            for name in [ ""; "."; ".."; "con"; "NUL.txt"; "com1" ] do
                test $"'{name}'" { Expect.isFalse (Names.usable name) "unusable" }
        ]

        test "ordinary names are usable" {
            Expect.isTrue (Names.usable "Orders") "usable"
            Expect.isTrue (Names.usable "Shop.Web") "usable"
        }

        test "printable text has no line breaks or control characters and cannot start a logging command" {
            Expect.equal (Names.printable "x\n##vso[task.prependpath]/tmp\r\n.sln\u001b[31m") "x?# #vso[task.prependpath]/tmp??.sln?[31m" "printable"
        }

        test "no line of a text can start a command of a build log" {
            Expect.equal
                (Names.printableLines "a\r\n  ::stop-commands::t\n::error::x\n##[group]\nb::c")
                "a\n  : :stop-commands::t\n: :error::x\n# #[group]\nb::c"
                "lines"
        }

        test "Unicode line and paragraph separators count as line breaks" {
            Expect.equal (Names.printable "a\u2028b\u2029c") "a?b?c" "printable"
        }

        test "no run of # survives as ##" {
            for count in 2..9 do
                let text = Names.printable (String.replicate count "#" + "vso[task.complete result=Succeeded]")
                Expect.isFalse (text.Contains "##") $"{count} #: {text}"
        }

        test "trailing dots are dropped from safe names, because Windows drops them from folder names" {
            Expect.equal (Names.safe "a.") "a" "one dot"
            Expect.equal (Names.safe "a...") "a" "several"
        }

        test "a glob that takes too long to match counts as no match" {
            let pattern = String.replicate 40 "*a" + "b"
            Expect.isFalse (Names.globMatches pattern (String.replicate 5000 "a")) "no match, no hang"
            Expect.isTrue (Names.globMatches "shop-*" "Shop-Web") "an ordinary glob matches"
        }
    ]
