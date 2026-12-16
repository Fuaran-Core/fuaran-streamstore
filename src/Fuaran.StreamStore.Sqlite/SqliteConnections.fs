// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.StreamStore

open System
open Microsoft.Data.Sqlite

/// How the SQLite store opens its connections (DECISIONS.md D12).
type SqliteSettings = {
    /// How long an act waits for another connection's write lock before it gives up and answers that it could not act
    /// (`AppendRefusal.Unavailable`, or an error). SQLite's own wait is set to it to the millisecond; the provider's
    /// command timeout, which is counted in whole seconds, is set to it rounded up, and is at least one second.
    BusyTimeout: TimeSpan
}

[<RequireQualifiedAccess>]
module SqliteSettings =

    /// A five-second busy timeout: long enough to wait out any other writer's transaction, short enough to report a
    /// writer that is stuck.
    let standard: SqliteSettings = {
        BusyTimeout = TimeSpan.FromSeconds 5.0
    }

/// Connections, the journal mode and contention, as the SQLite store opens and reads them (DECISIONS.md D12). Public, so
/// a host's own SQLite tables beside a store's can be opened the same way.
[<RequireQualifiedAccess>]
module SqliteConnections =

    let private milliseconds (settings: SqliteSettings) : int =
        int (min (max settings.BusyTimeout.TotalMilliseconds 0.0) (float Int32.MaxValue))

    /// `connectionString` with the provider's command timeout set to the busy timeout. Microsoft.Data.Sqlite retries a
    /// statement SQLite reports busy until its command timeout runs out, and that timeout is 30 seconds unless the
    /// connection string says otherwise; left alone, it, not the busy timeout, would decide how long a writer waits.
    let connectionString (settings: SqliteSettings) (connectionString: string) : string =
        let builder = SqliteConnectionStringBuilder connectionString
        builder.DefaultTimeout <- max 1 (int (Math.Ceiling(float (milliseconds settings) / 1000.0)))
        builder.ToString()

    /// Open a connection to a database, setting the two connection-scoped pragmas the store relies on, which last only
    /// as long as the connection: `busy_timeout`, so a connection that finds another's write lock waits for it rather
    /// than failing at once (SQLite's default is to wait not at all), and `synchronous = FULL`, so a transaction is on
    /// the disk before its commit returns (D12). `connectionString` is used as given: pass it through
    /// `SqliteConnections.connectionString` first.
    let openConnection (settings: SqliteSettings) (connectionString: string) : SqliteConnection =
        let connection = new SqliteConnection(connectionString)

        try
            connection.Open()
            use pragma = connection.CreateCommand()
            // A pragma takes no bound parameter. The one value here is an int this module formats, never caller text:
            // every other statement the store runs binds its values.
            pragma.CommandText <- sprintf "PRAGMA busy_timeout = %d; PRAGMA synchronous = FULL;" (milliseconds settings)
            pragma.ExecuteNonQuery() |> ignore
            connection
        with _ ->
            connection.Dispose()
            reraise ()

    /// Put the database in write-ahead-log mode, and answer the mode SQLite adopted. The mode is the file's and
    /// persists, so a store sets it once, when it opens. Under the rollback journal a reader and a writer exclude each
    /// other; under the log they do not, so a read never waits for an append and an append never waits for a read. A
    /// database that cannot take the log (one in memory) keeps its mode, and SQLite says so rather than failing.
    let useWriteAheadLog (connection: SqliteConnection) : string =
        use command = connection.CreateCommand()
        command.CommandText <- "PRAGMA journal_mode = WAL;"
        string (command.ExecuteScalar())

    /// Whether `ex` is SQLite's contention signal: SQLITE_BUSY (5) or SQLITE_LOCKED (6), raised once the busy timeout
    /// has run out with another connection's lock still held. Not a broken database and not a programming error.
    let isContention (ex: SqliteException) : bool =
        ex.SqliteErrorCode = 5 || ex.SqliteErrorCode = 6
