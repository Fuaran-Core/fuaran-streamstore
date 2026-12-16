// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The file's form: the committed fixtures read as they say, a journal's own file reads as a stream and is written
/// byte for byte, a batch cut at every byte reads as before it or whole, and every damaged line is an error naming the
/// file and the line, on read and on append, and is never repaired.
module Fuaran.StreamStore.Files.Tests.FormTests

open System
open System.IO
open System.Text.Json
open Fuaran.Core
open Fuaran.StreamStore
open Fuaran.StreamStore.Tests.Check
open Fuaran.StreamStore.Files.Tests.Dirs

/// A fixture's expected reading.
type private Expected = {
    Name: string
    Settings: FileSettings
    Rows: Row list
}

let private expectedOf (fixture: string) : Expected =
    use doc =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtures (), fixture + ".expected.json")))

    let root = doc.RootElement

    {
        Name = root.GetProperty("name").GetString()
        Settings =
            match root.GetProperty("settings").GetString() with
            | "journal" -> journalSettings
            | _ -> FileSettings.standard
        Rows = [
            for r in root.GetProperty("rows").EnumerateArray() ->
                {
                    Seq = r.GetProperty("seq").GetInt32()
                    Prev = r.GetProperty("prev").GetString()
                    Hash = r.GetProperty("hash").GetString()
                    Body = r.GetProperty("body").GetString()
                }
        ]
    }

/// A copy of a fixture's directory, so nothing a case does touches the committed bytes.
let private copyOf (fixture: string) : string =
    let dir = fresh ()
    Directory.CreateDirectory dir |> ignore

    for file in Directory.GetFiles(Path.Combine(fixtures (), fixture)) do
        File.Copy(file, Path.Combine(dir, Path.GetFileName file))

    dir

/// A journal's line, as a binding sees it: its place, its links and its body.
type private Line = {
    Place: int
    Prev: string
    Digest: string
    Payload: string
}

/// The binding of a journal chained from its run: the binding finds what the store does not look for.
let private journal: Binding<Line> = {
    Shape = {
        SeqOf = _.Place
        PrevOf = _.Prev
        HashOf = _.Digest
        PayloadOf = _.Payload
        Link =
            fun line prev digest -> {
                line with
                    Prev = prev
                    Digest = digest
            }
    }
    Hash = fun prev payload -> journalDigest prev payload
    Anchor =
        fun run -> {
            Seq = 0
            PrevHash = journalGenesis run
        }
    Encode = fun line -> Ok line.Payload
    Decode =
        fun row ->
            Ok {
                Place = row.Seq - 1
                Prev = row.Prev
                Digest = row.Hash
                Payload = row.Body
            }
    Admission = Admission.Full
    Load = LoadVerification.Full
}

/// A store over `dir` in a hold table of its own, with `settings`.
let private storeAt (settings: FileSettings) (dir: string) : StreamStore =
    FileStore.openWith (table ()) FileFaults.none true settings dir

let private readAll (store: StreamStore) (name: string) =
    now ((StreamStore.streams store).Read name 1 Int32.MaxValue)

let private release (store: StreamStore) (name: string) =
    now ((StreamStore.hold store).Value.Release name) |> ignore

/// Write `bytes` as the stream `name`'s file in a new directory, with its name file.
let private written (name: string) (bytes: byte[]) : string =
    let dir = fresh ()
    Directory.CreateDirectory dir |> ignore
    File.WriteAllBytes(fileOf dir FileStore.DataExtension name, bytes)
    File.WriteAllBytes(fileOf dir FileStore.NameExtension name, utf8 name)
    dir

/// Each damaged file, as `(what, the file's text, the line the error names)`. Every one follows two whole rows.
let private damaged: (string * byte[] * int) list =
    let a, b = String.replicate 64 "a", String.replicate 64 "b"
    let whole = sprintf "+\t%s\tone\n%s\ttwo\n" a b
    let text (t: string) = utf8 (whole + t)

    [
        "a line of NUL bytes", Array.append (utf8 whole) (Array.append (Array.zeroCreate 12) [| 10uy |]), 3
        "a short final line that ends in a line feed", text "abc\n", 3
        "an empty line", text "\n", 3
        "a frame whose count runs past its end, followed by more lines",
        text (sprintf "#5\n%s\tthree\n%s\tfour\n#\n%s\tfive\n" a b a),
        6
        "a frame whose count runs past the end of the file, followed by a single row",
        text (sprintf "#3\n%s\tthree\n%s\tfour\n%s\tfive\n%s\tsix\n" a b a b),
        7
        "a frame opened inside a frame", text (sprintf "#2\n%s\tthree\n#2\n" a), 5
        "a frame closed where none is open", text "#\n", 3
        "a frame of one row", text (sprintf "#1\n%s\tthree\n#\n" a), 3
        "a frame count with a leading zero", text (sprintf "#02\n%s\tthree\n%s\tfour\n#\n" a b), 3
        "a full line of two fields", text "+a\tb\n", 3
        "a full line with an escape the form does not define", text "+a\tb\tc\\x\n", 3
        "a plain line with uppercase digits", text (sprintf "%s\tthree\n" (String.replicate 64 "A")), 3
        "a line that begins with a byte no line begins with", text "*three\n", 3
        "bytes that are not UTF-8", Array.append (utf8 whole) [| 0xC3uy; 0x28uy; 10uy |], 3
    ]

let cases: Case list = [
    for fixture in [ "whole"; "framed"; "full"; "torn"; "tampered"; "program" ] do
        case (
            sprintf
                "the committed fixture '%s' reads as its expected rows, names its stream and leaves its bytes"
                fixture
        )
        <| fun expect ->
            let e = expectedOf fixture
            let dir = copyOf fixture
            let before = bytesOf dir e.Name
            let store = storeAt e.Settings dir
            equal expect "its rows" (Ok e.Rows) (readAll store e.Name)

            equal expect "its head" (Ok(headAfter Head.empty e.Rows)) (now ((StreamStore.streams store).Head e.Name))

            equal expect "its names" (Ok [ e.Name ]) (now ((StreamStore.streams store).Names()))
            release store e.Name
            expect "its bytes are as they were" (bytesOf dir e.Name = before)

    case "the journal file the released package wrote reads through a binding that walks its chain, and verifies"
    <| fun expect ->
        let e = expectedOf "program"
        let store = storeAt journalSettings (copyOf "program")

        match now (Bound.read journal store e.Name 1 Int32.MaxValue) with
        | Ok lines -> equal expect "its bodies" (e.Rows |> List.map _.Body) (lines |> List.map _.Payload)
        | Error fault -> expect (sprintf "it was refused: %A" fault) false

    case "a tampered journal reads from the store as it is, and the binding refuses it at the changed row"
    <| fun expect ->
        let e = expectedOf "tampered"
        let store = storeAt journalSettings (copyOf "tampered")
        equal expect "the store's rows" (Ok e.Rows) (readAll store e.Name)

        match now (Bound.read journal store e.Name 1 Int32.MaxValue) with
        | Error(BoundFault.Broken b) -> equal expect "the place of the break (row 2)" 1 b.Index
        | other -> expect (sprintf "the binding answered %A, not a break" other) false

    case "the store, given a journal's rows one at a time, writes the released package's file byte for byte"
    <| fun expect ->
        let e = expectedOf "program"
        let dir = fresh ()
        let s = StreamStore.streams (storeAt journalSettings dir)

        e.Rows
        |> List.fold (fun head row -> ok "an append" (now (s.Append e.Name head [ row ]))) Head.empty
        |> ignore

        let theirs =
            File.ReadAllBytes(Path.Combine(fixtures (), "program", FileStore.stemOf e.Name + FileStore.DataExtension))

        expect "the bytes are the package's" (bytesOf dir e.Name = theirs)

    case "the journal file with no name file is named from its first row; with no way to name it, Names is an error"
    <| fun expect ->
        let dir = copyOf "program"
        let e = expectedOf "program"

        equal
            expect
            "named from its first row"
            (Ok [ e.Name ])
            (now ((StreamStore.streams (storeAt journalSettings dir)).Names()))

        match now ((StreamStore.streams (storeAt FileSettings.standard dir)).Names()) with
        | Error why ->
            expect
                (sprintf "the error names the file: %s" why)
                (why.Contains(FileStore.stemOf e.Name + FileStore.DataExtension))
        | Ok names -> expect (sprintf "Names answered %A, leaving the stream out or guessing" names) false

        let unnamed = {
            journalSettings with
                NameOf = Some(fun _ -> None)
        }

        expect
            "an answer of nothing is an error too"
            (Result.isError (now ((StreamStore.streams (storeAt unnamed dir)).Names())))

    case "a plain first line, with no genesis given, is damage: the error names the file and the line"
    <| fun expect ->
        let dir = copyOf "program"
        let name = (expectedOf "program").Name

        match readAll (storeAt FileSettings.standard dir) name with
        | Error why -> expect (sprintf "the error names line 1: %s" why) (why.Contains "line 1")
        | Ok rows -> expect (sprintf "it read %d rows" rows.Length) false

    case "rows a plain line carries exactly are plain lines; every other row is a full line, and all read back exactly"
    <| fun expect ->
        let dir = fresh ()
        let store = storeAt journalSettings dir
        let s = StreamStore.streams store
        let run = "plain-or-full"
        let plain = journalRows run Head.empty [ "a"; "b\twith a tab"; "c\rwith a return" ]
        let h1 = ok "the plain rows" (now (s.Append run Head.empty plain))
        let feed = journalRows run h1 [ "d\nwith a line feed" ]
        let h2 = ok "a row with a line feed" (now (s.Append run h1 feed))

        let odd = [
            {
                Seq = h2.Seq + 1
                Prev = "not the head"
                Hash = String.replicate 64 "c"
                Body = "a broken link"
            }
            {
                Seq = h2.Seq + 2
                Prev = String.replicate 64 "c"
                Hash = "NOT HEX"
                Body = "\\"
            }
        ]

        ok "rows with odd links" (now (s.Append run h2 odd)) |> ignore
        let lines = (Text.Encoding.UTF8.GetString(bytesOf dir run)).Split '\n'
        let kinds = lines |> Array.filter (fun l -> l <> "") |> Array.map (fun l -> l[0])

        equal
            expect
            "the lines' first characters"
            [|
                '#'
                plain[0].Hash[0]
                plain[1].Hash[0]
                plain[2].Hash[0]
                '#'
                '+'
                '#'
                '+'
                '+'
                '#'
            |]
            kinds

        equal expect "the rows read back" (Ok(plain @ feed @ odd)) (readAll store run)

    for (last, rowsOfLast) in
        [
            "a framed batch of three", 3
            "a single plain row", 1
            "a single full row", -1
        ] do
        case (
            sprintf "a file cut at every byte of its last append (%s) reads as before it or whole, and appends on" last
        )
        <| fun expect ->
            let name = "cut"
            let dir = fresh ()
            let s = StreamStore.streams (storeAt journalSettings dir)
            let first = journalRows name Head.empty [ "one"; "two" ]
            let h = ok "the first append" (now (s.Append name Head.empty first))

            let lastRows =
                if rowsOfLast > 0 then
                    journalRows name h (List.init rowsOfLast (sprintf "last %d"))
                else
                    [
                        {
                            Seq = h.Seq + 1
                            Prev = h.Hash
                            Hash = "x"
                            Body = "a full\nline"
                        }
                    ]

            let before = bytesOf dir name
            ok "the last append" (now (s.Append name h lastRows)) |> ignore
            let after = bytesOf dir name
            let mutable cuts = 0

            for length in before.Length .. after.Length do
                let at = written name after[.. length - 1]
                let t = storeAt journalSettings at
                let read = readAll t name

                if read <> Ok first && read <> Ok(first @ lastRows) then
                    expect (sprintf "cut at byte %d of %d: %A" length after.Length read) false

                if length = after.Length then
                    equal expect "the whole file" (Ok(first @ lastRows)) read

                if length < after.Length then
                    equal expect (sprintf "cut at byte %d" length) (Ok first) read

                    // The next append trims the torn tail and lands after the whole rows.
                    let more = journalRows name h [ "after the cut" ]
                    let appended = now ((StreamStore.streams t).Append name h more)
                    equal expect (sprintf "the append after the cut at %d" length) (Ok(headAfter h more)) appended
                    equal expect (sprintf "the rows after the cut at %d" length) (Ok(first @ more)) (readAll t name)

                release t name
                cuts <- cuts + 1

            equal expect "every byte was cut at" (after.Length - before.Length + 1) cuts

    for (what, bytes, line) in damaged do
        case (
            sprintf "%s is damage: read and append name the file and line %d, and the file is left as it was" what line
        )
        <| fun expect ->
            let name = "damaged"
            let dir = written name bytes
            let path = fileOf dir FileStore.DataExtension name
            let store = storeAt FileSettings.standard dir
            let s = StreamStore.streams store

            let names (why: string) =
                why.Contains path && why.Contains(sprintf "line %d" line)

            match readAll store name with
            | Error why -> expect (sprintf "the read's error names the file and line %d: %s" line why) (names why)
            | Ok rows -> expect (sprintf "the read answered %d rows" rows.Length) false

            match now (s.Head name) with
            | Error why -> expect (sprintf "the head's error names the file and line: %s" why) (names why)
            | Ok head -> expect (sprintf "the head answered %A" head) false

            match
                now (
                    s.Append
                        name
                        {
                            Seq = 2
                            Hash = String.replicate 64 "b"
                        }
                        (rows { Seq = 2; Hash = "" } "x" 1)
                )
            with
            | Error(AppendRefusal.Unavailable why) ->
                expect (sprintf "the append's refusal names the file and line: %s" why) (names why)
            | other -> expect (sprintf "the append answered %A" other) false

            release store name
            expect "the file is as it was" (File.ReadAllBytes path = bytes)

    case "two names whose only difference is an unpaired surrogate are refused, and leave no file"
    <| fun expect ->
        let dir = fresh ()
        let s = StreamStore.streams (storeAt FileSettings.standard dir)

        for name in [ String [| 'a'; char 0xD800 |]; String [| 'a'; char 0xDBFF |] ] do
            match now (s.Append name Head.empty (rows Head.empty "u" 1)) with
            | Error(AppendRefusal.Unkeepable _) -> ()
            | other -> expect (sprintf "the append answered %A" other) false

            equal expect "a read of the name" (Ok []) (now (s.Read name 1 10))

        expect "no file was made" (not (Directory.Exists dir) || Directory.GetFiles(dir).Length = 0)
]
