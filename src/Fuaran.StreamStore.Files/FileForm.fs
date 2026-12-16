// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.StreamStore

open System
open System.Globalization
open System.Text

/// The lines of a stream's file (DECISIONS.md D13; STABILITY.md, "The file store's form"). A row is one line: a plain
/// line (64 lowercase hexadecimal digits, a tab and the body) when it carries the row exactly, with its place and its
/// previous link implied by where it stands; a full line (`+`, then the previous link, the hash and the body, escaped and
/// split by tabs) otherwise. A batch of two rows or more is framed by an opening line (`#` and the number of rows) and a
/// closing line (`#`), so a batch a kill cut short is known whole and ignored whole. Every line ends with a line feed.
module internal FileForm =

    /// UTF-8 with no byte-order mark, which raises on bytes that are not UTF-8 and on an unpaired surrogate rather than
    /// answering U+FFFD.
    let utf8 = UTF8Encoding(false, true)

    let private isHexDigit (c: char) =
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')

    /// Whether `text` is 64 lowercase hexadecimal digits: a plain line's hash, and a stream file's stem.
    let isHex64 (text: string) : bool =
        text.Length = 64 && Seq.forall isHexDigit text

    /// A field of a full line: the backslash, the line feed, the carriage return and the tab escaped, nothing else.
    let escape (text: string) : string =
        let out = StringBuilder(text.Length + 8)

        for c in text do
            match c with
            | '\\' -> out.Append "\\\\" |> ignore
            | '\n' -> out.Append "\\n" |> ignore
            | '\r' -> out.Append "\\r" |> ignore
            | '\t' -> out.Append "\\t" |> ignore
            | c -> out.Append c |> ignore

        out.ToString()

    /// A field of a full line read back; an escape the form does not define is an error.
    let unescape (field: string) : Result<string, string> =
        let out = StringBuilder(field.Length)
        let mutable i = 0
        let mutable fault = None

        while fault.IsNone && i < field.Length do
            if field[i] <> '\\' then
                out.Append field[i] |> ignore
                i <- i + 1
            elif i + 1 = field.Length then
                fault <- Some "a full line's field ends in a lone backslash"
            else
                match field[i + 1] with
                | '\\' -> out.Append '\\' |> ignore
                | 'n' -> out.Append '\n' |> ignore
                | 'r' -> out.Append '\r' |> ignore
                | 't' -> out.Append '\t' |> ignore
                | c ->
                    fault <- Some(sprintf "a full line's field holds the escape \\%c, which the form does not define" c)

                i <- i + 2

        match fault with
        | Some why -> Error why
        | None -> Ok(out.ToString())

    /// One line of a stream's file, its line feed taken off.
    [<RequireQualifiedAccess>]
    type Line =
        | Plain of hash: string * body: string
        | Full of prev: string * hash: string * body: string
        | Open of count: int
        | Close

    /// What a line is, or why it is no line of the form.
    let classify (text: string) : Result<Line, string> =
        if text.Length = 0 then
            Error "it is empty"
        else
            match text[0] with
            | '+' ->
                match text.Substring(1).Split '\t' with
                | [| prev; hash; body |] ->
                    match unescape prev, unescape hash, unescape body with
                    | Ok prev, Ok hash, Ok body -> Ok(Line.Full(prev, hash, body))
                    | Error why, _, _
                    | _, Error why, _
                    | _, _, Error why -> Error why
                | fields -> Error(sprintf "a full line holds %d fields split by tabs, not 3" fields.Length)
            | '#' ->
                let count = text.Substring 1

                if count.Length = 0 then
                    Ok Line.Close
                else
                    match Int32.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture) with
                    | true, n when n >= 2 && count[0] <> '0' -> Ok(Line.Open n)
                    | _ -> Error "an opening line is # and a number of rows, 2 or more, in decimal digits"
            | c when isHexDigit c ->
                if text.Length >= 65 && text[64] = '\t' && isHex64 (text.Substring(0, 64)) then
                    Ok(Line.Plain(text.Substring(0, 64), text.Substring 65))
                else
                    Error "a plain line is 64 lowercase hexadecimal digits, a tab and the body"
            | c -> Error(sprintf "it begins with U+%04X, which begins no line of the form" (int c))

    /// Whether `row` is written as a plain line, after a row (or a genesis) whose hash is `prev`: its hash is 64
    /// lowercase hexadecimal digits, its `Prev` is `prev`, and its body holds no line feed. With no `prev` (a first row,
    /// and no genesis given), never.
    let isPlain (prev: string option) (row: Row) : bool =
        match prev with
        | Some prev -> row.Prev = prev && isHex64 row.Hash && not (row.Body.Contains '\n')
        | None -> false

    /// The bytes that append `rows` to a stream standing at `head`: one line each, framed when there are two or more.
    /// `genesis` is the `Prev` a plain first line implies.
    let render (genesis: string option) (head: Head) (rows: Row list) : byte[] =
        let out = StringBuilder()
        let framed = List.length rows >= 2

        if framed then
            out.Append('#').Append((List.length rows).ToString(CultureInfo.InvariantCulture)).Append('\n')
            |> ignore

        rows
        |> List.fold
            (fun prev row ->
                if isPlain prev row then
                    out.Append(row.Hash).Append('\t').Append(row.Body).Append('\n') |> ignore
                else
                    out
                        .Append('+')
                        .Append(escape row.Prev)
                        .Append('\t')
                        .Append(escape row.Hash)
                        .Append('\t')
                        .Append(escape row.Body)
                        .Append('\n')
                    |> ignore

                Some row.Hash)
            (if head.Seq = 0 then genesis else Some head.Hash)
        |> ignore

        if framed then
            out.Append("#\n") |> ignore

        utf8.GetBytes(out.ToString())

    /// A stream's file as read: its rows, and where the last whole line or frame ends. Whatever follows it is the torn
    /// tail of an append a kill cut short: a last line with no line feed, or a frame with no closing line.
    type Parsed = {
        Rows: Row list
        /// The bytes through the end of the last whole line or frame.
        Whole: int64
    }

    /// Read the first `length` bytes of a stream's file, `path` naming it in an error. `genesis` answers the `Prev` of a
    /// plain first line. Any line that is not the torn tail and is not a line of the form, or is out of place, is an
    /// error naming the file and the line; nothing is repaired. With `firstOnly`, reading stops at the first row.
    let parse
        (path: string)
        (genesis: unit -> Result<string, string>)
        (firstOnly: bool)
        (bytes: byte[])
        (length: int)
        : Result<Parsed, string> =
        let rows = ResizeArray<Row>()
        let pending = ResizeArray<Row>()
        let mutable frame: (int * int) option = None // the opening line's number and the rows it names
        let mutable whole = 0
        let mutable position = 0
        let mutable line = 0
        let mutable fault: string option = None

        let damaged (why: string) =
            fault <- Some(sprintf "the stream file %s is damaged at line %d: %s" path line why)

        let lastHash () =
            if pending.Count > 0 then Ok pending[pending.Count - 1].Hash
            elif rows.Count > 0 then Ok rows[rows.Count - 1].Hash
            else genesis ()

        let take (row: Row) =
            match frame with
            | Some(_, count) when pending.Count = count ->
                damaged (sprintf "the frame names %d rows, and a row follows its last" count)
            | Some _ -> pending.Add row
            | None ->
                rows.Add row
                whole <- position

        let finished () =
            fault.IsSome || (firstOnly && rows.Count > 0)

        while not (finished ()) && position < length do
            match Array.IndexOf(bytes, 10uy, position, length - position) with
            | -1 -> position <- length // a last line with no line feed: the torn tail
            | feed ->
                let start = position
                position <- feed + 1
                line <- line + 1
                let seq = rows.Count + pending.Count + 1

                match
                    (try
                        Ok(utf8.GetString(bytes, start, feed - start))
                     with :? DecoderFallbackException ->
                         Error "it is not UTF-8")
                    |> Result.bind classify
                with
                | Error why -> damaged why
                | Ok(Line.Plain(hash, body)) ->
                    match lastHash () with
                    | Error why -> damaged why
                    | Ok prev ->
                        take {
                            Seq = seq
                            Prev = prev
                            Hash = hash
                            Body = body
                        }
                | Ok(Line.Full(prev, hash, body)) ->
                    take {
                        Seq = seq
                        Prev = prev
                        Hash = hash
                        Body = body
                    }
                | Ok(Line.Open count) ->
                    match frame with
                    | Some(opened, _) -> damaged (sprintf "a frame opens inside the frame opened at line %d" opened)
                    | None -> frame <- Some(line, count)
                | Ok Line.Close ->
                    match frame with
                    | None -> damaged "a frame closes where none is open"
                    | Some(opened, count) when pending.Count <> count ->
                        damaged (
                            sprintf
                                "the frame opened at line %d names %d rows, and closes after %d"
                                opened
                                count
                                pending.Count
                        )
                    | Some _ ->
                        rows.AddRange pending
                        pending.Clear()
                        frame <- None
                        whole <- position

        match fault with
        | Some why -> Error why
        | None ->
            Ok {
                Rows = List.ofSeq rows
                Whole = int64 whole
            }
