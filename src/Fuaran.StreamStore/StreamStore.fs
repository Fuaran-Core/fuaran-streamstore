// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.StreamStore

/// The capabilities attached to a store. Internal, so a capability added later is a field no caller sees.
type internal Attached = {
    Keyed: Keyed option
    Checkpoints: Checkpoints option
    Feed: Feed option
    Hold: Hold option
    Retire: Retire option
}

/// A store (DECISIONS.md D2, D4): the base acts and whatever else it offers. Opaque: built by `StreamStore.create`,
/// given capabilities by `StreamStore.withKeyed` and its siblings, and asked for one by `StreamStore.keyed` and its
/// siblings, each of which answers an option. Nothing is learned of a store by a type test, so the same calls answer
/// on .NET and under Fable, and a capability added later is a new pair of functions, which is additive. Its acts may
/// be called from several threads at once (`Streams`, DECISIONS.md D8).
[<Sealed>]
type StreamStore internal (streams: Streams, attached: Attached) =
    member internal _.Streams = streams
    member internal _.Attached = attached

[<RequireQualifiedAccess>]
module StreamStore =

    /// A store that offers the base acts and no capability.
    let create (streams: Streams) : StreamStore =
        StreamStore(
            streams,
            {
                Keyed = None
                Checkpoints = None
                Feed = None
                Hold = None
                Retire = None
            }
        )

    /// The store's base acts.
    let streams (store: StreamStore) : Streams = store.Streams

    let private attach (f: Attached -> Attached) (store: StreamStore) : StreamStore =
        StreamStore(store.Streams, f store.Attached)

    /// The store, offering keyed append through `keyed`. Attaching again replaces it.
    let withKeyed (keyed: Keyed) (store: StreamStore) : StreamStore =
        attach (fun a -> { a with Keyed = Some keyed }) store

    /// The store's keyed append, if it offers one.
    let keyed (store: StreamStore) : Keyed option = store.Attached.Keyed

    /// The store, offering checkpoints and compaction through `checkpoints`. Attaching again replaces them.
    let withCheckpoints (checkpoints: Checkpoints) (store: StreamStore) : StreamStore =
        attach
            (fun a -> {
                a with
                    Checkpoints = Some checkpoints
            })
            store

    /// The store's checkpoints, if it offers them.
    let checkpoints (store: StreamStore) : Checkpoints option = store.Attached.Checkpoints

    /// The store, offering the feed through `feed`. Attaching again replaces it.
    let withFeed (feed: Feed) (store: StreamStore) : StreamStore =
        attach (fun a -> { a with Feed = Some feed }) store

    /// The store's feed, if it offers one.
    let feed (store: StreamStore) : Feed option = store.Attached.Feed

    /// The store, offering a hold across processes through `hold`. Attaching again replaces it.
    let withHold (hold: Hold) (store: StreamStore) : StreamStore =
        attach (fun a -> { a with Hold = Some hold }) store

    /// The store's hold, if it offers one.
    let hold (store: StreamStore) : Hold option = store.Attached.Hold

    /// The store, offering retire through `retire`. Attaching again replaces it.
    let withRetire (retire: Retire) (store: StreamStore) : StreamStore =
        attach (fun a -> { a with Retire = Some retire }) store

    /// The store's retire, if it offers one.
    let retire (store: StreamStore) : Retire option = store.Attached.Retire
