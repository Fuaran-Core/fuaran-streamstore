(*
   Copyright 2026 Diametrical Ltd

   Licensed under the Apache License, Version 2.0 (the "License");
   you may not use this file except in compliance with the License.
   You may obtain a copy of the License at

       http://www.apache.org/licenses/LICENSE-2.0

   Unless required by applicable law or agreed to in writing, software
   distributed under the License is distributed on an "AS IS" BASIS,
   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
   See the License for the specific language governing permissions and
   limitations under the License.
*)

/// Phase 872 — the memory store's pure model, in F*, and the stream store's reference theorems proved of it.
///
/// # What this module is
///
/// A model of `MemoryModel` (`src/Fuaran.StreamStore/Memory.fs`), clause for clause: the same state, the same
/// acts, the same tests in the same order and the same answers. Every definition names its F# counterpart in the
/// comment above it. The differential host (`tests/Fuaran.StreamStore.Tests/Shared/ModelDifferential.fs`) runs the
/// extraction of this module beside the shipped memory store over generated sequences of acts and requires the same
/// answers and the same observable state after every act: that host is the only thing that says this model is about
/// the code that ships. The law kit is also run over the extraction wrapped as a store (`ModelStore.fs`).
///
/// # The representation
///
/// Text of every kind (a stream's name, a key, a hash, a body) is one type `t` with decidable equality and nothing
/// else, so no theorem here depends on what a text says. `blank` is the empty head's hash (`""` in F#), and `before`
/// orders the names the store answers (`String.CompareOrdinal(a, b) < 0`); only `names` reads it. Integers are
/// unbounded: a place or a position past the F# range is not modelled.
///
/// Each `Map` of the F# state is a list. A stream's rows and its row positions are lists in the order they were
/// appended, found by place with the first match; the feed is a list of slots in the order positions were given out;
/// checkpoints are a list kept in place order; keys are a list found by key; the lanes are a list found by stream,
/// an update removing the stream first. A map's `add` of a key above every key it holds is a `snoc` here; on a
/// reachable state that is every add the store makes (`inv` holds what the feed and the lanes rely on), and the
/// differential holds the rest.
///
/// # Acts, one at a time
///
/// An `act` is one of the five writes. `step m a` is the state after it, as `MemoryStore.create`'s `stepping` keeps
/// it: the next state when the act answers `Good`, the same state when it is refused. `run m acts` takes the acts in
/// turn. Reads change nothing and are not acts. A hold and a declared durability are not modelled (the memory store
/// claims neither), and neither is concurrency: the theorems are about acts one at a time, and the law kit's racing
/// laws hold the shipped store's lock.
///
/// # The theorems
///
///   * `append_at_head_lands`, `append_elsewhere_refused`, `stored_row_never_changes`, `keyed_stores_once` with
///     `keyed_answers_first_receipt`, `compaction_keeps_head_and_keys` and `feed_never_behind`: the six clauses of
///     the reference claim. The sixth is about the ENTRIES a read serves, the position, the stream and the whole
///     row, not only about the feed's slots.
///   * `inv` with `inv_empty`, `inv_step` and `inv_run`: the invariant of every reachable state, which ties the feed
///     to the lanes both ways; `inv_spec` and `held_row_in_feed` read it as rows.
///   * `feed_read_complete`, `feed_read_prefix` and `feed_read_no_gap`: a read loses nothing. An entry the feed holds
///     after a position is served by a long enough read, a shorter read is a prefix of a longer one, and a read that
///     serves an entry serves every entry the feed holds before it, so a reader that pages on from the last position
///     it was served misses no row the store still holds.
///   * `act_keeps_others`, `retire_empties_stream`, `refusal_keeps_state`, `misplaced_refused`,
///     `keyed_empty_leaves_key_fresh`, `key_outlives_compaction`, `key_leaves_with_retire` and
///     `positions_never_reused`: what else an act keeps and what it removes.
///
/// Nothing is admitted or assumed.
module StreamStoreModel

#set-options "--fuel 1 --ifuel 1"

(* ───────────────────────────────────────────────────────────────────
   Small closed types the model owns, so the extraction references
   `Prims` and nothing else.
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `'a option`.
type opt (a: Type0) =
  | ONone : opt a
  | OSome : item: a -> opt a

/// F#: `'a * 'b`.
type pair (a: Type0) (b: Type0) =
  | Pair : first: a -> second: b -> pair a b

/// F#: `Result<'a, 'e>`.
type res (a: Type0) (e: Type0) =
  | Good : value: a -> res a e
  | Bad : error: e -> res a e

/// F#: `Head`.
type head (t: eqtype) = {
  h_seq: int;
  h_hash: t
}

/// F#: `Row`.
type row (t: eqtype) = {
  r_seq: int;
  r_prev: t;
  r_hash: t;
  r_body: t
}

/// F#: `Checkpoint`.
type checkpoint (t: eqtype) = {
  c_seq: int;
  c_hash: t;
  c_body: t
}

/// F#: one entry of `Memory.Feed`: the stream and place of the row at a position.
type slot (t: eqtype) = {
  f_pos: int;
  f_stream: t;
  f_seq: int
}

/// F#: `FeedEntry`.
type entry (t: eqtype) = {
  e_pos: int;
  e_stream: t;
  e_row: row t
}

/// F#: `Compaction`.
type compaction = {
  gone_rows: int;
  gone_cps: int
}

/// F#: `Lane`.
type lane (t: eqtype) = {
  l_head: head t;
  l_rows: list (row t);
  l_keys: list (pair t (head t));
  l_cps: list (checkpoint t);
  l_positions: list (pair int int)
}

/// F#: `Memory`.
type memory (t: eqtype) = {
  m_lanes: list (pair t (lane t));
  m_feed: list (slot t);
  m_last: int
}

/// F#: the two cases of `AppendRefusal` the memory store answers.
type refusal (t: eqtype) =
  | Stale : expected: head t -> actual: head t -> refusal t
  | Misplaced : want: int -> got: int -> refusal t

/// F#: `KeyedOutcome`.
type keyed_outcome (t: eqtype) =
  | Appended : receipt: head t -> keyed_outcome t
  | Duplicate : receipt: head t -> keyed_outcome t

/// F#: the four errors the memory store's checkpoints answer, each one message of `Memory.fs`.
type cp_refusal =
  | NeverAppended : cp_refusal
  | Outside : at: int -> head_seq: int -> cp_refusal
  | AlreadyAt : at: int -> cp_refusal
  | NoCheckpointAt : at: int -> cp_refusal

(* ───────────────────────────────────────────────────────────────────
   Lists.
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `List.append`.
let rec append (#a: Type0) (xs ys: list a) : Tot (list a) (decreases xs) =
  match xs with
  | [] -> ys
  | x :: rest -> x :: append rest ys

/// F#: `Map.add` of a key above every key held.
let snoc (#a: Type0) (xs: list a) (x: a) : list a = append xs [x]

/// F#: `List.length`.
let rec length (#a: Type0) (xs: list a) : Tot nat (decreases xs) =
  match xs with
  | [] -> 0
  | _ :: rest -> 1 + length rest

/// F#: `List.contains`.
let rec mem (#a: eqtype) (x: a) (xs: list a) : Tot bool (decreases xs) =
  match xs with
  | [] -> false
  | y :: rest -> y = x || mem x rest

/// F#: `List.tryLast`.
let rec last_of (#a: Type0) (xs: list a) : Tot (opt a) (decreases xs) =
  match xs with
  | [] -> ONone
  | [x] -> OSome x
  | _ :: rest -> last_of rest

(* ───────────────────────────────────────────────────────────────────
   The state.
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `Head.empty`.
let empty_head (#t: eqtype) (blank: t) : head t = { h_seq = 0; h_hash = blank }

/// F#: `Head.ofRow`.
let head_of_row (#t: eqtype) (r: row t) : head t = { h_seq = r.r_seq; h_hash = r.r_hash }

/// F#: `MemoryModel.emptyLane`.
let empty_lane (#t: eqtype) (blank: t) : lane t =
  { l_head = empty_head blank; l_rows = []; l_keys = []; l_cps = []; l_positions = [] }

/// F#: `MemoryModel.empty`.
let empty (#t: eqtype) (u: unit) : memory t = { m_lanes = []; m_feed = []; m_last = 0 }

/// F#: `Map.tryFind stream m.Lanes`.
let rec find_lane (#t: eqtype) (s: t) (ls: list (pair t (lane t))) : Tot (opt (lane t)) (decreases ls) =
  match ls with
  | [] -> ONone
  | Pair s' l :: rest -> if s' = s then OSome l else find_lane s rest

/// F#: `Map.remove stream m.Lanes`.
let rec drop_lane (#t: eqtype) (s: t) (ls: list (pair t (lane t))) : Tot (list (pair t (lane t))) (decreases ls) =
  match ls with
  | [] -> []
  | Pair s' l :: rest -> if s' = s then drop_lane s rest else Pair s' l :: drop_lane s rest

/// F#: `Map.add stream lane m.Lanes`.
let put_lane (#t: eqtype) (s: t) (l: lane t) (ls: list (pair t (lane t))) : list (pair t (lane t)) =
  Pair s l :: drop_lane s ls

/// F#: `MemoryModel.lane`.
let lane_of (#t: eqtype) (blank: t) (m: memory t) (s: t) : lane t =
  match find_lane s m.m_lanes with
  | ONone -> empty_lane blank
  | OSome l -> l

/// The state with `s`'s lane replaced.
let with_lane (#t: eqtype) (m: memory t) (s: t) (l: lane t) : memory t =
  { m with m_lanes = put_lane s l m.m_lanes }

/// F#: `MemoryModel.head`.
let head_of (#t: eqtype) (blank: t) (m: memory t) (s: t) : head t = (lane_of blank m s).l_head

(* ───────────────────────────────────────────────────────────────────
   The base acts.
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `MemoryModel.misplaced`: the first row not at the next place, as the place it should have and the place it
/// names. `next` is the place the first row should have.
let rec misplaced (#t: eqtype) (next: int) (rows: list (row t)) : Tot (opt (pair int int)) (decreases rows) =
  match rows with
  | [] -> ONone
  | r :: rest -> if r.r_seq = next then misplaced (next + 1) rest else OSome (Pair next r.r_seq)

/// What the fold of `MemoryModel.append` carries: the lane, the feed and the last position.
type landed (t: eqtype) = {
  d_lane: lane t;
  d_feed: list (slot t);
  d_last: int
}

/// F#: the fold of `MemoryModel.append`: each row at the next position.
let rec land (#t: eqtype) (s: t) (l: lane t) (feed: list (slot t)) (last: int) (rows: list (row t))
  : Tot (landed t) (decreases rows) =
  match rows with
  | [] -> { d_lane = l; d_feed = feed; d_last = last }
  | r :: rest ->
    let position = last + 1 in
    land s
      ({ l with
          l_head = head_of_row r;
          l_rows = snoc l.l_rows r;
          l_positions = snoc l.l_positions (Pair r.r_seq position) })
      (snoc feed ({ f_pos = position; f_stream = s; f_seq = r.r_seq }))
      position
      rest

/// F#: `MemoryModel.append`.
let append_at (#t: eqtype) (blank: t) (m: memory t) (s: t) (expected: head t) (rows: list (row t))
  : res (pair (memory t) (head t)) (refusal t) =
  let l = lane_of blank m s in
  if l.l_head <> expected then Bad (Stale expected l.l_head)
  else
    match misplaced (expected.h_seq + 1) rows with
    | OSome (Pair want got) -> Bad (Misplaced want got)
    | ONone ->
      match rows with
      | [] -> Good (Pair m expected)
      | _ ->
        let d = land s l m.m_feed m.m_last rows in
        Good (Pair ({ m_lanes = put_lane s d.d_lane m.m_lanes; m_feed = d.d_feed; m_last = d.d_last }) d.d_lane.l_head)

/// The rows of a list whose place lies between two places, both included.
let rec rows_between (#t: eqtype) (from upto: int) (rows: list (row t)) : Tot (list (row t)) (decreases rows) =
  match rows with
  | [] -> []
  | r :: rest ->
    if from <= r.r_seq && r.r_seq <= upto then r :: rows_between from upto rest else rows_between from upto rest

/// F#: `MemoryModel.read`.
let read (#t: eqtype) (blank: t) (m: memory t) (s: t) (from upto: int) : list (row t) =
  rows_between from upto (lane_of blank m s).l_rows

/// F#: the stable sort of `MemoryModel.names`, one name at a time.
let rec insert_name (#t: eqtype) (before: t -> t -> bool) (s: t) (ns: list t) : Tot (list t) (decreases ns) =
  match ns with
  | [] -> [s]
  | n :: rest -> if before s n then s :: ns else n :: insert_name before s rest

/// F#: `MemoryModel.names`, over a list of lanes.
let rec live_names (#t: eqtype) (blank: t) (before: t -> t -> bool) (ls: list (pair t (lane t)))
  : Tot (list t) (decreases ls) =
  match ls with
  | [] -> []
  | Pair s l :: rest ->
    if l.l_head <> empty_head blank then insert_name before s (live_names blank before rest)
    else live_names blank before rest

/// F#: `MemoryModel.names`.
let names (#t: eqtype) (blank: t) (before: t -> t -> bool) (m: memory t) : list t =
  live_names blank before m.m_lanes

(* ───────────────────────────────────────────────────────────────────
   Keyed append.
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `Map.tryFind key lane.Keys`.
let rec find_key (#t: eqtype) (k: t) (keys: list (pair t (head t))) : Tot (opt (head t)) (decreases keys) =
  match keys with
  | [] -> ONone
  | Pair k' h :: rest -> if k' = k then OSome h else find_key k rest

/// F#: `MemoryModel.appendKeyed`.
let append_keyed (#t: eqtype) (blank: t) (m: memory t) (s: t) (k: t) (expected: head t) (rows: list (row t))
  : res (pair (memory t) (keyed_outcome t)) (refusal t) =
  match find_key k (lane_of blank m s).l_keys with
  | OSome receipt -> Good (Pair m (Duplicate receipt))
  | ONone ->
    match append_at blank m s expected rows with
    | Bad e -> Bad e
    | Good (Pair m' receipt) ->
      match rows with
      | [] -> Good (Pair m' (Appended receipt))
      | _ ->
        let l = lane_of blank m' s in
        Good (Pair (with_lane m' s ({ l with l_keys = Pair k receipt :: l.l_keys })) (Appended receipt))

(* ───────────────────────────────────────────────────────────────────
   Checkpoints and compaction.
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `Map.containsKey seq lane.Checkpoints`.
let rec has_cp (#t: eqtype) (n: int) (cps: list (checkpoint t)) : Tot bool (decreases cps) =
  match cps with
  | [] -> false
  | c :: rest -> c.c_seq = n || has_cp n rest

/// F#: `Map.add checkpoint.Seq checkpoint lane.Checkpoints`, in place order.
let rec insert_cp (#t: eqtype) (c: checkpoint t) (cps: list (checkpoint t)) : Tot (list (checkpoint t)) (decreases cps) =
  match cps with
  | [] -> [c]
  | x :: rest -> if c.c_seq < x.c_seq then c :: cps else x :: insert_cp c rest

/// F#: `MemoryModel.save`.
let save (#t: eqtype) (blank: t) (m: memory t) (s: t) (c: checkpoint t) : res (memory t) cp_refusal =
  let l = lane_of blank m s in
  if l.l_head = empty_head blank then Bad NeverAppended
  else if c.c_seq < 0 || c.c_seq > l.l_head.h_seq then Bad (Outside c.c_seq l.l_head.h_seq)
  else if has_cp c.c_seq l.l_cps then Bad (AlreadyAt c.c_seq)
  else Good (with_lane m s ({ l with l_cps = insert_cp c l.l_cps }))

/// The checkpoints at or below a place, in place order.
let rec cps_upto (#t: eqtype) (n: int) (cps: list (checkpoint t)) : Tot (list (checkpoint t)) (decreases cps) =
  match cps with
  | [] -> []
  | c :: rest -> if c.c_seq <= n then c :: cps_upto n rest else cps_upto n rest

/// F#: `MemoryModel.latest`.
let latest (#t: eqtype) (blank: t) (m: memory t) (s: t) (upto: int) : opt (checkpoint t) =
  last_of (cps_upto upto (lane_of blank m s).l_cps)

/// F#: `MemoryModel.checkpoints`.
let checkpoints (#t: eqtype) (blank: t) (m: memory t) (s: t) : list (checkpoint t) = (lane_of blank m s).l_cps

/// F#: `l.Rows |> Map.filter (fun seq _ -> seq > through)`.
let rec rows_above (#t: eqtype) (n: int) (rows: list (row t)) : Tot (list (row t)) (decreases rows) =
  match rows with
  | [] -> []
  | r :: rest -> if r.r_seq > n then r :: rows_above n rest else rows_above n rest

/// F#: `goneRows.Count`.
let rec count_rows_upto (#t: eqtype) (n: int) (rows: list (row t)) : Tot nat (decreases rows) =
  match rows with
  | [] -> 0
  | r :: rest -> if r.r_seq <= n then 1 + count_rows_upto n rest else count_rows_upto n rest

/// F#: `l.Positions |> Map.filter (fun seq _ -> seq > through)`.
let rec positions_above (n: int) (ps: list (pair int int)) : Tot (list (pair int int)) (decreases ps) =
  match ps with
  | [] -> []
  | Pair seq p :: rest -> if seq > n then Pair seq p :: positions_above n rest else positions_above n rest

/// F#: `goneFeed`: the positions of the rows at or below a place.
let rec positions_upto (n: int) (ps: list (pair int int)) : Tot (list int) (decreases ps) =
  match ps with
  | [] -> []
  | Pair seq p :: rest -> if seq <= n then p :: positions_upto n rest else positions_upto n rest

/// F#: `l.Checkpoints |> Map.filter (fun seq _ -> seq >= through)`.
let rec cps_from (#t: eqtype) (n: int) (cps: list (checkpoint t)) : Tot (list (checkpoint t)) (decreases cps) =
  match cps with
  | [] -> []
  | c :: rest -> if c.c_seq >= n then c :: cps_from n rest else cps_from n rest

/// F#: `goneCheckpoints.Count`.
let rec count_cps_below (#t: eqtype) (n: int) (cps: list (checkpoint t)) : Tot nat (decreases cps) =
  match cps with
  | [] -> 0
  | c :: rest -> if c.c_seq < n then 1 + count_cps_below n rest else count_cps_below n rest

/// F#: `positions |> List.fold (fun feed position -> Map.remove position feed) m.Feed`.
let rec drop_positions (#t: eqtype) (gone: list int) (feed: list (slot t)) : Tot (list (slot t)) (decreases feed) =
  match feed with
  | [] -> []
  | x :: rest -> if mem x.f_pos gone then drop_positions gone rest else x :: drop_positions gone rest

/// F#: `MemoryModel.compact`.
let compact (#t: eqtype) (blank: t) (m: memory t) (s: t) (through: int) : res (pair (memory t) compaction) cp_refusal =
  let l = lane_of blank m s in
  if not (has_cp through l.l_cps) then Bad (NoCheckpointAt through)
  else
    let gone = positions_upto through l.l_positions in
    let l' =
      { l with
          l_rows = rows_above through l.l_rows;
          l_positions = positions_above through l.l_positions;
          l_cps = cps_from through l.l_cps }
    in
    Good (Pair ({ m with m_lanes = put_lane s l' m.m_lanes; m_feed = drop_positions gone m.m_feed })
      ({ gone_rows = count_rows_upto through l.l_rows; gone_cps = count_cps_below through l.l_cps }))

(* ───────────────────────────────────────────────────────────────────
   The feed and retire.
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `Map.find seq lane.Rows`, as an option.
let rec find_row (#t: eqtype) (n: int) (rows: list (row t)) : Tot (opt (row t)) (decreases rows) =
  match rows with
  | [] -> ONone
  | r :: rest -> if r.r_seq = n then OSome r else find_row n rest

/// F#: `gather` in `MemoryModel.feed`: up to `left` entries after a position, in position order.
let rec serve (#t: eqtype) (blank: t) (m: memory t) (slots: list (slot t)) (after: int) (left: int)
  : Tot (list (entry t)) (decreases slots) =
  match slots with
  | [] -> []
  | x :: rest ->
    if left <= 0 then []
    else if x.f_pos <= after then serve blank m rest after left
    else
      match find_row x.f_seq (lane_of blank m x.f_stream).l_rows with
      | OSome r -> { e_pos = x.f_pos; e_stream = x.f_stream; e_row = r } :: serve blank m rest after (left - 1)
      | ONone -> serve blank m rest after left

/// F#: `MemoryModel.feed`.
let feed_read (#t: eqtype) (blank: t) (m: memory t) (after: int) (count: int) : list (entry t) =
  if count <= 0 || after >= m.m_last then [] else serve blank m m.m_feed after count

/// F#: `l.Positions` as the list of its positions.
let rec all_positions (ps: list (pair int int)) : Tot (list int) (decreases ps) =
  match ps with
  | [] -> []
  | Pair _ p :: rest -> p :: all_positions rest

/// F#: `MemoryModel.retire`.
let retire (#t: eqtype) (blank: t) (m: memory t) (s: t) : memory t =
  { m with
      m_lanes = drop_lane s m.m_lanes;
      m_feed = drop_positions (all_positions (lane_of blank m s).l_positions) m.m_feed }

(* ───────────────────────────────────────────────────────────────────
   Acts, one at a time — ghost.
   ─────────────────────────────────────────────────────────────────── *)

/// One of the five writes, with what it is handed.
noeq type act (t: eqtype) =
  | AAppend : s: t -> expected: head t -> rows: list (row t) -> act t
  | AKeyed : s: t -> key: t -> expected: head t -> rows: list (row t) -> act t
  | ASave : s: t -> cp: checkpoint t -> act t
  | ACompact : s: t -> through: int -> act t
  | ARetire : s: t -> act t

/// The stream an act is on.
[@@ noextract_to "FSharp"]
let act_stream (#t: eqtype) (a: act t) : t =
  match a with
  | AAppend s _ _ -> s
  | AKeyed s _ _ _ -> s
  | ASave s _ -> s
  | ACompact s _ -> s
  | ARetire s -> s

/// Whether the act is refused: it answers `Bad`. A retire is never refused.
[@@ noextract_to "FSharp"]
let refused (#t: eqtype) (blank: t) (m: memory t) (a: act t) : bool =
  match a with
  | AAppend s e rows -> Bad? (append_at blank m s e rows)
  | AKeyed s k e rows -> Bad? (append_keyed blank m s k e rows)
  | ASave s c -> Bad? (save blank m s c)
  | ACompact s n -> Bad? (compact blank m s n)
  | ARetire _ -> false

/// F#: `MemoryStore.create`'s `stepping`: the next state when the act answers, the same state when it is refused.
[@@ noextract_to "FSharp"]
let step (#t: eqtype) (blank: t) (m: memory t) (a: act t) : memory t =
  match a with
  | AAppend s e rows -> (match append_at blank m s e rows with Good (Pair m' _) -> m' | Bad _ -> m)
  | AKeyed s k e rows -> (match append_keyed blank m s k e rows with Good (Pair m' _) -> m' | Bad _ -> m)
  | ASave s c -> (match save blank m s c with Good m' -> m' | Bad _ -> m)
  | ACompact s n -> (match compact blank m s n with Good (Pair m' _) -> m' | Bad _ -> m)
  | ARetire s -> retire blank m s

/// The acts, one at a time.
[@@ noextract_to "FSharp"]
let rec run (#t: eqtype) (blank: t) (m: memory t) (acts: list (act t)) : Tot (memory t) (decreases acts) =
  match acts with
  | [] -> m
  | a :: rest -> run blank (step blank m a) rest

(* ───────────────────────────────────────────────────────────────────
   The specification — ghost.
   ─────────────────────────────────────────────────────────────────── *)

/// The row at a place of a stream, if the stream holds one.
[@@ noextract_to "FSharp"]
let row_at (#t: eqtype) (blank: t) (m: memory t) (s: t) (n: int) : opt (row t) =
  find_row n (lane_of blank m s).l_rows

/// The head after appending rows at `h`: the last row's, or `h` when there is none.
[@@ noextract_to "FSharp"]
let rec last_head (#t: eqtype) (h: head t) (rows: list (row t)) : Tot (head t) (decreases rows) =
  match rows with
  | [] -> h
  | r :: rest -> last_head (head_of_row r) rest

/// The row positions an append gives out after `last`, one per row.
[@@ noextract_to "FSharp"]
let rec new_positions (#t: eqtype) (last: int) (rows: list (row t)) : Tot (list (pair int int)) (decreases rows) =
  match rows with
  | [] -> []
  | r :: rest -> Pair r.r_seq (last + 1) :: new_positions (last + 1) rest

/// The feed slots an append adds after `last`, one per row.
[@@ noextract_to "FSharp"]
let rec new_slots (#t: eqtype) (s: t) (last: int) (rows: list (row t)) : Tot (list (slot t)) (decreases rows) =
  match rows with
  | [] -> []
  | r :: rest -> { f_pos = last + 1; f_stream = s; f_seq = r.r_seq } :: new_slots s (last + 1) rest

/// How many leading rows are at their places, from `next`.
[@@ noextract_to "FSharp"]
let rec placed_prefix (#t: eqtype) (next: int) (rows: list (row t)) : Tot nat (decreases rows) =
  match rows with
  | [] -> 0
  | r :: rest -> if r.r_seq = next then 1 + placed_prefix (next + 1) rest else 0

/// The place of the row at index `i`, or `next - 1` past the end (no row's place, for a list at its places).
[@@ noextract_to "FSharp"]
let rec seq_at (#t: eqtype) (i: nat) (rows: list (row t)) : Tot int (decreases rows) =
  match rows with
  | [] -> 0
  | r :: rest -> if i = 0 then r.r_seq else seq_at (i - 1) rest

/// Whether an act removes the row at place `n` of stream `s` when it lands: a compaction of `s` through `n` or
/// above, or a retire of `s`.
[@@ noextract_to "FSharp"]
let removes (#t: eqtype) (a: act t) (s: t) (n: int) : bool =
  match a with
  | ACompact s' k -> s' = s && n <= k
  | ARetire s' -> s' = s
  | _ -> false

/// Whether some act of a sequence removes the row at place `n` of stream `s`.
[@@ noextract_to "FSharp"]
let rec any_removes (#t: eqtype) (acts: list (act t)) (s: t) (n: int) : Tot bool (decreases acts) =
  match acts with
  | [] -> false
  | a :: rest -> removes a s n || any_removes rest s n

/// Whether some act of a sequence retires stream `s`.
[@@ noextract_to "FSharp"]
let rec any_retires (#t: eqtype) (acts: list (act t)) (s: t) : Tot bool (decreases acts) =
  match acts with
  | [] -> false
  | ARetire s' :: rest -> s' = s || any_retires rest s
  | _ :: rest -> any_retires rest s

/// The feed's positions strictly ascend, each above `lo` and at most `hi`.
[@@ noextract_to "FSharp"]
let rec ascending (#t: eqtype) (lo hi: int) (xs: list (slot t)) : Tot bool (decreases xs) =
  match xs with
  | [] -> true
  | x :: rest -> lo < x.f_pos && x.f_pos <= hi && ascending x.f_pos hi rest

/// The entries' positions strictly ascend, each above `lo` and at most `hi`.
[@@ noextract_to "FSharp"]
let rec entries_ascending (#t: eqtype) (lo hi: int) (es: list (entry t)) : Tot bool (decreases es) =
  match es with
  | [] -> true
  | e :: rest -> lo < e.e_pos && e.e_pos <= hi && entries_ascending e.e_pos hi rest

/// The feed's half of the invariant `inv` below, which positions alone need: the counter is not negative, and the
/// feed's positions strictly ascend, each between 1 and the counter.
[@@ noextract_to "FSharp"]
let wf (#t: eqtype) (m: memory t) : bool = m.m_last >= 0 && ascending 0 m.m_last m.m_feed

[@@ noextract_to "FSharp"]
let imax (a b: int) : int = if a >= b then a else b

/// The rows' places strictly ascend, each above `lo` and at most `hi`.
[@@ noextract_to "FSharp"]
let rec rows_in (#t: eqtype) (lo hi: int) (rows: list (row t)) : Tot bool (decreases rows) =
  match rows with
  | [] -> true
  | r :: rest -> lo < r.r_seq && r.r_seq <= hi && rows_in r.r_seq hi rest

/// A lane's positions in step with its rows: the i-th position is recorded for the i-th row's place.
[@@ noextract_to "FSharp"]
let rec paired (#t: eqtype) (rows: list (row t)) (ps: list (pair int int)) : Tot bool (decreases rows) =
  match rows with
  | [] -> Nil? ps
  | r :: rest -> (match ps with | Pair n _ :: qs -> r.r_seq = n && paired rest qs | [] -> false)

/// A lane as every reachable state holds it: its head is not negative, its rows sit at strictly ascending places
/// none above the head, and it records one position per row, in step with them.
[@@ noextract_to "FSharp"]
let lane_ok (#t: eqtype) (l: lane t) : bool =
  l.l_head.h_seq >= 0 && rows_in 0 l.l_head.h_seq l.l_rows && paired l.l_rows l.l_positions

/// The slot of the feed an entry stands on.
[@@ noextract_to "FSharp"]
let slot_of (#t: eqtype) (e: entry t) : slot t = { f_pos = e.e_pos; f_stream = e.e_stream; f_seq = e.e_row.r_seq }

/// The feed holds an entry: its slot is in the feed, and its stream holds its whole row at that place.
[@@ noextract_to "FSharp"]
let in_feed (#t: eqtype) (blank: t) (m: memory t) (e: entry t) : bool =
  mem (slot_of e) m.m_feed && row_at blank m e.e_stream e.e_row.r_seq = OSome e.e_row

/// The invariant of every reachable state (`inv_empty`, `inv_step`, `inv_run`): `wf`; every lane is `lane_ok`; and
/// the feed and the lanes agree both ways, a slot `(p, s, n)` being in the feed exactly when stream `s` records
/// position `p` for place `n`. `inv_spec` reads it as rows: such a slot stands on a row the stream holds, every row a
/// stream holds has a slot, and no row has two.
[@@ noextract_to "FSharp"]
let inv (#t: eqtype) (blank: t) (m: memory t) : prop =
  wf m /\
  (forall (s: t). {:pattern (lane_of blank m s)} lane_ok (lane_of blank m s)) /\
  (forall (x: slot t). {:pattern (mem x m.m_feed)}
     mem x m.m_feed ==> mem (Pair x.f_seq x.f_pos) (lane_of blank m x.f_stream).l_positions) /\
  (forall (s: t) (n p: int). {:pattern (mem (Pair n p) (lane_of blank m s).l_positions)}
     mem (Pair n p) (lane_of blank m s).l_positions ==> mem ({ f_pos = p; f_stream = s; f_seq = n }) m.m_feed)

/// `xs` is a prefix of `ys`.
[@@ noextract_to "FSharp"]
let rec is_prefix (#a: eqtype) (xs ys: list a) : Tot bool (decreases xs) =
  match xs with
  | [] -> true
  | x :: xr -> (match ys with | y :: yr -> x = y && is_prefix xr yr | [] -> false)

/// The place a position stands for, among the positions at or below `k`.
[@@ noextract_to "FSharp"]
let rec upto_place (k: int) (ps: list (pair int int)) (p: int)
  : Pure int (requires mem p (positions_upto k ps)) (ensures fun n -> n <= k /\ mem (Pair n p) ps) (decreases ps) =
  match ps with
  | Pair n0 p0 :: rest -> if n0 <= k && p0 = p then n0 else upto_place k rest p

/// The place a position stands for.
[@@ noextract_to "FSharp"]
let rec all_place (ps: list (pair int int)) (p: int)
  : Pure int (requires mem p (all_positions ps)) (ensures fun n -> mem (Pair n p) ps) (decreases ps) =
  match ps with
  | Pair n0 p0 :: rest -> if p0 = p then n0 else all_place rest p

/// The position recorded for the row at place `n`.
[@@ noextract_to "FSharp"]
let rec pos_of (#t: eqtype) (rows: list (row t)) (ps: list (pair int int)) (n: int)
  : Pure int (requires paired rows ps /\ OSome? (find_row n rows)) (ensures fun p -> mem (Pair n p) ps)
    (decreases rows) =
  match rows with
  | r :: rest -> (match ps with | Pair _ p0 :: qs -> if r.r_seq = n then p0 else pos_of rest qs n)

(* ───────────────────────────────────────────────────────────────────
   Lemmas over lists and lanes.
   ─────────────────────────────────────────────────────────────────── *)

let rec append_nil (#a: Type0) (xs: list a) : Lemma (ensures append xs [] == xs) (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> append_nil rest

let rec append_assoc (#a: Type0) (xs ys zs: list a)
  : Lemma (ensures append (append xs ys) zs == append xs (append ys zs)) (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> append_assoc rest ys zs

let rec mem_append (#a: eqtype) (x: a) (xs ys: list a)
  : Lemma (ensures mem x (append xs ys) = (mem x xs || mem x ys)) (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> mem_append x rest ys

let rec find_row_append (#t: eqtype) (n: int) (xs ys: list (row t))
  : Lemma (ensures find_row n (append xs ys) == (match find_row n xs with OSome r -> OSome r | ONone -> find_row n ys))
    (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> find_row_append n rest ys

let rec find_lane_drop (#t: eqtype) (s s': t) (ls: list (pair t (lane t)))
  : Lemma (ensures find_lane s (drop_lane s' ls) == (if s = s' then ONone else find_lane s ls)) (decreases ls) =
  match ls with
  | [] -> ()
  | _ :: rest -> find_lane_drop s s' rest

let lane_of_with (#t: eqtype) (blank: t) (m: memory t) (s s': t) (l: lane t)
  : Lemma (ensures lane_of blank ({ m with m_lanes = put_lane s' l m.m_lanes }) s == (if s = s' then l else lane_of blank m s)) =
  find_lane_drop s s' m.m_lanes

let lane_of_drop (#t: eqtype) (blank: t) (m: memory t) (s s': t) (feed: list (slot t))
  : Lemma (ensures lane_of blank ({ m with m_lanes = drop_lane s' m.m_lanes; m_feed = feed }) s ==
                   (if s = s' then empty_lane blank else lane_of blank m s)) =
  find_lane_drop s s' m.m_lanes

#push-options "--fuel 2"
/// What the fold of an append leaves: the rows and positions extended in order, the head the last row's, the keys
/// and checkpoints kept, the feed extended by one slot per row, and the counter raised by the number of rows.
let rec land_spec (#t: eqtype) (s: t) (l: lane t) (feed: list (slot t)) (last: int) (rows: list (row t))
  : Lemma
    (ensures (let d = land s l feed last rows in
              d.d_lane.l_head == last_head l.l_head rows /\
              d.d_lane.l_rows == append l.l_rows rows /\
              d.d_lane.l_positions == append l.l_positions (new_positions last rows) /\
              d.d_lane.l_keys == l.l_keys /\
              d.d_lane.l_cps == l.l_cps /\
              d.d_feed == append feed (new_slots s last rows) /\
              d.d_last == last + length rows))
    (decreases rows) =
  match rows with
  | [] -> append_nil l.l_rows; append_nil l.l_positions; append_nil feed
  | r :: rest ->
    let position = last + 1 in
    let l1 = { l with
               l_head = head_of_row r;
               l_rows = snoc l.l_rows r;
               l_positions = snoc l.l_positions (Pair r.r_seq position) } in
    land_spec s l1 (snoc feed ({ f_pos = position; f_stream = s; f_seq = r.r_seq })) position rest;
    append_assoc l.l_rows [r] rest;
    append_assoc l.l_positions [Pair r.r_seq position] (new_positions position rest);
    append_assoc feed [{ f_pos = position; f_stream = s; f_seq = r.r_seq }] (new_slots s position rest)
#pop-options

(* ───────────────────────────────────────────────────────────────────
   The six clauses.
   ─────────────────────────────────────────────────────────────────── *)

/// Clause 1. An append at the stream's head, every row at the next place, lands every row in order: the answer is
/// the head of the last row (the expected head when there is none); the stream's rows and positions are the old ones
/// followed by the new, its keys and checkpoints are kept, the counter rises by the number of rows and the feed gains
/// one slot per row at the new positions. With no rows the state is the state.
let append_at_head_lands (#t: eqtype) (blank: t) (m: memory t) (s: t) (expected: head t) (rows: list (row t))
  : Lemma
    (requires (lane_of blank m s).l_head == expected /\ misplaced (expected.h_seq + 1) rows == ONone)
    (ensures (match append_at blank m s expected rows with
              | Bad _ -> False
              | Good (Pair m' h) ->
                let l = lane_of blank m s in
                let l' = lane_of blank m' s in
                h == last_head expected rows /\
                l'.l_head == h /\
                l'.l_rows == append l.l_rows rows /\
                l'.l_positions == append l.l_positions (new_positions m.m_last rows) /\
                l'.l_keys == l.l_keys /\
                l'.l_cps == l.l_cps /\
                m'.m_last == m.m_last + length rows /\
                m'.m_feed == append m.m_feed (new_slots s m.m_last rows) /\
                (rows == [] ==> m' == m))) =
  let l = lane_of blank m s in
  match rows with
  | [] -> append_nil l.l_rows; append_nil l.l_positions; append_nil m.m_feed
  | _ ->
    land_spec s l m.m_feed m.m_last rows;
    lane_of_with blank m s s (land s l m.m_feed m.m_last rows).d_lane

/// Clause 2. An append at any other head is refused `Stale`, naming the head the store holds, and leaves the whole
/// state equal.
let append_elsewhere_refused (#t: eqtype) (blank: t) (m: memory t) (s: t) (expected: head t) (rows: list (row t))
  : Lemma
    (requires (lane_of blank m s).l_head <> expected)
    (ensures append_at blank m s expected rows == Bad (Stale expected (lane_of blank m s).l_head) /\
             step blank m (AAppend s expected rows) == m) =
  ()

let rec rows_above_find (#t: eqtype) (n k: int) (xs: list (row t))
  : Lemma (ensures find_row n (rows_above k xs) == (if n > k then find_row n xs else ONone)) (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> rows_above_find n k rest

/// One act keeps a stored row or leaves its place empty, and only a compaction through it or a retire of its stream
/// empties it: no act puts another row at an occupied place.
let stored_row_step (#t: eqtype) (blank: t) (m: memory t) (a: act t) (s: t) (n: int) (r: row t)
  : Lemma
    (requires row_at blank m s n == OSome r)
    (ensures row_at blank (step blank m a) s n == OSome r \/
             (row_at blank (step blank m a) s n == ONone /\ removes a s n)) =
  match a with
  | AAppend s' e rows ->
    (match append_at blank m s' e rows with
     | Bad _ -> ()
     | Good (Pair m' _) ->
       if s' = s then begin
         append_at_head_lands blank m s e rows;
         find_row_append n (lane_of blank m s).l_rows rows
       end
       else (match rows with
             | [] -> ()
             | _ -> lane_of_with blank m s s' (land s' (lane_of blank m s') m.m_feed m.m_last rows).d_lane))
  | AKeyed s' k e rows ->
    (match find_key k (lane_of blank m s').l_keys with
     | OSome _ -> ()
     | ONone ->
       match append_at blank m s' e rows with
       | Bad _ -> ()
       | Good (Pair m1 h) ->
         (if s' = s then begin
            append_at_head_lands blank m s e rows;
            find_row_append n (lane_of blank m s).l_rows rows
          end
          else (match rows with
                | [] -> ()
                | _ -> lane_of_with blank m s s' (land s' (lane_of blank m s') m.m_feed m.m_last rows).d_lane));
         (match rows with
          | [] -> ()
          | _ ->
            let l1 = lane_of blank m1 s' in
            lane_of_with blank m1 s s' ({ l1 with l_keys = Pair k h :: l1.l_keys })))
  | ASave s' c ->
    (match save blank m s' c with
     | Bad _ -> ()
     | Good _ ->
       let l = lane_of blank m s' in
       lane_of_with blank m s s' ({ l with l_cps = insert_cp c l.l_cps }))
  | ACompact s' k ->
    (match compact blank m s' k with
     | Bad _ -> ()
     | Good _ ->
       let l = lane_of blank m s' in
       let l' = { l with
                  l_rows = rows_above k l.l_rows;
                  l_positions = positions_above k l.l_positions;
                  l_cps = cps_from k l.l_cps } in
       lane_of_with blank ({ m with m_feed = drop_positions (positions_upto k l.l_positions) m.m_feed }) s s' l';
       if s' = s then rows_above_find n k l.l_rows)
  | ARetire s' ->
    lane_of_drop blank m s s' (drop_positions (all_positions (lane_of blank m s').l_positions) m.m_feed)

/// Clause 3. A stored row never changes, over any sequence of acts: the stream still holds exactly that row at that
/// place afterwards, unless some act of the sequence is a compaction of the stream through the place or above, or a
/// retire of the stream.
let rec stored_row_never_changes (#t: eqtype) (blank: t) (m: memory t) (acts: list (act t)) (s: t) (n: int) (r: row t)
  : Lemma
    (requires row_at blank m s n == OSome r)
    (ensures row_at blank (run blank m acts) s n == OSome r \/ any_removes acts s n)
    (decreases acts) =
  match acts with
  | [] -> ()
  | a :: rest ->
    stored_row_step blank m a s n r;
    if removes a s n then () else stored_row_never_changes blank (step blank m a) rest s n r

/// A recorded key answers `Duplicate` with its receipt and writes nothing, whatever the head and the rows.
let keyed_duplicate_writes_nothing (#t: eqtype) (blank: t) (m: memory t) (s k: t) (h e: head t) (rows: list (row t))
  : Lemma
    (requires find_key k (lane_of blank m s).l_keys == OSome h)
    (ensures append_keyed blank m s k e rows == Good (Pair m (Duplicate h)) /\
             step blank m (AKeyed s k e rows) == m) =
  ()

/// Clause 4, first half. The first keyed append under a fresh key, with rows, that lands answers `Appended` with the
/// head the plain append answers, leaves every lane but the stream's, the feed and the counter as the plain append
/// does, leaves the stream's lane as the plain append does but for the key, and records the key with that receipt.
let keyed_stores_once (#t: eqtype) (blank: t) (m: memory t) (s k: t) (e: head t) (rows: list (row t))
  : Lemma
    (requires find_key k (lane_of blank m s).l_keys == ONone /\ Cons? rows /\ Good? (append_at blank m s e rows))
    (ensures (let Good (Pair m1 h) = append_at blank m s e rows in
              let l1 = lane_of blank m1 s in
              (match append_keyed blank m s k e rows with
               | Bad _ -> False
               | Good (Pair m2 o) ->
                 o == Appended h /\
                 m2.m_feed == m1.m_feed /\ m2.m_last == m1.m_last /\
                 lane_of blank m2 s == { l1 with l_keys = Pair k h :: l1.l_keys } /\
                 (forall (s': t). s' <> s ==> lane_of blank m2 s' == lane_of blank m1 s') /\
                 find_key k (lane_of blank m2 s).l_keys == OSome h))) =
  let Good (Pair m1 h) = append_at blank m s e rows in
  let l1 = lane_of blank m1 s in
  let aux (s': t) : Lemma (lane_of blank (with_lane m1 s ({ l1 with l_keys = Pair k h :: l1.l_keys })) s' ==
                           (if s' = s then { l1 with l_keys = Pair k h :: l1.l_keys } else lane_of blank m1 s')) =
    lane_of_with blank m1 s' s ({ l1 with l_keys = Pair k h :: l1.l_keys }) in
  FStar.Classical.forall_intro aux

/// A recorded key keeps its receipt through every act but a retire of its stream.
let key_persists (#t: eqtype) (blank: t) (m: memory t) (a: act t) (s k: t) (h: head t)
  : Lemma
    (requires find_key k (lane_of blank m s).l_keys == OSome h /\ ~(ARetire? a /\ ARetire?.s a == s))
    (ensures find_key k (lane_of blank (step blank m a) s).l_keys == OSome h) =
  match a with
  | AAppend s' e rows ->
    (match append_at blank m s' e rows with
     | Bad _ -> ()
     | Good _ ->
       if s' = s then append_at_head_lands blank m s e rows
       else (match rows with
             | [] -> ()
             | _ -> lane_of_with blank m s s' (land s' (lane_of blank m s') m.m_feed m.m_last rows).d_lane))
  | AKeyed s' k' e rows ->
    (match find_key k' (lane_of blank m s').l_keys with
     | OSome _ -> ()
     | ONone ->
       match append_at blank m s' e rows with
       | Bad _ -> ()
       | Good (Pair m1 h1) ->
         (if s' = s then append_at_head_lands blank m s e rows
          else (match rows with
                | [] -> ()
                | _ -> lane_of_with blank m s s' (land s' (lane_of blank m s') m.m_feed m.m_last rows).d_lane));
         (match rows with
          | [] -> ()
          | _ ->
            let l1 = lane_of blank m1 s' in
            lane_of_with blank m1 s s' ({ l1 with l_keys = Pair k' h1 :: l1.l_keys })))
  | ASave s' c ->
    (match save blank m s' c with
     | Bad _ -> ()
     | Good _ ->
       let l = lane_of blank m s' in
       lane_of_with blank m s s' ({ l with l_cps = insert_cp c l.l_cps }))
  | ACompact s' n ->
    (match compact blank m s' n with
     | Bad _ -> ()
     | Good _ ->
       let l = lane_of blank m s' in
       let l' = { l with
                  l_rows = rows_above n l.l_rows;
                  l_positions = positions_above n l.l_positions;
                  l_cps = cps_from n l.l_cps } in
       lane_of_with blank ({ m with m_feed = drop_positions (positions_upto n l.l_positions) m.m_feed }) s s' l')
  | ARetire s' ->
    lane_of_drop blank m s s' (drop_positions (all_positions (lane_of blank m s').l_positions) m.m_feed)

let rec key_persists_run (#t: eqtype) (blank: t) (m: memory t) (acts: list (act t)) (s k: t) (h: head t)
  : Lemma
    (requires find_key k (lane_of blank m s).l_keys == OSome h /\ not (any_retires acts s))
    (ensures find_key k (lane_of blank (run blank m acts) s).l_keys == OSome h)
    (decreases acts) =
  match acts with
  | [] -> ()
  | a :: rest ->
    key_persists blank m a s k h;
    key_persists_run blank (step blank m a) rest s k h

/// Clause 4, second half. After a keyed append with rows answered `Appended h`, over any sequence of acts that does
/// not retire the stream, a keyed append under the same key, at any head and with any rows, answers `Duplicate h`
/// and leaves the state equal: the key converges on its first receipt.
let keyed_answers_first_receipt (#t: eqtype) (blank: t) (m: memory t) (s k: t) (e: head t) (rows: list (row t))
  (acts: list (act t)) (e': head t) (rows': list (row t)) (h: head t)
  : Lemma
    (requires (match append_keyed blank m s k e rows with
               | Good (Pair _ (Appended h')) -> h' == h
               | _ -> False) /\ Cons? rows /\ not (any_retires acts s))
    (ensures (let Good (Pair m1 _) = append_keyed blank m s k e rows in
              let m2 = run blank m1 acts in
              append_keyed blank m2 s k e' rows' == Good (Pair m2 (Duplicate h)))) =
  let Good (Pair m1 _) = append_keyed blank m s k e rows in
  (match find_key k (lane_of blank m s).l_keys with
   | OSome _ -> ()
   | ONone -> keyed_stores_once blank m s k e rows);
  key_persists_run blank m1 acts s k h;
  keyed_duplicate_writes_nothing blank (run blank m1 acts) s k h e' rows'

/// A keyed append of no rows under a fresh key records no key and leaves the state equal, at the head or not.
let keyed_empty_leaves_key_fresh (#t: eqtype) (blank: t) (m: memory t) (s k: t) (e: head t)
  : Lemma
    (requires find_key k (lane_of blank m s).l_keys == ONone)
    (ensures (match append_keyed blank m s k e [] with
              | Good (Pair m' o) -> m' == m /\ o == Appended e /\ find_key k (lane_of blank m' s).l_keys == ONone
              | Bad x -> x == Stale e (lane_of blank m s).l_head) /\
             step blank m (AKeyed s k e []) == m) =
  ()

/// Clause 5. A compaction that answers keeps the stream's head and its keys, keeps exactly the rows and positions
/// above the place and the checkpoints at or above it, leaves the counter, and counts what it removed. Refused, it
/// names the place and leaves the state equal.
let compaction_keeps_head_and_keys (#t: eqtype) (blank: t) (m: memory t) (s: t) (k: int)
  : Lemma
    (ensures (let l = lane_of blank m s in
              match compact blank m s k with
              | Bad x -> x == NoCheckpointAt k /\ not (has_cp k l.l_cps) /\ step blank m (ACompact s k) == m
              | Good (Pair m' c) ->
                let l' = lane_of blank m' s in
                has_cp k l.l_cps /\
                l'.l_head == l.l_head /\
                l'.l_keys == l.l_keys /\
                l'.l_rows == rows_above k l.l_rows /\
                l'.l_positions == positions_above k l.l_positions /\
                l'.l_cps == cps_from k l.l_cps /\
                m'.m_last == m.m_last /\
                c.gone_rows == count_rows_upto k l.l_rows /\
                c.gone_cps == count_cps_below k l.l_cps)) =
  let l = lane_of blank m s in
  if has_cp k l.l_cps then
    lane_of_with blank ({ m with m_feed = drop_positions (positions_upto k l.l_positions) m.m_feed }) s s
      ({ l with
         l_rows = rows_above k l.l_rows;
         l_positions = positions_above k l.l_positions;
         l_cps = cps_from k l.l_cps })

/// A key outlives a compaction of its stream.
let key_outlives_compaction (#t: eqtype) (blank: t) (m: memory t) (s k: t) (n: int)
  : Lemma
    (ensures find_key k (lane_of blank (step blank m (ACompact s n)) s).l_keys == find_key k (lane_of blank m s).l_keys) =
  compaction_keeps_head_and_keys blank m s n

/// A retired stream reads as one never appended: no rows, the empty head, no key, no checkpoint.
let retire_empties_stream (#t: eqtype) (blank: t) (m: memory t) (s: t)
  : Lemma (ensures lane_of blank (step blank m (ARetire s)) s == empty_lane blank) =
  lane_of_drop blank m s s (drop_positions (all_positions (lane_of blank m s).l_positions) m.m_feed)

/// A key leaves with its retired stream.
let key_leaves_with_retire (#t: eqtype) (blank: t) (m: memory t) (s k: t)
  : Lemma (ensures find_key k (lane_of blank (step blank m (ARetire s)) s).l_keys == ONone) =
  retire_empties_stream blank m s

/// Every act keeps every other stream's whole lane: its rows, head, keys, checkpoints and positions.
let act_keeps_others (#t: eqtype) (blank: t) (m: memory t) (a: act t) (s': t)
  : Lemma
    (requires s' <> act_stream a)
    (ensures lane_of blank (step blank m a) s' == lane_of blank m s') =
  match a with
  | AAppend s e rows ->
    (match append_at blank m s e rows with
     | Bad _ -> ()
     | Good _ ->
       (match rows with
        | [] -> ()
        | _ -> lane_of_with blank m s' s (land s (lane_of blank m s) m.m_feed m.m_last rows).d_lane))
  | AKeyed s k e rows ->
    (match find_key k (lane_of blank m s).l_keys with
     | OSome _ -> ()
     | ONone ->
       match append_at blank m s e rows with
       | Bad _ -> ()
       | Good (Pair m1 h1) ->
         (match rows with
          | [] -> ()
          | _ ->
            lane_of_with blank m s' s (land s (lane_of blank m s) m.m_feed m.m_last rows).d_lane;
            let l1 = lane_of blank m1 s in
            lane_of_with blank m1 s' s ({ l1 with l_keys = Pair k h1 :: l1.l_keys })))
  | ASave s c ->
    (match save blank m s c with
     | Bad _ -> ()
     | Good _ ->
       let l = lane_of blank m s in
       lane_of_with blank m s' s ({ l with l_cps = insert_cp c l.l_cps }))
  | ACompact s n ->
    (match compact blank m s n with
     | Bad _ -> ()
     | Good _ ->
       let l = lane_of blank m s in
       lane_of_with blank ({ m with m_feed = drop_positions (positions_upto n l.l_positions) m.m_feed }) s' s
         ({ l with
            l_rows = rows_above n l.l_rows;
            l_positions = positions_above n l.l_positions;
            l_cps = cps_from n l.l_cps }))
  | ARetire s ->
    lane_of_drop blank m s' s (drop_positions (all_positions (lane_of blank m s).l_positions) m.m_feed)

/// Every refusal leaves the whole state equal, the position counter included.
let refusal_keeps_state (#t: eqtype) (blank: t) (m: memory t) (a: act t)
  : Lemma (requires refused blank m a) (ensures step blank m a == m) =
  ()

#push-options "--fuel 2"
let rec misplaced_spec (#t: eqtype) (next: int) (rows: list (row t))
  : Lemma
    (ensures (match misplaced next rows with
              | ONone -> placed_prefix next rows == length rows
              | OSome (Pair want got) ->
                placed_prefix next rows < length rows /\
                want == next + placed_prefix next rows /\
                got == seq_at (placed_prefix next rows) rows /\
                want <> got))
    (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest -> if r.r_seq = next then misplaced_spec (next + 1) rest else ()
#pop-options

/// With the head matched, an append whose rows are not each at the next place is refused `Misplaced`, naming the
/// place the first misplaced row should have and the place it names, which differ; the rows before it are at their
/// places; and the state is equal.
let misplaced_refused (#t: eqtype) (blank: t) (m: memory t) (s: t) (expected: head t) (rows: list (row t)) (want got: int)
  : Lemma
    (requires (lane_of blank m s).l_head == expected /\ misplaced (expected.h_seq + 1) rows == OSome (Pair want got))
    (ensures append_at blank m s expected rows == Bad (Misplaced want got) /\
             want <> got /\
             want == expected.h_seq + 1 + placed_prefix (expected.h_seq + 1) rows /\
             got == seq_at (placed_prefix (expected.h_seq + 1) rows) rows /\
             step blank m (AAppend s expected rows) == m) =
  misplaced_spec (expected.h_seq + 1) rows

(* ───────────────────────────────────────────────────────────────────
   The feed: the invariant, and positions over sequences of acts.
   ─────────────────────────────────────────────────────────────────── *)

let ascending_lower (#t: eqtype) (lo lo' hi: int) (xs: list (slot t))
  : Lemma (requires lo' <= lo /\ ascending lo hi xs) (ensures ascending lo' hi xs) =
  match xs with
  | [] -> ()
  | _ :: _ -> ()

let rec ascending_upper (#t: eqtype) (lo hi hi': int) (xs: list (slot t))
  : Lemma (requires hi <= hi' /\ ascending lo hi xs) (ensures ascending lo hi' xs) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest -> ascending_upper x.f_pos hi hi' rest

let rec ascending_append (#t: eqtype) (lo mid hi: int) (xs ys: list (slot t))
  : Lemma (requires lo <= mid /\ ascending lo mid xs /\ ascending mid hi ys /\ mid <= hi)
    (ensures ascending lo hi (append xs ys)) (decreases xs) =
  match xs with
  | [] -> ascending_lower mid lo hi ys
  | x :: rest -> ascending_append x.f_pos mid hi rest ys

/// Every slot of an ascending list lies above its lower bound and at most its upper.
let rec ascending_mem (#t: eqtype) (lo hi: int) (xs: list (slot t)) (x: slot t)
  : Lemma (requires ascending lo hi xs /\ mem x xs) (ensures lo < x.f_pos /\ x.f_pos <= hi) (decreases xs) =
  match xs with
  | [] -> ()
  | y :: rest -> if y = x then () else (ascending_mem y.f_pos hi rest x; ())

let rec new_slots_ascending (#t: eqtype) (s: t) (last: int) (rows: list (row t))
  : Lemma (ensures ascending last (last + length rows) (new_slots s last rows)) (decreases rows) =
  match rows with
  | [] -> ()
  | _ :: rest -> new_slots_ascending s (last + 1) rest

let rec drop_ascending (#t: eqtype) (lo hi: int) (gone: list int) (xs: list (slot t))
  : Lemma (requires ascending lo hi xs) (ensures ascending lo hi (drop_positions gone xs)) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    drop_ascending x.f_pos hi gone rest;
    if mem x.f_pos gone then ascending_lower x.f_pos lo hi (drop_positions gone rest)

/// A slot is in the feed after a drop exactly when it was in it before and its position is not dropped.
let rec drop_mem (#t: eqtype) (gone: list int) (xs: list (slot t)) (x: slot t)
  : Lemma (ensures mem x (drop_positions gone xs) = (mem x xs && not (mem x.f_pos gone))) (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> drop_mem gone rest x

/// The feed and the counter after one act: an append (keyed or not) extends the feed by one slot per row it lands and
/// raises the counter by as many; a compaction or a retire removes slots and keeps the counter; a save, a duplicate
/// and a refusal change neither.
let step_feed (#t: eqtype) (blank: t) (m: memory t) (a: act t)
  : Lemma
    (ensures (let m' = step blank m a in
              (m'.m_feed == m.m_feed /\ m'.m_last == m.m_last) \/
              (exists (s: t) (rows: list (row t)).
                 m'.m_feed == append m.m_feed (new_slots s m.m_last rows) /\ m'.m_last == m.m_last + length rows) \/
              (exists (gone: list int). m'.m_feed == drop_positions gone m.m_feed /\ m'.m_last == m.m_last))) =
  match a with
  | AAppend s e rows ->
    (match append_at blank m s e rows with
     | Bad _ -> ()
     | Good _ -> (if Cons? rows then append_at_head_lands blank m s e rows))
  | AKeyed s k e rows ->
    (match find_key k (lane_of blank m s).l_keys with
     | OSome _ -> ()
     | ONone ->
       match append_at blank m s e rows with
       | Bad _ -> ()
       | Good _ -> (if Cons? rows then append_at_head_lands blank m s e rows))
  | ASave _ _ -> ()
  | ACompact _ _ -> ()
  | ARetire _ -> ()

/// The counter never falls.
let last_monotone (#t: eqtype) (blank: t) (m: memory t) (a: act t)
  : Lemma (ensures m.m_last <= (step blank m a).m_last) =
  step_feed blank m a

/// A slot one act adds lies after the counter as it stood before the act.
let step_fresh_positions (#t: eqtype) (blank: t) (m: memory t) (a: act t) (x: slot t)
  : Lemma
    (requires mem x (step blank m a).m_feed /\ not (mem x m.m_feed))
    (ensures x.f_pos > m.m_last) =
  let m' = step blank m a in
  step_feed blank m a;
  FStar.Classical.or_elim
    #((m'.m_feed == m.m_feed /\ m'.m_last == m.m_last) \/
      (exists (gone: list int). m'.m_feed == drop_positions gone m.m_feed /\ m'.m_last == m.m_last))
    #(exists (s: t) (rows: list (row t)).
        m'.m_feed == append m.m_feed (new_slots s m.m_last rows) /\ m'.m_last == m.m_last + length rows)
    #(fun _ -> x.f_pos > m.m_last)
    (fun _ ->
      FStar.Classical.or_elim
        #(m'.m_feed == m.m_feed /\ m'.m_last == m.m_last)
        #(exists (gone: list int). m'.m_feed == drop_positions gone m.m_feed /\ m'.m_last == m.m_last)
        #(fun _ -> x.f_pos > m.m_last)
        (fun _ -> ())
        (fun _ ->
          FStar.Classical.exists_elim (x.f_pos > m.m_last)
            #(list int) #(fun gone -> m'.m_feed == drop_positions gone m.m_feed /\ m'.m_last == m.m_last) ()
            (fun gone -> drop_mem gone m.m_feed x)))
    (fun _ ->
      FStar.Classical.exists_elim (x.f_pos > m.m_last)
        #t #(fun s -> exists (rows: list (row t)).
                        m'.m_feed == append m.m_feed (new_slots s m.m_last rows) /\ m'.m_last == m.m_last + length rows) ()
        (fun s ->
          FStar.Classical.exists_elim (x.f_pos > m.m_last)
            #(list (row t)) #(fun rows ->
                                m'.m_feed == append m.m_feed (new_slots s m.m_last rows) /\
                                m'.m_last == m.m_last + length rows) ()
            (fun rows ->
              mem_append x m.m_feed (new_slots s m.m_last rows);
              new_slots_ascending s m.m_last rows;
              ascending_mem m.m_last (m.m_last + length rows) (new_slots s m.m_last rows) x)))

/// `wf` holds of the empty state.
let wf_empty (#t: eqtype) (u: unit) : Lemma (ensures wf #t (empty u)) = ()

/// `wf` is kept by every act.
let wf_step (#t: eqtype) (blank: t) (m: memory t) (a: act t)
  : Lemma (requires wf m) (ensures wf (step blank m a)) =
  let m' = step blank m a in
  step_feed blank m a;
  FStar.Classical.or_elim
    #((m'.m_feed == m.m_feed /\ m'.m_last == m.m_last) \/
      (exists (gone: list int). m'.m_feed == drop_positions gone m.m_feed /\ m'.m_last == m.m_last))
    #(exists (s: t) (rows: list (row t)).
        m'.m_feed == append m.m_feed (new_slots s m.m_last rows) /\ m'.m_last == m.m_last + length rows)
    #(fun _ -> wf m')
    (fun _ ->
      FStar.Classical.or_elim
        #(m'.m_feed == m.m_feed /\ m'.m_last == m.m_last)
        #(exists (gone: list int). m'.m_feed == drop_positions gone m.m_feed /\ m'.m_last == m.m_last)
        #(fun _ -> wf m')
        (fun _ -> ())
        (fun _ ->
          FStar.Classical.exists_elim (wf m')
            #(list int) #(fun gone -> m'.m_feed == drop_positions gone m.m_feed /\ m'.m_last == m.m_last) ()
            (fun gone -> drop_ascending 0 m.m_last gone m.m_feed)))
    (fun _ ->
      FStar.Classical.exists_elim (wf m')
        #t #(fun s -> exists (rows: list (row t)).
                        m'.m_feed == append m.m_feed (new_slots s m.m_last rows) /\ m'.m_last == m.m_last + length rows) ()
        (fun s ->
          FStar.Classical.exists_elim (wf m')
            #(list (row t)) #(fun rows ->
                                m'.m_feed == append m.m_feed (new_slots s m.m_last rows) /\
                                m'.m_last == m.m_last + length rows) ()
            (fun rows ->
              new_slots_ascending s m.m_last rows;
              ascending_append 0 m.m_last (m.m_last + length rows) m.m_feed (new_slots s m.m_last rows))))

/// `wf` holds of every state a sequence of acts reaches from one where it holds.
let rec wf_run (#t: eqtype) (blank: t) (m: memory t) (acts: list (act t))
  : Lemma (requires wf m) (ensures wf (run blank m acts)) (decreases acts) =
  match acts with
  | [] -> ()
  | a :: rest -> wf_step blank m a; wf_run blank (step blank m a) rest

/// Positions are never reused, over any sequence of acts, compactions and retires included: on a state where `wf`
/// holds, a slot of any later feed whose position is at or below the counter as it stood is a slot the feed already held. A
/// new row always takes a position after every position ever given out; and within one reachable state no two slots
/// share a position (`wf`: they strictly ascend).
let rec positions_never_reused (#t: eqtype) (blank: t) (m: memory t) (acts: list (act t)) (x: slot t)
  : Lemma
    (requires wf m /\ mem x (run blank m acts).m_feed /\ x.f_pos <= m.m_last)
    (ensures mem x m.m_feed /\ wf (run blank m acts) /\ m.m_last <= (run blank m acts).m_last)
    (decreases acts) =
  wf_run blank m acts;
  match acts with
  | [] -> ()
  | a :: rest ->
    let m1 = step blank m a in
    last_monotone blank m a;
    wf_step blank m a;
    positions_never_reused blank m1 rest x;
    if mem x m.m_feed then () else step_fresh_positions blank m a x

let entries_ascending_lower (#t: eqtype) (lo lo' hi: int) (es: list (entry t))
  : Lemma (requires lo' <= lo /\ entries_ascending lo hi es) (ensures entries_ascending lo' hi es) =
  match es with
  | [] -> ()
  | _ :: _ -> ()

let rec entries_ascending_mem (#t: eqtype) (lo hi: int) (es: list (entry t)) (e: entry t)
  : Lemma (requires entries_ascending lo hi es /\ mem e es) (ensures lo < e.e_pos /\ e.e_pos <= hi) (decreases es) =
  match es with
  | [] -> ()
  | y :: rest -> if y = e then () else entries_ascending_mem y.e_pos hi rest e

/// What a pass through the feed serves: entries at strictly ascending positions after `after`, and at most `left` of
/// them (`serve_entry_held`: each the whole row of a slot the pass crossed).
let rec serve_spec (#t: eqtype) (blank: t) (m: memory t) (lo hi: int) (slots: list (slot t)) (after left: int)
  : Lemma
    (requires ascending lo hi slots)
    (ensures (let es = serve blank m slots after left in
              entries_ascending (imax lo after) hi es /\ length es <= imax left 0))
    (decreases slots) =
  match slots with
  | [] -> ()
  | x :: rest ->
    if left <= 0 then ()
    else if x.f_pos <= after then serve_spec blank m x.f_pos hi rest after left
    else
      match find_row x.f_seq (lane_of blank m x.f_stream).l_rows with
      | OSome _ -> serve_spec blank m x.f_pos hi rest after (left - 1)
      | ONone ->
        serve_spec blank m x.f_pos hi rest after left;
        entries_ascending_lower (imax x.f_pos after) (imax lo after) hi (serve blank m rest after left)

let rec find_row_place (#t: eqtype) (n: int) (rows: list (row t)) (r: row t)
  : Lemma (requires find_row n rows == OSome r) (ensures r.r_seq == n) (decreases rows) =
  match rows with
  | [] -> ()
  | y :: rest -> if y.r_seq = n then () else find_row_place n rest r

/// On a reachable state a feed read answers entries at strictly ascending positions, each after `after` and at most
/// the counter, and at most `count` of them.
let feed_read_ascends (#t: eqtype) (blank: t) (m: memory t) (after count: int)
  : Lemma
    (requires wf m)
    (ensures (let es = feed_read blank m after count in
              entries_ascending after m.m_last es /\ length es <= imax count 0)) =
  if count <= 0 || after >= m.m_last then ()
  else begin
    serve_spec blank m 0 m.m_last m.m_feed after count;
    entries_ascending_lower (imax 0 after) after m.m_last (serve blank m m.m_feed after count)
  end

(* ───────────────────────────────────────────────────────────────────
   The invariant of reachable states: the feed and the lanes agree.
   ─────────────────────────────────────────────────────────────────── *)

let rows_in_lower (#t: eqtype) (lo lo' hi: int) (xs: list (row t))
  : Lemma (requires lo' <= lo /\ rows_in lo hi xs) (ensures rows_in lo' hi xs) =
  match xs with
  | [] -> ()
  | _ :: _ -> ()

let rec rows_in_append (#t: eqtype) (lo mid hi: int) (xs ys: list (row t))
  : Lemma (requires lo <= mid /\ rows_in lo mid xs /\ rows_in mid hi ys /\ mid <= hi)
    (ensures rows_in lo hi (append xs ys)) (decreases xs) =
  match xs with
  | [] -> rows_in_lower mid lo hi ys
  | x :: rest -> rows_in_append x.r_seq mid hi rest ys

let rec rows_in_above (#t: eqtype) (lo hi k: int) (xs: list (row t))
  : Lemma (requires rows_in lo hi xs) (ensures rows_in lo hi (rows_above k xs)) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    rows_in_above x.r_seq hi k rest;
    if x.r_seq > k then () else rows_in_lower x.r_seq lo hi (rows_above k rest)

let rec rows_in_find (#t: eqtype) (lo hi n: int) (rows: list (row t))
  : Lemma (requires rows_in lo hi rows /\ OSome? (find_row n rows)) (ensures lo < n /\ n <= hi) (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest -> if r.r_seq = n then () else rows_in_find r.r_seq hi n rest

let rec paired_append (#t: eqtype) (r1 r2: list (row t)) (p1 p2: list (pair int int))
  : Lemma (requires paired r1 p1 /\ paired r2 p2) (ensures paired (append r1 r2) (append p1 p2)) (decreases r1) =
  match r1 with
  | [] -> ()
  | _ :: rest -> (match p1 with | _ :: qs -> paired_append rest r2 qs p2 | [] -> ())

let rec paired_new (#t: eqtype) (last: int) (rows: list (row t))
  : Lemma (ensures paired rows (new_positions last rows)) (decreases rows) =
  match rows with
  | [] -> ()
  | _ :: rest -> paired_new (last + 1) rest

let rec paired_above (#t: eqtype) (k: int) (rows: list (row t)) (ps: list (pair int int))
  : Lemma (requires paired rows ps) (ensures paired (rows_above k rows) (positions_above k ps)) (decreases rows) =
  match rows with
  | [] -> ()
  | _ :: rest -> (match ps with | _ :: qs -> paired_above k rest qs | [] -> ())

/// A position recorded for a place stands on a row at that place.
let rec paired_find (#t: eqtype) (rows: list (row t)) (ps: list (pair int int)) (n p: int)
  : Lemma (requires paired rows ps /\ mem (Pair n p) ps) (ensures OSome? (find_row n rows)) (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest -> (match ps with | _ :: qs -> if r.r_seq = n then () else paired_find rest qs n p | [] -> ())

/// Rows at distinct places record one position each.
let rec paired_unique (#t: eqtype) (lo hi: int) (rows: list (row t)) (ps: list (pair int int)) (n p q: int)
  : Lemma (requires rows_in lo hi rows /\ paired rows ps /\ mem (Pair n p) ps /\ mem (Pair n q) ps) (ensures p == q)
    (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest ->
    (match ps with
     | Pair n0 _ :: qs ->
       if n0 = n then begin
         (if mem (Pair n p) qs then (paired_find rest qs n p; rows_in_find r.r_seq hi n rest));
         (if mem (Pair n q) qs then (paired_find rest qs n q; rows_in_find r.r_seq hi n rest))
       end
       else paired_unique r.r_seq hi rest qs n p q
     | [] -> ())

/// Rows an append accepts sit at the places after the head, and the head after them is the last one's.
let rec placed_rows (#t: eqtype) (h: head t) (rows: list (row t))
  : Lemma (requires misplaced (h.h_seq + 1) rows == ONone)
    (ensures rows_in h.h_seq (h.h_seq + length rows) rows /\ (last_head h rows).h_seq == h.h_seq + length rows)
    (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest -> placed_rows (head_of_row r) rest

let rec new_slots_mem (#t: eqtype) (s: t) (last: int) (rows: list (row t)) (x: slot t)
  : Lemma (requires mem x (new_slots s last rows))
    (ensures x.f_stream == s /\ mem (Pair x.f_seq x.f_pos) (new_positions last rows)) (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest ->
    if x.f_pos = last + 1 && x.f_stream = s && x.f_seq = r.r_seq then () else new_slots_mem s (last + 1) rest x

let rec new_positions_mem (#t: eqtype) (s: t) (last: int) (rows: list (row t)) (n p: int)
  : Lemma (requires mem (Pair n p) (new_positions last rows))
    (ensures mem ({ f_pos = p; f_stream = s; f_seq = n }) (new_slots s last rows)) (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest -> if n = r.r_seq && p = last + 1 then () else new_positions_mem s (last + 1) rest n p

let rec positions_split (k n p: int) (ps: list (pair int int))
  : Lemma (requires mem (Pair n p) ps)
    (ensures (n <= k ==> mem p (positions_upto k ps)) /\ (n > k ==> mem (Pair n p) (positions_above k ps)))
    (decreases ps) =
  match ps with
  | [] -> ()
  | Pair n0 p0 :: rest -> if n0 = n && p0 = p then () else positions_split k n p rest

let rec positions_above_mem (k n p: int) (ps: list (pair int int))
  : Lemma (requires mem (Pair n p) (positions_above k ps)) (ensures mem (Pair n p) ps /\ n > k) (decreases ps) =
  match ps with
  | [] -> ()
  | Pair n0 p0 :: rest -> if n0 > k && n0 = n && p0 = p then () else positions_above_mem k n p rest

let rec all_positions_mem (n p: int) (ps: list (pair int int))
  : Lemma (requires mem (Pair n p) ps) (ensures mem p (all_positions ps)) (decreases ps) =
  match ps with
  | [] -> ()
  | _ :: rest -> if mem (Pair n p) rest then all_positions_mem n p rest

/// No two slots of an ascending feed share a position.
let rec ascending_unique (#t: eqtype) (lo hi: int) (xs: list (slot t)) (x y: slot t)
  : Lemma (requires ascending lo hi xs /\ mem x xs /\ mem y xs /\ x.f_pos = y.f_pos) (ensures x == y) (decreases xs) =
  match xs with
  | [] -> ()
  | z :: rest ->
    if z = x then (if z = y then () else ascending_mem z.f_pos hi rest y)
    else if z = y then ascending_mem z.f_pos hi rest x
    else ascending_unique z.f_pos hi rest x y

let lane_of_put (#t: eqtype) (blank: t) (m m': memory t) (s: t) (l: lane t)
  : Lemma (requires m'.m_lanes == put_lane s l m.m_lanes)
    (ensures forall (x: t). {:pattern (lane_of blank m' x)}
               lane_of blank m' x == (if x = s then l else lane_of blank m x)) =
  let aux (x: t) : Lemma (lane_of blank m' x == (if x = s then l else lane_of blank m x)) =
    find_lane_drop x s m.m_lanes
  in
  FStar.Classical.forall_intro aux

let lane_of_dropped (#t: eqtype) (blank: t) (m m': memory t) (s: t)
  : Lemma (requires m'.m_lanes == drop_lane s m.m_lanes)
    (ensures forall (x: t). {:pattern (lane_of blank m' x)}
               lane_of blank m' x == (if x = s then empty_lane blank else lane_of blank m x)) =
  let aux (x: t) : Lemma (lane_of blank m' x == (if x = s then empty_lane blank else lane_of blank m x)) =
    find_lane_drop x s m.m_lanes
  in
  FStar.Classical.forall_intro aux

/// The invariant holds of the empty state.
let inv_empty (#t: eqtype) (blank: t) : Lemma (ensures inv blank (empty #t ())) = ()

/// A lane replaced by one with the same head, rows and positions (its keys or checkpoints changed) keeps the
/// invariant.
let inv_reshape (#t: eqtype) (blank: t) (m: memory t) (s: t) (l': lane t)
  : Lemma
    (requires inv blank m /\ l'.l_head == (lane_of blank m s).l_head /\ l'.l_rows == (lane_of blank m s).l_rows /\
              l'.l_positions == (lane_of blank m s).l_positions)
    (ensures inv blank (with_lane m s l')) =
  lane_of_put blank m (with_lane m s l') s l'

/// An append keeps the invariant.
let inv_append (#t: eqtype) (blank: t) (m: memory t) (s: t) (e: head t) (rows: list (row t))
  : Lemma (requires inv blank m) (ensures inv blank (step blank m (AAppend s e rows))) =
  match append_at blank m s e rows with
  | Bad _ -> ()
  | Good _ ->
    match rows with
    | [] -> ()
    | _ ->
      let l = lane_of blank m s in
      assert (l.l_head == e /\ misplaced (e.h_seq + 1) rows == ONone);
      let d = land s l m.m_feed m.m_last rows in
      let m' = step blank m (AAppend s e rows) in
      assert (m' == { m_lanes = put_lane s d.d_lane m.m_lanes; m_feed = d.d_feed; m_last = d.d_last });
      land_spec s l m.m_feed m.m_last rows;
      placed_rows l.l_head rows;
      wf_step blank m (AAppend s e rows);
      lane_of_put blank m m' s d.d_lane;
      rows_in_append 0 l.l_head.h_seq (l.l_head.h_seq + length rows) l.l_rows rows;
      paired_new m.m_last rows;
      paired_append l.l_rows rows l.l_positions (new_positions m.m_last rows);
      assert (lane_ok d.d_lane);
      let fed (x: slot t)
        : Lemma (requires mem x m'.m_feed)
          (ensures mem (Pair x.f_seq x.f_pos) (lane_of blank m' x.f_stream).l_positions) =
        mem_append x m.m_feed (new_slots s m.m_last rows);
        mem_append (Pair x.f_seq x.f_pos) l.l_positions (new_positions m.m_last rows);
        if mem x m.m_feed then () else new_slots_mem s m.m_last rows x
      in
      let held (x: t) (n p: int)
        : Lemma (mem (Pair n p) (lane_of blank m' x).l_positions ==>
                 mem ({ f_pos = p; f_stream = x; f_seq = n }) m'.m_feed) =
        let y = { f_pos = p; f_stream = x; f_seq = n } in
        mem_append y m.m_feed (new_slots s m.m_last rows);
        if x = s then begin
          mem_append (Pair n p) l.l_positions (new_positions m.m_last rows);
          if mem (Pair n p) (new_positions m.m_last rows) then new_positions_mem s m.m_last rows n p
        end
      in
      FStar.Classical.forall_intro (FStar.Classical.move_requires fed);
      FStar.Classical.forall_intro_3 held

/// A compaction keeps the invariant: the slots of the rows it removes leave the feed, and no other.
let inv_compact (#t: eqtype) (blank: t) (m: memory t) (s: t) (k: int)
  : Lemma (requires inv blank m) (ensures inv blank (step blank m (ACompact s k))) =
  match compact blank m s k with
  | Bad _ -> ()
  | Good _ ->
    let l = lane_of blank m s in
    let gone = positions_upto k l.l_positions in
    let l' =
      { l with
          l_rows = rows_above k l.l_rows;
          l_positions = positions_above k l.l_positions;
          l_cps = cps_from k l.l_cps }
    in
    let m' = step blank m (ACompact s k) in
    assert (m' == { m with m_lanes = put_lane s l' m.m_lanes; m_feed = drop_positions gone m.m_feed });
    wf_step blank m (ACompact s k);
    lane_of_put blank m m' s l';
    rows_in_above 0 l.l_head.h_seq k l.l_rows;
    paired_above k l.l_rows l.l_positions;
    assert (lane_ok l');
    let fed (x: slot t)
      : Lemma (requires mem x m'.m_feed)
        (ensures mem (Pair x.f_seq x.f_pos) (lane_of blank m' x.f_stream).l_positions) =
      drop_mem gone m.m_feed x;
      if x.f_stream = s then positions_split k x.f_seq x.f_pos l.l_positions
    in
    let held (x: t) (n p: int)
      : Lemma (mem (Pair n p) (lane_of blank m' x).l_positions ==>
               mem ({ f_pos = p; f_stream = x; f_seq = n }) m'.m_feed) =
      let y = { f_pos = p; f_stream = x; f_seq = n } in
      if mem (Pair n p) (lane_of blank m' x).l_positions then begin
        (if x = s then positions_above_mem k n p l.l_positions);
        drop_mem gone m.m_feed y;
        if mem p gone then begin
          let n0 = upto_place k l.l_positions p in
          ascending_unique 0 m.m_last m.m_feed y ({ f_pos = p; f_stream = s; f_seq = n0 })
        end
      end
    in
    FStar.Classical.forall_intro (FStar.Classical.move_requires fed);
    FStar.Classical.forall_intro_3 held

/// A retire keeps the invariant: its stream's slots leave the feed, and no other.
let inv_retire (#t: eqtype) (blank: t) (m: memory t) (s: t)
  : Lemma (requires inv blank m) (ensures inv blank (step blank m (ARetire s))) =
  let l = lane_of blank m s in
  let gone = all_positions l.l_positions in
  let m' = step blank m (ARetire s) in
  assert (m' == { m with m_lanes = drop_lane s m.m_lanes; m_feed = drop_positions gone m.m_feed });
  wf_step blank m (ARetire s);
  lane_of_dropped blank m m' s;
  let fed (x: slot t)
    : Lemma (requires mem x m'.m_feed)
      (ensures mem (Pair x.f_seq x.f_pos) (lane_of blank m' x.f_stream).l_positions) =
    drop_mem gone m.m_feed x;
    if x.f_stream = s then all_positions_mem x.f_seq x.f_pos l.l_positions
  in
  let held (x: t) (n p: int)
    : Lemma (mem (Pair n p) (lane_of blank m' x).l_positions ==>
             mem ({ f_pos = p; f_stream = x; f_seq = n }) m'.m_feed) =
    let y = { f_pos = p; f_stream = x; f_seq = n } in
    if mem (Pair n p) (lane_of blank m' x).l_positions then begin
      drop_mem gone m.m_feed y;
      if mem p gone then begin
        let n0 = all_place l.l_positions p in
        ascending_unique 0 m.m_last m.m_feed y ({ f_pos = p; f_stream = s; f_seq = n0 })
      end
    end
  in
  FStar.Classical.forall_intro (FStar.Classical.move_requires fed);
  FStar.Classical.forall_intro_3 held

/// Every act keeps the invariant.
let inv_step (#t: eqtype) (blank: t) (m: memory t) (a: act t)
  : Lemma (requires inv blank m) (ensures inv blank (step blank m a)) =
  match a with
  | AAppend s e rows -> inv_append blank m s e rows
  | AKeyed s k e rows ->
    (match find_key k (lane_of blank m s).l_keys with
     | OSome _ -> ()
     | ONone ->
       match append_at blank m s e rows with
       | Bad _ -> ()
       | Good (Pair m1 receipt) ->
         inv_append blank m s e rows;
         (match rows with
          | [] -> ()
          | _ ->
            let l1 = lane_of blank m1 s in
            inv_reshape blank m1 s ({ l1 with l_keys = Pair k receipt :: l1.l_keys })))
  | ASave s c ->
    (match save blank m s c with
     | Bad _ -> ()
     | Good _ ->
       let l = lane_of blank m s in
       inv_reshape blank m s ({ l with l_cps = insert_cp c l.l_cps }))
  | ACompact s k -> inv_compact blank m s k
  | ARetire s -> inv_retire blank m s

/// The invariant holds of every state a sequence of acts reaches from one where it holds: of every reachable state.
let rec inv_run (#t: eqtype) (blank: t) (m: memory t) (acts: list (act t))
  : Lemma (requires inv blank m) (ensures inv blank (run blank m acts)) (decreases acts) =
  match acts with
  | [] -> ()
  | a :: rest -> inv_step blank m a; inv_run blank (step blank m a) rest

/// The invariant read as rows: a slot `(p, s, n)` is in the feed exactly when stream `s` records position `p` for
/// place `n`; such a slot stands on a row the stream holds at place `n`; every row a stream holds has a slot; and no
/// row has two.
let inv_spec (#t: eqtype) (blank: t) (m: memory t) (s: t) (n p q: int)
  : Lemma
    (requires inv blank m)
    (ensures
      (mem ({ f_pos = p; f_stream = s; f_seq = n }) m.m_feed <==> mem (Pair n p) (lane_of blank m s).l_positions) /\
      (mem ({ f_pos = p; f_stream = s; f_seq = n }) m.m_feed ==> OSome? (row_at blank m s n)) /\
      (OSome? (row_at blank m s n) ==> (exists (p': int). mem ({ f_pos = p'; f_stream = s; f_seq = n }) m.m_feed)) /\
      (mem ({ f_pos = p; f_stream = s; f_seq = n }) m.m_feed /\ mem ({ f_pos = q; f_stream = s; f_seq = n }) m.m_feed
       ==> p == q)) =
  let l = lane_of blank m s in
  assert (lane_ok l);
  (if mem (Pair n p) l.l_positions then paired_find l.l_rows l.l_positions n p);
  (if OSome? (row_at blank m s n) then begin
     let p' = pos_of l.l_rows l.l_positions n in
     assert (mem ({ f_pos = p'; f_stream = s; f_seq = n }) m.m_feed)
   end);
  (if mem (Pair n p) l.l_positions && mem (Pair n q) l.l_positions then
     paired_unique 0 l.l_head.h_seq l.l_rows l.l_positions n p q)

/// Every row a stream holds is in the feed as an entry, at the position recorded for it.
let held_row_in_feed (#t: eqtype) (blank: t) (m: memory t) (s: t) (n: int) (r: row t)
  : Lemma (requires inv blank m /\ row_at blank m s n == OSome r)
    (ensures (exists (p: int). in_feed blank m ({ e_pos = p; e_stream = s; e_row = r }))) =
  let l = lane_of blank m s in
  assert (lane_ok l);
  let p = pos_of l.l_rows l.l_positions n in
  find_row_place n l.l_rows r;
  assert (in_feed blank m ({ e_pos = p; e_stream = s; e_row = r }))

(* ───────────────────────────────────────────────────────────────────
   Clause 6: what a feed read serves.
   ─────────────────────────────────────────────────────────────────── *)

/// A slot the feed holds before and after an act stands on the same row: an act changes no row it keeps, and a slot
/// whose row it removes leaves the feed with it.
let slot_row_step (#t: eqtype) (blank: t) (m: memory t) (a: act t) (x: slot t)
  : Lemma (requires inv blank m /\ mem x m.m_feed /\ mem x (step blank m a).m_feed)
    (ensures row_at blank (step blank m a) x.f_stream x.f_seq == row_at blank m x.f_stream x.f_seq) =
  let n = x.f_seq in
  let l0 = lane_of blank m x.f_stream in
  assert (lane_ok l0);
  paired_find l0.l_rows l0.l_positions n x.f_pos;
  let m' = step blank m a in
  match a with
  | AAppend s e rows ->
    (match append_at blank m s e rows with
     | Bad _ -> ()
     | Good _ ->
       (match rows with
        | [] -> ()
        | _ ->
          let l = lane_of blank m s in
          let d = land s l m.m_feed m.m_last rows in
          assert (m' == { m_lanes = put_lane s d.d_lane m.m_lanes; m_feed = d.d_feed; m_last = d.d_last });
          land_spec s l m.m_feed m.m_last rows;
          lane_of_put blank m m' s d.d_lane;
          find_row_append n l.l_rows rows))
  | AKeyed s k e rows ->
    (match find_key k (lane_of blank m s).l_keys with
     | OSome _ -> ()
     | ONone ->
       match append_at blank m s e rows with
       | Bad _ -> ()
       | Good (Pair m1 receipt) ->
         (match rows with
          | [] -> ()
          | _ ->
            let l = lane_of blank m s in
            let d = land s l m.m_feed m.m_last rows in
            assert (m1 == { m_lanes = put_lane s d.d_lane m.m_lanes; m_feed = d.d_feed; m_last = d.d_last });
            land_spec s l m.m_feed m.m_last rows;
            lane_of_put blank m m1 s d.d_lane;
            find_row_append n l.l_rows rows;
            let l1 = lane_of blank m1 s in
            lane_of_put blank m1 m' s ({ l1 with l_keys = Pair k receipt :: l1.l_keys })))
  | ASave s c ->
    (match save blank m s c with
     | Bad _ -> ()
     | Good _ ->
       let l = lane_of blank m s in
       lane_of_put blank m m' s ({ l with l_cps = insert_cp c l.l_cps }))
  | ACompact s k ->
    (match compact blank m s k with
     | Bad _ -> ()
     | Good _ ->
       let l = lane_of blank m s in
       let gone = positions_upto k l.l_positions in
       let l' =
         { l with
             l_rows = rows_above k l.l_rows;
             l_positions = positions_above k l.l_positions;
             l_cps = cps_from k l.l_cps }
       in
       assert (m' == { m with m_lanes = put_lane s l' m.m_lanes; m_feed = drop_positions gone m.m_feed });
       lane_of_put blank m m' s l';
       drop_mem gone m.m_feed x;
       if x.f_stream = s then begin
         positions_split k n x.f_pos l.l_positions;
         rows_above_find n k l.l_rows
       end)
  | ARetire s ->
    let l = lane_of blank m s in
    assert (m' == { m with m_lanes = drop_lane s m.m_lanes; m_feed = drop_positions (all_positions l.l_positions) m.m_feed });
    lane_of_dropped blank m m' s;
    drop_mem (all_positions l.l_positions) m.m_feed x;
    if x.f_stream = s then all_positions_mem n x.f_pos l.l_positions

/// Over any sequence of acts, a slot the feed holds at the start and at the end stands on the same row: a row is
/// never replaced behind a position the feed has given out.
let rec slot_row_run (#t: eqtype) (blank: t) (m: memory t) (acts: list (act t)) (x: slot t)
  : Lemma (requires inv blank m /\ mem x m.m_feed /\ mem x (run blank m acts).m_feed)
    (ensures row_at blank (run blank m acts) x.f_stream x.f_seq == row_at blank m x.f_stream x.f_seq)
    (decreases acts) =
  match acts with
  | [] -> ()
  | a :: rest ->
    let m1 = step blank m a in
    inv_step blank m a;
    last_monotone blank m a;
    ascending_mem 0 m.m_last m.m_feed x;
    positions_never_reused blank m1 rest x;
    slot_row_step blank m a x;
    slot_row_run blank m1 rest x

/// Every entry a pass serves stands on a slot of the pass, and is the whole row its stream holds at that place.
let rec serve_entry_held (#t: eqtype) (blank: t) (m: memory t) (slots: list (slot t)) (after left: int) (e: entry t)
  : Lemma (requires mem e (serve blank m slots after left))
    (ensures mem (slot_of e) slots /\ row_at blank m e.e_stream e.e_row.r_seq == OSome e.e_row) (decreases slots) =
  match slots with
  | [] -> ()
  | x :: rest ->
    if left <= 0 then ()
    else if x.f_pos <= after then serve_entry_held blank m rest after left e
    else
      match find_row x.f_seq (lane_of blank m x.f_stream).l_rows with
      | OSome r ->
        if ({ e_pos = x.f_pos; e_stream = x.f_stream; e_row = r }) = e then
          find_row_place x.f_seq (lane_of blank m x.f_stream).l_rows r
        else serve_entry_held blank m rest after (left - 1) e
      | ONone -> serve_entry_held blank m rest after left e

/// Clause 6. The feed never serves a row behind a position already served: on a reachable state, take any entry a
/// read served; after any sequence of acts, an entry any later read serves at that position or behind it was in the
/// feed already then, as the same entry: the same position, the same stream and the same whole row. A row appended
/// later, even at a place a compaction or a retire emptied, is served only after it.
let feed_never_behind (#t: eqtype) (blank: t) (m: memory t) (after count: int) (e: entry t)
  (acts: list (act t)) (after' count': int) (e': entry t)
  : Lemma
    (requires inv blank m /\ mem e (feed_read blank m after count) /\
              mem e' (feed_read blank (run blank m acts) after' count') /\ e'.e_pos <= e.e_pos)
    (ensures in_feed blank m e') =
  let m' = run blank m acts in
  inv_run blank m acts;
  feed_read_ascends blank m after count;
  entries_ascending_mem after m.m_last (feed_read blank m after count) e;
  serve_entry_held blank m' m'.m_feed after' count' e';
  positions_never_reused blank m acts (slot_of e');
  slot_row_run blank m acts (slot_of e')

let rec serve_complete (#t: eqtype) (blank: t) (m: memory t) (lo hi: int) (slots: list (slot t)) (after left: int)
  (e: entry t)
  : Lemma
    (requires ascending lo hi slots /\ mem (slot_of e) slots /\
              row_at blank m e.e_stream e.e_row.r_seq == OSome e.e_row /\ e.e_pos > after /\
              left >= e.e_pos - imax lo after)
    (ensures mem e (serve blank m slots after left)) (decreases slots) =
  match slots with
  | [] -> ()
  | y :: rest ->
    ascending_mem lo hi slots (slot_of e);
    if y = slot_of e then ()
    else begin
      ascending_mem y.f_pos hi rest (slot_of e);
      if y.f_pos <= after then serve_complete blank m y.f_pos hi rest after left e
      else
        match find_row y.f_seq (lane_of blank m y.f_stream).l_rows with
        | OSome _ -> serve_complete blank m y.f_pos hi rest after (left - 1) e
        | ONone -> serve_complete blank m y.f_pos hi rest after left e
    end

let rec serve_prefix (#t: eqtype) (blank: t) (m: memory t) (slots: list (slot t)) (after l1 l2: int)
  : Lemma (requires l1 <= l2)
    (ensures is_prefix (serve blank m slots after l1) (serve blank m slots after l2)) (decreases slots) =
  match slots with
  | [] -> ()
  | y :: rest ->
    if l1 <= 0 then ()
    else if y.f_pos <= after then serve_prefix blank m rest after l1 l2
    else
      match find_row y.f_seq (lane_of blank m y.f_stream).l_rows with
      | OSome _ -> serve_prefix blank m rest after (l1 - 1) (l2 - 1)
      | ONone -> serve_prefix blank m rest after l1 l2

let rec serve_no_gap (#t: eqtype) (blank: t) (m: memory t) (lo hi: int) (slots: list (slot t)) (after left: int)
  (e e2: entry t)
  : Lemma
    (requires ascending lo hi slots /\ mem (slot_of e) slots /\
              row_at blank m e.e_stream e.e_row.r_seq == OSome e.e_row /\ e.e_pos > after /\
              mem e2 (serve blank m slots after left) /\ e.e_pos <= e2.e_pos)
    (ensures mem e (serve blank m slots after left)) (decreases slots) =
  match slots with
  | [] -> ()
  | y :: rest ->
    if left <= 0 then ()
    else if y = slot_of e then ()
    else begin
      ascending_mem y.f_pos hi rest (slot_of e);
      if y.f_pos <= after then serve_no_gap blank m y.f_pos hi rest after left e e2
      else
        match find_row y.f_seq (lane_of blank m y.f_stream).l_rows with
        | OSome _ -> serve_no_gap blank m y.f_pos hi rest after (left - 1) e e2
        | ONone -> serve_no_gap blank m y.f_pos hi rest after left e e2
    end

/// A read loses nothing: on a reachable state, an entry the feed holds at a position after `after` is served by a
/// read of at least as many entries as there are positions from `after` to it.
let feed_read_complete (#t: eqtype) (blank: t) (m: memory t) (after count: int) (e: entry t)
  : Lemma (requires wf m /\ in_feed blank m e /\ e.e_pos > after /\ count >= e.e_pos - after)
    (ensures mem e (feed_read blank m after count)) =
  ascending_mem 0 m.m_last m.m_feed (slot_of e);
  serve_complete blank m 0 m.m_last m.m_feed after count e

/// A shorter read is a prefix of a longer one from the same position.
let feed_read_prefix (#t: eqtype) (blank: t) (m: memory t) (after c1 c2: int)
  : Lemma (requires c1 <= c2) (ensures is_prefix (feed_read blank m after c1) (feed_read blank m after c2)) =
  if c1 <= 0 || after >= m.m_last then () else serve_prefix blank m m.m_feed after c1 c2

/// A page misses nothing: on a reachable state, a read that serves an entry serves every entry the feed holds between
/// its position `after` and that entry's. So a reader that reads on from the last position it was served misses no
/// row the store still holds (`held_row_in_feed`).
let feed_read_no_gap (#t: eqtype) (blank: t) (m: memory t) (after count: int) (e e2: entry t)
  : Lemma
    (requires wf m /\ in_feed blank m e /\ e.e_pos > after /\ mem e2 (feed_read blank m after count) /\
              e.e_pos <= e2.e_pos)
    (ensures mem e (feed_read blank m after count)) =
  serve_no_gap blank m 0 m.m_last m.m_feed after count e e2

/// A read loses nothing, as rows: on a reachable state every row a stream holds is in the feed at one position, and a
/// read from before that position of at least as many entries as there are positions up to it serves the row whole.
let held_row_served (#t: eqtype) (blank: t) (m: memory t) (s: t) (n: int) (r: row t) (after count: int)
  : Lemma (requires inv blank m /\ row_at blank m s n == OSome r)
    (ensures (exists (p: int).
                in_feed blank m ({ e_pos = p; e_stream = s; e_row = r }) /\
                (p > after /\ count >= p - after ==>
                 mem ({ e_pos = p; e_stream = s; e_row = r }) (feed_read blank m after count)))) =
  let l = lane_of blank m s in
  assert (lane_ok l);
  let p = pos_of l.l_rows l.l_positions n in
  find_row_place n l.l_rows r;
  let e = { e_pos = p; e_stream = s; e_row = r } in
  assert (in_feed blank m e);
  if p > after && count >= p - after then feed_read_complete blank m after count e
