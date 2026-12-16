// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The opaque store and its capabilities, and the memory store's own promises beyond the law kit.
module Fuaran.StreamStore.Tests.StoreTests

open Fuaran.StreamStore
open Fuaran.StreamStore.Tests.Check

/// Base acts that answer at once and hold nothing.
let private bare: Streams = {
    Append = fun _ expected _ -> Reply.now (Ok expected)
    Read = fun _ _ _ -> Reply.now (Ok [])
    Head = fun _ -> Reply.now (Ok Head.empty)
    Names = fun () -> Reply.now (Ok [])
    Durability = Durability.Volatile
}

// One capability of each kind, each answering its own marker, so a case can tell which one it was handed.
let private keyedMarked (marker: string) : Keyed = {
    Append = fun _ _ _ _ -> Reply.now (Error(AppendRefusal.Unavailable marker))
}

let private checkpointsMarked (marker: string) : Checkpoints = {
    Save = fun _ _ -> Reply.now (Error marker)
    Latest = fun _ _ -> Reply.now (Error marker)
    List = fun _ -> Reply.now (Error marker)
    Compact = fun _ _ -> Reply.now (Error marker)
}

let private feedMarked (marker: string) : Feed = {
    Read = fun _ _ -> Reply.now (Error marker)
}

let private holdMarked (marker: string) : Hold = {
    Release = fun _ -> Reply.now (Error marker)
}

let private retireMarked (marker: string) : Retire = {
    Retire = fun _ -> Reply.now (Error marker)
}

/// The marker each capability of `store` answers, `None` where it claims none.
let private markers (store: StreamStore) : string option list = [
    StreamStore.keyed store
    |> Option.map (fun k ->
        match now (k.Append "s" "k" Head.empty []) with
        | Error(AppendRefusal.Unavailable m) -> m
        | other -> sprintf "%A" other)
    StreamStore.checkpoints store
    |> Option.map (fun c ->
        match now (c.List "s") with
        | Error m -> m
        | Ok _ -> "ok")
    StreamStore.feed store
    |> Option.map (fun f ->
        match now (f.Read 0L 1) with
        | Error m -> m
        | Ok _ -> "ok")
    StreamStore.hold store
    |> Option.map (fun h ->
        match now (h.Release "s") with
        | Error m -> m
        | Ok _ -> "ok")
    StreamStore.retire store
    |> Option.map (fun r ->
        match now (r.Retire "s") with
        | Error m -> m
        | Ok _ -> "ok")
]

let private attachAll (store: StreamStore) : StreamStore =
    store
    |> StreamStore.withKeyed (keyedMarked "k")
    |> StreamStore.withCheckpoints (checkpointsMarked "c")
    |> StreamStore.withFeed (feedMarked "f")
    |> StreamStore.withHold (holdMarked "h")
    |> StreamStore.withRetire (retireMarked "r")

let cases: Case list = [
    case "a store built from the base acts claims no capability"
    <| fun expect ->
        equal expect "the capabilities" [ None; None; None; None; None ] (markers (StreamStore.create bare))

    case "a capability attached is the one asked for, and the rest stay unclaimed"
    <| fun expect ->
        let store = StreamStore.create bare |> StreamStore.withFeed (feedMarked "f")
        equal expect "the capabilities" [ None; None; Some "f"; None; None ] (markers store)

    case "every capability attached is answered, in whatever order it was attached"
    <| fun expect ->
        let forward = attachAll (StreamStore.create bare)

        let backward =
            StreamStore.create bare
            |> StreamStore.withRetire (retireMarked "r")
            |> StreamStore.withHold (holdMarked "h")
            |> StreamStore.withFeed (feedMarked "f")
            |> StreamStore.withCheckpoints (checkpointsMarked "c")
            |> StreamStore.withKeyed (keyedMarked "k")

        let want = [ Some "k"; Some "c"; Some "f"; Some "h"; Some "r" ]
        equal expect "attached forward" want (markers forward)
        equal expect "attached backward" want (markers backward)

    case "attaching a capability again replaces it, and leaves the base acts as they were"
    <| fun expect ->
        let store =
            attachAll (StreamStore.create bare) |> StreamStore.withHold (holdMarked "h2")

        equal expect "the capabilities" [ Some "k"; Some "c"; Some "f"; Some "h2"; Some "r" ] (markers store)
        let streams = StreamStore.streams store

        equal
            expect
            "the base append"
            (Ok { Seq = 4; Hash = "x" })
            (now (streams.Append "s" { Seq = 4; Hash = "x" } []))

        equal expect "the durability" Durability.Volatile streams.Durability

    case "the memory store claims keyed append, checkpoints, the feed and retire, no hold, and declares Volatile"
    <| fun expect ->
        let store = MemoryStore.create ()
        expect "keyed append" (StreamStore.keyed store).IsSome
        expect "checkpoints" (StreamStore.checkpoints store).IsSome
        expect "the feed" (StreamStore.feed store).IsSome
        expect "retire" (StreamStore.retire store).IsSome
        expect "no hold" (StreamStore.hold store).IsNone
        equal expect "the durability" Durability.Volatile (StreamStore.streams store).Durability

    case "the memory store answers every act at once"
    <| fun expect ->
        let store = MemoryStore.create ()
        let s = StreamStore.streams store

        let row = {
            Seq = 1
            Prev = ""
            Hash = "h1"
            Body = "b"
        }

        expect "append" (Reply.tryNow (s.Append "a" Head.empty [ row ])).IsSome
        expect "read" (Reply.tryNow (s.Read "a" 1 1)).IsSome
        expect "head" (Reply.tryNow (s.Head "a")).IsSome
        expect "names" (Reply.tryNow (s.Names())).IsSome

    case "a memory store's act does its work when its reply is asked for, not before"
    <| fun expect ->
        let store = MemoryStore.create ()
        let s = StreamStore.streams store

        let pending =
            s.Append "a" Head.empty [
                {
                    Seq = 1
                    Prev = ""
                    Hash = "h1"
                    Body = "b"
                }
            ]

        equal expect "the head before the reply is asked for" (Ok Head.empty) (now (s.Head "a"))
        equal expect "the answer" (Ok { Seq = 1; Hash = "h1" }) (now pending)
        equal expect "the head after" (Ok { Seq = 1; Hash = "h1" }) (now (s.Head "a"))

    case "two memory stores share nothing"
    <| fun expect ->
        let one = StreamStore.streams (MemoryStore.create ())
        let two = StreamStore.streams (MemoryStore.create ())

        ok
            "the append"
            (now (
                one.Append "a" Head.empty [
                    {
                        Seq = 1
                        Prev = ""
                        Hash = "h1"
                        Body = "b"
                    }
                ]
            ))
        |> ignore

        equal expect "the other store's names" (Ok []) (now (two.Names()))

    case "a callback may act on the memory store again: every act of its own answers inside it"
    <| fun expect ->
        let store = MemoryStore.create ()
        let s = StreamStore.streams store

        let row seq = {
            Seq = seq
            Prev = ""
            Hash = sprintf "h%d" seq
            Body = "b"
        }

        let inner = ref None

        s.Append "a" Head.empty [ row 1 ] (fun first ->
            let head = ok "the first append" first

            s.Append "a" head [ row 2 ] (fun second -> s.Read "a" 1 2 (fun rows -> inner.Value <- Some(second, rows))))

        equal
            expect
            "the answers given inside the callbacks"
            (Some(Ok { Seq = 2; Hash = "h2" }, Ok [ row 1; row 2 ]))
            inner.Value
]
