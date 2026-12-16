// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Fable oracle's runner, run under Node by the proof leg: a few answers of the extracted model, checked outright.
/// An expectation that fails is an uncaught exception, so the process exits non-zero and the leg is red. This
/// directory is held to the leg's independence guard, so this file reaches the extracted module and nothing else.
module FableOracleMain

let private expect (what: string) (holds: bool) =
    if not holds then
        failwithf "the extracted oracle disagrees under Fable: %s" what

let private blank = ""

let private head (seq: bigint) (hash: string) : StreamStoreModel.head<string> = { h_seq = seq; h_hash = hash }

let private row (seq: bigint) : StreamStoreModel.row<string> = {
    r_seq = seq
    r_prev = (if seq = 1I then "" else sprintf "h%O" (seq - 1I))
    r_hash = sprintf "h%O" seq
    r_body = sprintf "{\"n\":%O}" seq
}

let private landed (result: StreamStoreModel.res<StreamStoreModel.pair<'m, 'a>, 'e>) : 'm * 'a =
    match result with
    | StreamStoreModel.Good p -> p.first, p.second
    | StreamStoreModel.Bad _ -> failwith "the extracted oracle disagrees under Fable: an act was refused"

let rec private positions (es: StreamStoreModel.entry<string> list) : bigint list =
    match es with
    | [] -> []
    | e :: rest -> e.e_pos :: positions rest

let private m0: StreamStoreModel.memory<string> = StreamStoreModel.empty ()

let private m1, h1 =
    landed (StreamStoreModel.append_at blank m0 "a" (StreamStoreModel.empty_head blank) [ row 1I; row 2I ])

expect "an append at the head answers the last row's head" (h1 = head 2I "h2")
expect "the rows land in order" (StreamStoreModel.read blank m1 "a" 0I 10I = [ row 1I; row 2I ])

expect
    "an append at another head is Stale, naming the head held"
    (StreamStoreModel.append_at blank m1 "a" (StreamStoreModel.empty_head blank) [ row 1I ] = StreamStoreModel.Bad(
        StreamStoreModel.Stale(StreamStoreModel.empty_head blank, h1)
    ))

expect
    "a row off its place is Misplaced"
    (StreamStoreModel.append_at blank m1 "a" h1 [ row 4I ] = StreamStoreModel.Bad(StreamStoreModel.Misplaced(3I, 4I)))

let private m2, o2 =
    landed (StreamStoreModel.append_keyed blank m1 "a" "k" h1 [ row 3I ])

expect "a fresh key appends" (o2 = StreamStoreModel.Appended(head 3I "h3"))

let private m3, o3 =
    landed (StreamStoreModel.append_keyed blank m2 "a" "k" h1 [ row 9I ])

expect "a recorded key answers its first receipt and writes nothing" (o3 = StreamStoreModel.Duplicate(head 3I "h3"))
expect "the duplicate left the state" (m3 = m2)

let private m4 =
    match
        StreamStoreModel.save blank m3 "a" {
            c_seq = 2I
            c_hash = "h2"
            c_body = "cp"
        }
    with
    | StreamStoreModel.Good m -> m
    | StreamStoreModel.Bad _ -> failwith "the extracted oracle disagrees under Fable: a save was refused"

let private m5, gone = landed (StreamStoreModel.compact blank m4 "a" 2I)

expect "a compaction counts the rows it removed" (gone.gone_rows = 2I)
expect "a compaction keeps the head" (StreamStoreModel.head_of blank m5 "a" = head 3I "h3")
expect "the feed serves what is left" (positions (StreamStoreModel.feed_read blank m5 0I 10I) = [ 3I ])

let private m6 = StreamStoreModel.retire blank m5 "a"

expect
    "a retired stream reads as never appended"
    (StreamStoreModel.head_of blank m6 "a" = StreamStoreModel.empty_head blank)

expect "a retire keeps the counter" (m6.m_last = 3I)
expect "the names are in ordinal order" (StreamStoreModel.names blank (fun x y -> x < y) m3 = [ "a" ])

printfn "fable oracle: green"
