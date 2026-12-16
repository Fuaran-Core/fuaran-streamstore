// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The law kit over the file store: every law of every capability it claims, over one handle on each directory and
/// over two handles on one directory in one process, a rival being a second hold table; and the hold laws and the
/// durability law again with every handle in a child process of its own, a rival being a second child and an abandon
/// a kill.
module Fuaran.StreamStore.Files.Tests.LawTests

open System.Collections.Generic
open System.Threading
open Fuaran.StreamStore
open Fuaran.StreamStore.Testing
open Fuaran.StreamStore.Tests.Check
open Fuaran.StreamStore.Files.Tests.Dirs

/// The laws the store skips: it claims no keyed append, no checkpoints and no feed.
let private unclaimed =
    Laws.all
    |> List.filter (fun l ->
        l.Needs
        |> List.exists (fun c -> c = Capability.Keyed || c = Capability.Checkpoints || c = Capability.Feed))
    |> List.map _.Name

let private holdLaws =
    Laws.all |> List.filter (fun l -> List.contains Capability.Hold l.Needs)

let private mustRun = [
    "a store that declares it survives a restart reads back every stream as it was left"
    "of several appends racing one head, exactly one lands, and every other answers Stale naming the winner's head"
    "a stream one process holds refuses another process's append and reads"
    "a released stream may be taken by another process"
    "a process that ends without releasing frees what it held"
]

let private report (expect: string -> bool -> unit) (report: Report) =
    for line in Report.lines report do
        printfn "  %s" line

    for (law, failures) in Report.failed report do
        expect (sprintf "%s: %s" law (String.concat "; " failures)) false

let private passes (subject: Subject) : Case =
    caseAsync (sprintf "the %s passes every law it claims, and skips only keyed, checkpoint and feed laws" subject.Name)
    <| fun expect -> async {
        // Each racing act waits on a thread-pool thread for the others (D9): give the pool one per racer at once.
        let workers, ports = ThreadPool.GetMinThreads()
        ThreadPool.SetMinThreads(max workers 8, ports) |> ignore
        let! r = Laws.run subject
        report expect r
        equal expect "the laws skipped" (List.sort unclaimed) (Report.skipped r |> List.map fst |> List.sort)
        equal expect "the laws that ran" (Laws.all.Length - unclaimed.Length) (Report.ran r).Length

        for name in mustRun do
            expect
                (sprintf "%s ran" name)
                (Report.ran r
                 |> List.exists (fun x -> x.Law = name && x.Verdict = Verdict.Passed))
    }

/// Every handle a child process of its own: a fresh store is a child over a new directory, a rival a second child over
/// it, an abandon kills the first, and a reopen kills it and starts another.
let private inChildren () : Subject =
    let dirs = Dictionary<StreamStore, string * Children.Remote>(HashIdentity.Reference)

    let startAt (dir: string) =
        let remote = Children.Remote.start dir
        lock dirs (fun () -> dirs[remote.Store] <- (dir, remote))
        remote.Store

    let entry (store: StreamStore) = lock dirs (fun () -> dirs[store])

    {
        Name = "file store with every handle in a child process"
        Fresh = fun () -> startAt (fresh ())
        Reopen =
            Some(fun store ->
                let dir, remote = entry store
                Children.kill remote.Child
                startAt dir)
        Rival = Some(fun store -> startAt (fst (entry store)))
        Abandon = Some(fun store -> Children.kill (snd (entry store)).Child)
    }

let cases: Case list = [
    case "the store declares that it survives a restart, and claims the hold and retire and nothing else"
    <| fun expect ->
        let store = FileStore.create (fresh ())
        equal expect "its durability" Durability.SurvivesRestart (StreamStore.streams store).Durability

        for c in [ Capability.Hold; Capability.Retire ] do
            expect (sprintf "it claims %A" c) (Capability.claimed store c)

        for c in [ Capability.Keyed; Capability.Checkpoints; Capability.Feed ] do
            expect (sprintf "it does not claim %A" c) (not (Capability.claimed store c))

    passes (subject "file store" 1)
    passes (subject "file store over two handles in one process" 2)

    caseAsync "the hold laws and the durability law pass with every handle in a child process of its own"
    <| fun expect -> async {
        let laws =
            holdLaws
            @ (Laws.all |> List.filter (fun l -> List.contains Capability.Durability l.Needs))

        let! r = Laws.runWith laws (inChildren ())
        report expect r
        equal expect "the laws that ran" laws.Length (Report.ran r).Length
        Children.killAll ()
    }
]
