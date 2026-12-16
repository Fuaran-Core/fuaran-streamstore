// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Directories for the suite, rows to append, the journal settings a chained journal is read with, and the store
/// opened as the law kit's subject.
module Fuaran.StreamStore.Files.Tests.Dirs

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open Fuaran.Core
open Fuaran.StreamStore
open Fuaran.StreamStore.Testing

let rec private findRoot (dir: DirectoryInfo) : DirectoryInfo =
    if File.Exists(Path.Combine(dir.FullName, "Fuaran.StreamStore.slnx")) then
        dir
    else
        match dir.Parent with
        | null -> failwith "no Fuaran.StreamStore.slnx above the test's directory"
        | parent -> findRoot parent

/// The repository's root.
let repository = lazy (findRoot (DirectoryInfo AppContext.BaseDirectory)).FullName

/// The committed fixtures.
let fixtures () =
    Path.Combine(repository.Value, "tests", "Fuaran.StreamStore.Files.Tests", "fixtures")

/// This run's directories, under the repository's ignored `artifacts/`, removed at the end of the run.
let root =
    lazy
        (let dir =
            Path.Combine(repository.Value, "artifacts", "files-tests", Guid.NewGuid().ToString("N").Substring(0, 12))

         Directory.CreateDirectory dir |> ignore
         dir)

let private counter = ref 0

/// A directory no store has used yet. It is not made: the store makes it.
let fresh () : string =
    Path.Combine(root.Value, sprintf "d%d" (Interlocked.Increment &counter.contents))

let private tables = List<HoldTable>()

/// A hold table of the suite's own, which stands for another process; every one is ended before the directories are
/// removed.
let internal table () : HoldTable =
    let t = HoldTable 4096
    lock tables (fun () -> tables.Add t)
    t

/// End every hold the suite's tables and the process's table have, and remove this run's directories.
let cleanUp () =
    for t in lock tables (fun () -> List.ofSeq tables) do
        t.Abandon()

    HoldTable.Process.Abandon()

    if root.IsValueCreated && Directory.Exists root.Value then
        try
            Directory.Delete(root.Value, true)
        with _ ->
            ()

/// A directory's file for a stream, with the extension given.
let fileOf (dir: string) (extension: string) (name: string) : string =
    Path.Combine(dir, FileStore.stemOf name + extension)

/// The bytes of a stream's file, or none.
let bytesOf (dir: string) (name: string) : byte[] =
    let path = fileOf dir FileStore.DataExtension name

    if File.Exists path then File.ReadAllBytes path else [||]

/// `n` rows after `head`, each linked to the one before, their hashes named by `tag` and their place.
let rows (head: Head) (tag: string) (n: int) : Row list =
    List.init n (fun i -> head.Seq + 1 + i)
    |> List.fold
        (fun (prev, acc) seq ->
            let hash = sprintf "%s-%d" tag seq

            hash,
            {
                Seq = seq
                Prev = prev
                Hash = hash
                Body = sprintf "{\"%s\":%d}" tag seq
            }
            :: acc)
        (head.Hash, [])
    |> snd
    |> List.rev

/// The head a stream stands at after `rows`, appended at `head`.
let headAfter (head: Head) (rows: Row list) : Head =
    rows |> List.tryLast |> Option.map Head.ofRow |> Option.defaultValue head

// ---------------------------------------------------------------------------------------------------------------------
//  A journal chained from its run: the genesis is the SHA-256 of "fuaran-journal-v1\n" and the run's id, and each digest
//  the SHA-256 of the digest before it, a line feed and the body. Its lines are the store's plain lines.
// ---------------------------------------------------------------------------------------------------------------------

/// A journal's genesis, from its run's id.
let journalGenesis (run: string) : string =
    Hash.sha256Hex ("fuaran-journal-v1\n" + run)

/// A journal's digest of a body after the digest before it.
let journalDigest (prev: string) (body: string) : string = Hash.sha256Hex (prev + "\n" + body)

/// The run a journal entry names, from its body's `invocation` field.
let invocationOf (body: string) : string option =
    try
        use doc = JsonDocument.Parse body

        match doc.RootElement.TryGetProperty "invocation" with
        | true, value when value.ValueKind = JsonValueKind.String -> Some(value.GetString())
        | _ -> None
    with _ ->
        None

/// The settings a directory of journals is read with: its genesis, and its runs named from their first entry.
let journalSettings: FileSettings = {
    Genesis = Some journalGenesis
    NameOf = Some invocationOf
}

/// Rows chained as a journal's are, after `head` of the run `run`, one for each body.
let journalRows (run: string) (head: Head) (bodies: string list) : Row list =
    bodies
    |> List.mapi (fun i body -> head.Seq + 1 + i, body)
    |> List.fold
        (fun (prev, acc) (seq, body) ->
            let hash = journalDigest prev body

            hash,
            {
                Seq = seq
                Prev = prev
                Hash = hash
                Body = body
            }
            :: acc)
        ((if head.Seq = 0 then journalGenesis run else head.Hash), [])
    |> snd
    |> List.rev

// ---------------------------------------------------------------------------------------------------------------------
//  The store as the law kit's subject.
// ---------------------------------------------------------------------------------------------------------------------

/// The store over `dir` for the given hold table, with no faults.
let internal opening (holds: HoldTable) (dir: string) : StreamStore =
    FileStore.openWith holds FileFaults.none true FileSettings.standard dir

/// A store whose acts alternate between two stores over one directory in one process: each act goes to the other
/// handle from the last.
let alternating (a: StreamStore) (b: StreamStore) : StreamStore =
    let turn = ref 0

    let next () =
        if Interlocked.Increment &turn.contents % 2 = 0 then
            a
        else
            b

    let s () = StreamStore.streams (next ())

    StreamStore.create {
        Append = fun stream expected rows -> (s ()).Append stream expected rows
        Read = fun stream from upTo -> (s ()).Read stream from upTo
        Head = fun stream -> (s ()).Head stream
        Names = fun () -> (s ()).Names()
        Durability = (StreamStore.streams a).Durability
    }
    |> StreamStore.withHold {
        Release = fun stream -> (StreamStore.hold (next ())).Value.Release stream
    }
    |> StreamStore.withRetire {
        Retire = fun stream -> (StreamStore.retire (next ())).Value.Retire stream
    }

/// The store as the law kit's subject, in this process: a fresh store is a new directory under the process's own hold
/// table; a rival is a store over the same directory under a second table, which stands for a second process; an
/// abandon ends the process table's holds as a kill would, and a reopen abandons them and opens the directory again.
/// `handles` is 1 for one store over each directory, 2 for `alternating` stores.
let subject (name: string) (handles: int) : Subject =
    let dirs = Dictionary<StreamStore, string>(HashIdentity.Reference)

    let openAt (dir: string) =
        let store =
            if handles = 1 then
                FileStore.create dir
            else
                alternating (FileStore.create dir) (FileStore.create dir)

        lock dirs (fun () -> dirs[store] <- dir)
        store

    let dirOf (store: StreamStore) = lock dirs (fun () -> dirs[store])

    {
        Name = name
        Fresh = fun () -> openAt (fresh ())
        Reopen =
            Some(fun store ->
                HoldTable.Process.Abandon()
                openAt (dirOf store))
        Rival = Some(fun store -> opening (table ()) (dirOf store))
        Abandon = Some(fun _ -> HoldTable.Process.Abandon())
    }

/// Text that a line of a test's own makes from a field: escaped as a full line's field is.
let field (text: string) : string = FileForm.escape text

/// A field of a test's own line read back.
let unfield (text: string) : string =
    match FileForm.unescape text with
    | Ok text -> text
    | Error why -> failwithf "an unreadable field: %s" why

/// UTF-8 bytes of `text`.
let utf8 (text: string) : byte[] = Encoding.UTF8.GetBytes text
