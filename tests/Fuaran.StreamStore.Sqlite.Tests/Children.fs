// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Child processes: this same executable, started with `--child` and a mode, acting on a database another process
/// also acts on. A child writes one line per answer to its standard output, fields split by `|`.
module Fuaran.StreamStore.Sqlite.Tests.Children

open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Threading
open Fuaran.StreamStore

/// Start this executable as a child in `mode`, its output read by the caller.
let start (mode: string list) : Process =
    let info = ProcessStartInfo()
    let host = Environment.ProcessPath

    // Run as `dotnet <the test assembly>`, the host is `dotnet` and the assembly is its first argument; run as the
    // executable itself, it is the host.
    if Path.GetFileNameWithoutExtension host = "dotnet" then
        info.FileName <- host
        info.ArgumentList.Add(Assembly.GetEntryAssembly().Location)
    else
        info.FileName <- host

    info.ArgumentList.Add "--child"

    for argument in mode do
        info.ArgumentList.Add argument

    info.UseShellExecute <- false
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true
    Process.Start info

/// Wait until `ticks` (UTC), spinning for the last moment so several processes leave it together.
let private waitUntil (ticks: int64) =
    let left () =
        TimeSpan.FromTicks(ticks - DateTime.UtcNow.Ticks)

    while left () > TimeSpan.FromMilliseconds 20.0 do
        Thread.Sleep 5

    while DateTime.UtcNow.Ticks < ticks do
        ()

let private say (line: string) =
    Console.Out.WriteLine line
    Console.Out.Flush()

let private headText (head: Head) = sprintf "%d|%s" head.Seq head.Hash

/// `race <db> <id> <rounds> <start ticks> <step ms>`: open the store at the start instant, then in each round append
/// two rows to that round's stream at the empty head, at the round's instant, and say what the store answered.
let private race (path: string) (id: string) (rounds: int) (start: int64) (stepMs: int) : int =
    waitUntil start

    match SqliteStore.create (Databases.at path) with
    | Error refusal ->
        say (sprintf "open|%s|%A" id refusal)
        2
    | Ok store ->
        let s = StreamStore.streams store

        for round in 1..rounds do
            waitUntil (start + TimeSpan.FromMilliseconds(float (round * stepMs)).Ticks)
            let rows = Databases.rows Head.empty (sprintf "c%s" id) 2

            s.Append (sprintf "race-%d" round) Head.empty rows (fun answer ->
                match answer with
                | Ok head -> say (sprintf "%d|%s|ok|%s" round id (headText head))
                | Error(AppendRefusal.Stale(expected, actual)) ->
                    say (sprintf "%d|%s|stale|%s|%s" round id (headText expected) (headText actual))
                | Error other -> say (sprintf "%d|%s|other|%A" round id other))

        0

/// `kill-after-write <db> <stream> <key>`: append two rows under a key, and, given the answer, say it and wait to be
/// killed before doing anything with it.
let private killAfterWrite (path: string) (stream: string) (key: string) : int =
    let store = Databases.opening path

    (StreamStore.keyed store).Value.Append stream key Head.empty (Databases.rows Head.empty "first" 2) (fun answer ->
        match answer with
        | Ok(KeyedOutcome.Appended receipt) -> say (sprintf "answered|%s" (headText receipt))
        | other -> say (sprintf "other|%A" other)

        Thread.Sleep Timeout.Infinite)

    1

/// `hold-write <db> <stream>`: begin an immediate transaction, write a row and its head into the store's tables
/// without committing, say so, and wait to be killed.
let private holdWrite (path: string) (stream: string) : int =
    use connection =
        SqliteConnections.openConnection
            SqliteSettings.standard
            (SqliteConnections.connectionString SqliteSettings.standard (Databases.at path))

    use tx = connection.BeginTransaction(deferred = false)
    use command = connection.CreateCommand()
    command.Transaction <- tx

    command.CommandText <-
        """INSERT INTO stream_rows (stream, seq, prev, hash, body) VALUES ($stream, 1, '', 'killed-1', 'never committed');
INSERT INTO stream_heads (stream, seq, hash) VALUES ($stream, 1, 'killed-1');"""

    command.Parameters.AddWithValue("$stream", stream) |> ignore
    command.ExecuteNonQuery() |> ignore
    say "holding"
    Thread.Sleep Timeout.Infinite
    1

/// Run the child `mode` names, answering its exit code.
let run (mode: string list) : int =
    match mode with
    | [ "race"; path; id; rounds; start; step ] -> race path id (int rounds) (int64 start) (int step)
    | [ "kill-after-write"; path; stream; key ] -> killAfterWrite path stream key
    | [ "hold-write"; path; stream ] -> holdWrite path stream
    | _ ->
        eprintfn "unknown child mode: %A" mode
        64

/// Read a child's lines until one satisfies `until` or `timeout` passes; answers the lines read.
let readUntil (child: Process) (until: string -> bool) (timeout: TimeSpan) : string list =
    let lines = Collections.Generic.List<string>()
    let deadline = DateTime.UtcNow + timeout
    let mutable found = false

    while not found && DateTime.UtcNow < deadline do
        let line = child.StandardOutput.ReadLineAsync()

        let left = deadline - DateTime.UtcNow

        if line.Wait(if left > TimeSpan.Zero then left else TimeSpan.Zero) then
            match line.Result with
            | null -> found <- true
            | text ->
                lines.Add text
                found <- until text
        else
            found <- true

    List.ofSeq lines

/// Kill a child and wait for it to be gone.
let kill (child: Process) =
    if not child.HasExited then
        child.Kill true

    child.WaitForExit()
