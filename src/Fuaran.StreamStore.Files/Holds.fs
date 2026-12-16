// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.StreamStore

open System
open System.Collections.Generic
open System.IO

/// Why a hold on a stream was not had.
[<RequireQualifiedAccess>]
type internal HoldRefusal =
    /// Another live process holds the stream.
    | Elsewhere of detail: string
    /// No exclusive hold can be had, or the one this process had was lost: `reason` says which.
    | Unavailable of reason: string

/// What the file store knows of a stream's file while it holds the stream (DECISIONS.md D13): its head, where its last
/// whole line or frame ends, and the file's length when that was read. Kept on the hold, so it cannot outlive it.
type internal Known = {
    Head: Head
    Whole: int64
    Length: int64
}

/// One stream held by this process: the lock file's exclusive open, and what is known of the stream under it. An act
/// on the stream runs locked on this object, so the acts of every handle in the process on one stream are one at a time.
[<Sealed>]
type internal Holding(stream: FileStream, lockPath: string) =
    member _.Stream = stream
    member _.LockPath = lockPath
    member val Known: Known option = None with get, set

/// The lock files that are the hold (DECISIONS.md D13). Measured on Windows and on Linux; macOS runs the Linux
/// mechanism and is not measured.
module internal Locks =

    /// Paths compared as the file system compares them: ordinally on Linux, ignoring case elsewhere.
    let paths: StringComparer =
        if OperatingSystem.IsLinux() then
            StringComparer.Ordinal
        else
            StringComparer.OrdinalIgnoreCase

    /// Whether an open was refused because another open holds the file: the share-mode refusal on Windows (a sharing
    /// or a lock violation), and `flock`'s `EWOULDBLOCK` elsewhere, which the runtime raises as an `IOException`
    /// carrying the errno: 11 on Linux, 35 on macOS.
    let refusedAsHeld (e: IOException) : bool =
        if OperatingSystem.IsWindows() then
            let code = e.HResult &&& 0xFFFF
            code = 32 || code = 33
        elif OperatingSystem.IsLinux() then
            e.HResult = 11
        else
            e.HResult = 35

    /// The exclusive open that is a hold. On Windows it shares only deletion, so a host may remove the directory under
    /// it, and the system removes the file when the handle closes, a kill included. Elsewhere the runtime takes
    /// `flock(LOCK_EX | LOCK_NB)` for an open that shares nothing.
    let exclusive (path: string) : FileStream =
        if OperatingSystem.IsWindows() then
            new FileStream(
                path,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.Delete,
                1,
                FileOptions.DeleteOnClose
            )
        else
            new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)

    /// Where the file a descriptor opened is named now, on Linux, from the process's own descriptor table:
    /// `Ok(Some path)`, `Ok None` once it has been removed, and `Error` naming the entry where the table cannot be read.
    let namedNow (stream: FileStream) : Result<string option, string> =
        let entry = "/proc/self/fd/" + string (stream.SafeFileHandle.DangerousGetHandle())

        match
            (try
                FileInfo(entry).LinkTarget
             with _ ->
                 null)
        with
        | null -> Error entry
        | target when target.EndsWith(" (deleted)", StringComparison.Ordinal) -> Ok None
        | target -> Ok(Some target)

    /// Remove the lock file a hold opened, wherever it is named now. On Windows the handle's close removes it; on Linux
    /// the store removes the file the descriptor names; on macOS it stays. A removal that fails leaves the file for the
    /// next holder to take.
    let remove (stream: FileStream) : unit =
        if OperatingSystem.IsLinux() then
            match namedNow stream with
            | Ok(Some target) ->
                try
                    File.Delete target
                with
                | :? IOException
                | :? UnauthorizedAccessException -> ()
            | _ -> ()

    /// Whether a hold still guards its stream: its lock file is still named where it was taken, and, on Linux, the
    /// descriptor still names a file. A directory removed or moved under a live hold leaves a hold that guards nothing.
    let intact (holding: Holding) : bool =
        File.Exists holding.LockPath
        && (not (OperatingSystem.IsLinux())
            || (match namedNow holding.Stream with
                | Ok(Some _) -> true
                | _ -> false))

    /// How many times a hold opens again a lock file the last holder was removing as this process opened it.
    [<Literal>]
    let private Reopens = 50

    /// The exclusive open of a lock file, refused as held where another open holds it. A lock file the last holder was
    /// removing as this process opened it is opened again, a bounded number of times: on Windows the open of a file
    /// being deleted on close is refused as access denied; on Linux the open can find, and lock, a file already
    /// removed, which the descriptor table shows.
    let opened (stream: string) (path: string) : Result<FileStream, HoldRefusal> =
        let elsewhere () =
            HoldRefusal.Elsewhere(
                sprintf "the stream '%s' is held by another live process: its lock file %s" stream path
            )

        let rec attempt (left: int) =
            match
                (try
                    Ok(Some(exclusive path))
                 with
                 | :? IOException as e when refusedAsHeld e -> Error(elsewhere ())
                 | :? UnauthorizedAccessException when OperatingSystem.IsWindows() && left > 0 -> Ok None
                 | ex ->
                     Error(HoldRefusal.Unavailable(sprintf "the lock file %s could not be opened: %s" path ex.Message)))
            with
            | Error refusal -> Error refusal
            | Ok None ->
                Threading.Thread.Sleep 1
                attempt (left - 1)
            | Ok(Some handle) when OperatingSystem.IsLinux() ->
                match namedNow handle with
                | Ok(Some _) -> Ok handle
                | Ok None ->
                    handle.Dispose()
                    if left > 0 then attempt (left - 1) else Error(elsewhere ())
                | Error entry ->
                    handle.Dispose()

                    Error(
                        HoldRefusal.Unavailable(
                            sprintf
                                "the stream '%s' cannot be held: the process cannot read its descriptor table at %s"
                                stream
                                entry
                        )
                    )
            | Ok(Some handle) -> Ok handle

        attempt Reopens

/// The streams one process holds, by the full path of each lock file (DECISIONS.md D13). Every handle in a process
/// shares `HoldTable.Process`; a second table stands for a second process, for the suite.
[<Sealed>]
type internal HoldTable(maxHeld: int) =
    let held = Dictionary<string, Holding>(Locks.paths)

    /// The table every file store of this process shares.
    static member val Process = HoldTable(4096)

    /// This process's hold on the stream whose lock file is `lockPath`, taken here if it is not held yet: the directory
    /// made, the lock file opened exclusively, and the hold proved by a second exclusive open from this process, which
    /// must be refused as another process's would be.
    member _.Take(stream: string, directory: string, lockPath: string) : Result<Holding, HoldRefusal> =
        lock held (fun () ->
            match held.TryGetValue lockPath with
            | true, holding -> Ok holding
            | _ when held.Count >= max 1 maxHeld ->
                Error(
                    HoldRefusal.Unavailable(
                        sprintf
                            "the stream '%s' cannot be held: this process holds %d streams, the most it will; release some first"
                            stream
                            held.Count
                    )
                )
            | _ ->
                match
                    (try
                        Directory.CreateDirectory directory |> ignore
                        Ok()
                     with ex ->
                         Error(
                             HoldRefusal.Unavailable(
                                 sprintf "the directory %s could not be made: %s" directory ex.Message
                             )
                         ))
                    |> Result.bind (fun () -> Locks.opened stream lockPath)
                with
                | Error refusal -> Error refusal
                | Ok handle ->
                    let proven =
                        try
                            (Locks.exclusive lockPath).Dispose()
                            false
                        with
                        | :? IOException as e when Locks.refusedAsHeld e -> true
                        | _ -> false

                    if proven then
                        let holding = Holding(handle, lockPath)
                        held[lockPath] <- holding
                        Ok holding
                    else
                        handle.Dispose()

                        Error(
                            HoldRefusal.Unavailable(
                                sprintf
                                    "the stream '%s' cannot be held exclusively: the file system or the runtime gives no exclusive lock at %s"
                                    stream
                                    lockPath
                            )
                        ))

    /// The hold on the stream whose lock file is `lockPath`, if this table has it.
    member _.Find(lockPath: string) : Holding option =
        lock held (fun () ->
            match held.TryGetValue lockPath with
            | true, holding -> Some holding
            | _ -> None)

    /// Whether `holding` is still this table's: a hold given up while an act waited on it is not acted under.
    member _.Live(holding: Holding) : bool =
        lock held (fun () ->
            match held.TryGetValue holding.LockPath with
            | true, current -> obj.ReferenceEquals(current, holding)
            | _ -> false)

    /// Give a hold up: the lock file removed wherever it is named now, and closed.
    member _.GiveUp(holding: Holding) : unit =
        lock held (fun () ->
            match held.TryGetValue holding.LockPath with
            | true, current when obj.ReferenceEquals(current, holding) ->
                held.Remove holding.LockPath |> ignore
                Locks.remove holding.Stream
                holding.Stream.Dispose()
            | _ -> ())

    /// End every hold as a killed process's end would: each lock file closed and none removed by the table, so on
    /// Windows the system removes it with the handle, and on Linux it stays for the next holder.
    member _.Abandon() : unit =
        lock held (fun () ->
            for holding in held.Values do
                holding.Stream.Dispose()

            held.Clear())
