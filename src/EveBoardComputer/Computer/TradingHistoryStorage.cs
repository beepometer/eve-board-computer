using System.Text.Json;
using EveBoardComputer.Services;
using Microsoft.Data.Sqlite;

namespace EveBoardComputer.Computer;

/// <summary>One indexed wallet archive per pilot, shared by the engine and reporting processes.</summary>
internal sealed class TradingHistoryStorage(string path)
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS journal (id INTEGER PRIMARY KEY, at INTEGER NOT NULL,
            context INTEGER, context_kind TEXT, kind TEXT NOT NULL, value TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS journal_date ON journal(at, id);
        CREATE TABLE IF NOT EXISTS fills (id INTEGER PRIMARY KEY, at INTEGER NOT NULL, type INTEGER NOT NULL,
            location INTEGER NOT NULL, personal INTEGER NOT NULL, buy INTEGER NOT NULL, journal INTEGER NOT NULL, value TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS fills_date ON fills(at, id);
        CREATE INDEX IF NOT EXISTS fills_fifo ON fills(type, location, personal, at);
        CREATE INDEX IF NOT EXISTS fills_journal ON fills(journal);
        CREATE INDEX IF NOT EXISTS fills_personal_date ON fills(personal, at);
        CREATE TABLE IF NOT EXISTS basis (id INTEGER PRIMARY KEY, sale INTEGER, order_id INTEGER, value TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS basis_sale ON basis(sale);
        CREATE INDEX IF NOT EXISTS basis_order ON basis(order_id);
        CREATE TABLE IF NOT EXISTS coverage (kind TEXT PRIMARY KEY, value TEXT NOT NULL);
        """;

    internal int MergeJournal(IEnumerable<WalletJournalEntry> entries) => Write(tx => InsertJournal(tx, entries));

    internal List<WalletJournalEntry> Journal(DateTime? from = null, DateTime? until = null)
        => Read(tx => tx is null ? [] : Query<WalletJournalEntry>(tx,
            "SELECT value FROM journal WHERE at >= $from AND at < $until ORDER BY at, id",
            ("$from", from?.Ticks ?? long.MinValue), ("$until", until?.Ticks ?? long.MaxValue)));

    internal void Merge(IEnumerable<WalletTransaction> fills, LedgerSpan? fillSpan, IEnumerable<WalletJournalEntry> journal, LedgerSpan? journalSpan)
        => Write(tx =>
        {
            using var insert = Command(tx, """
                INSERT INTO fills(id, at, type, location, personal, buy, journal, value)
                VALUES($id, $at, $type, $location, $personal, $buy, $journal, $value)
                ON CONFLICT(id) DO NOTHING
                """, ("$id", 0L), ("$at", 0L), ("$type", 0L), ("$location", 0L), ("$personal", false),
                ("$buy", false), ("$journal", 0L), ("$value", ""));
            foreach (var fill in fills)
            {
                insert.Parameters["$id"].Value = fill.Id;
                insert.Parameters["$at"].Value = fill.Date.UtcTicks;
                insert.Parameters["$type"].Value = fill.TypeId;
                insert.Parameters["$location"].Value = fill.LocationId;
                insert.Parameters["$personal"].Value = fill.IsPersonal;
                insert.Parameters["$buy"].Value = fill.IsBuy;
                insert.Parameters["$journal"].Value = fill.JournalRefId;
                insert.Parameters["$value"].Value = JsonSerializer.Serialize(fill);
                insert.ExecuteNonQuery();
            }
            InsertJournal(tx, journal);
            Extend(tx, "fills", fillSpan);
            Extend(tx, "journal", journalSpan);
            return true;
        });

    internal HashSet<long> ExistingFills(IEnumerable<long> ids) => Read(tx =>
    {
        if (tx is null) return [];
        using var command = Command(tx, "SELECT f.id FROM json_each($ids) i JOIN fills f ON f.id = i.value",
            ("$ids", JsonSerializer.Serialize(ids)));
        using var reader = command.ExecuteReader();
        var found = new HashSet<long>();
        while (reader.Read()) found.Add(reader.GetInt64(0));
        return found;
    });

    internal List<LedgerSpan> FillSpans() => Read(tx => tx is null ? [] : Spans(tx, "fills"));

    internal (TradingArchive Archive, List<WalletJournalEntry> Journal) Report(DateTime from, DateTime until)
        => Read(tx =>
        {
            if (tx is null) return (new TradingArchive([], [], [], []), new List<WalletJournalEntry>());
            var spans = Spans(tx, "fills");
            var window = spans.LastOrDefault(span => span.From < until);
            var basisStart = spans.FirstOrDefault(span => span.Until > from && span.From < until)?.From ?? from;
            // Load the period, old FIFO inputs for markets with period sales, and rows linked to period fees.
            var fills = Query<WalletTransaction>(tx, """
                WITH sold AS (
                    SELECT DISTINCT type, location FROM fills
                    WHERE at >= $from AND at < $until AND personal = 1 AND buy = 0
                )
                SELECT value FROM fills WHERE at >= $from AND at < $until
                UNION ALL
                SELECT f.value FROM sold s JOIN fills f ON f.type = s.type AND f.location = s.location AND f.personal = 1
                    WHERE f.at >= $basis_start AND f.at < $from
                """, ("$from", from.Ticks), ("$until", until.Ticks), ("$basis_start", basisStart.Ticks));
            var feeFills = Query<WalletTransaction>(tx, """
                WITH fees AS (
                    SELECT id, context, context_kind FROM journal WHERE at >= $from AND at < $until AND
                        kind IN ('transaction_tax', 'market_security_tax', 'brokers_fee', 'market_provider_tax')
                )
                SELECT f.value FROM fees j JOIN fills f ON f.id = j.context WHERE j.context_kind = 'market_transaction_id'
                UNION
                SELECT f.value FROM fees j JOIN fills f ON f.journal = j.id WHERE j.id > 0
                """, ("$from", from.Ticks), ("$until", until.Ticks));
            var lots = Query<TradingBasisLot>(tx, """
                SELECT b.value FROM fills f JOIN basis b ON b.sale = f.id
                WHERE f.at >= $from AND f.at < $until AND f.personal = 1 AND f.buy = 0
                """, ("$from", from.Ticks), ("$until", until.Ticks));
            var journal = Query<WalletJournalEntry>(tx, "SELECT value FROM journal WHERE at >= $from AND at < $until ORDER BY at, id",
                ("$from", from.Ticks), ("$until", until.Ticks));
            using var oldest = Command(tx, "SELECT at FROM fills WHERE personal = 1 AND at < $until ORDER BY at LIMIT 1",
                ("$until", until.Ticks));
            var first = oldest.ExecuteScalar() is long at ? new DateTime(at, DateTimeKind.Utc) : (DateTime?)null;
            using var anchor = Command(tx, "SELECT 1 FROM fills WHERE at >= $start AND at <= $from LIMIT 1",
                ("$start", window?.From.Ticks ?? long.MaxValue), ("$from", from.Ticks));
            var archive = new TradingArchive(fills.ToDictionary(t => t.Id), spans, Spans(tx, "journal"), lots,
                first, anchor.ExecuteScalar() is not null, feeFills);
            return (archive, journal);
        });

    internal TradingArchive OrderBasis(IEnumerable<CharOrder> orders) => Read<TradingArchive>(tx =>
    {
        if (tx is null) return new([], [], [], []);
        var spans = Spans(tx, "fills");
        if (spans.LastOrDefault() is not { } span) return new([], spans, [], []);
        var sales = orders.Where(o => o.IsBuyOrder != true && !o.IsCorporation).ToArray();
        var markets = JsonSerializer.Serialize(sales.Select(o => new { type = o.TypeId, location = o.LocationId }).Distinct());
        var fills = Query<WalletTransaction>(tx, """
            SELECT f.value FROM json_each($markets) m CROSS JOIN fills f ON
                f.type = json_extract(m.value, '$.type') AND f.location = json_extract(m.value, '$.location') AND f.personal = 1
            WHERE f.at >= $from AND f.at < $until
            """, ("$markets", markets), ("$from", span.From.Ticks), ("$until", span.Until.Ticks));
        var lots = Query<TradingBasisLot>(tx, """
            SELECT b.value FROM json_each($orders) o JOIN basis b ON b.order_id = o.value
            """, ("$orders", JsonSerializer.Serialize(sales.Select(o => o.OrderId))));
        return new(fills.ToDictionary(t => t.Id), spans, [], lots);
    });

    internal void AddBasis(TradingBasisGap gap, TradingBasisLot lot) => Write(tx =>
    {
        var existing = gap.SaleId is { } sale
            ? Query<TradingBasisLot>(tx, "SELECT value FROM basis WHERE sale = $id", ("$id", sale))
            : Query<TradingBasisLot>(tx, "SELECT value FROM basis WHERE order_id = $id", ("$id", gap.OrderId));
        if (existing.Where(gap.Matches).Sum(l => l.Quantity) != gap.RecordedUnits)
            throw new InvalidOperationException("Lot changed. Refresh trading.");
        using var command = Command(tx, "INSERT INTO basis(sale, order_id, value) VALUES($sale, $order, $value)",
            ("$sale", lot.SaleId), ("$order", lot.OrderId), ("$value", JsonSerializer.Serialize(lot)));
        return command.ExecuteNonQuery();
    });

    private static int InsertJournal(SqliteTransaction tx, IEnumerable<WalletJournalEntry> entries)
    {
        using var insert = Command(tx, """
            INSERT INTO journal(id, at, context, context_kind, kind, value)
            VALUES($id, $at, $context, $context_kind, $kind, $value)
            ON CONFLICT(id) DO NOTHING
            """, ("$id", 0L), ("$at", 0L), ("$context", null), ("$context_kind", null), ("$kind", ""), ("$value", ""));
        var added = 0;
        foreach (var entry in entries)
        {
            insert.Parameters["$id"].Value = entry.Id;
            insert.Parameters["$at"].Value = entry.Date.Ticks;
            insert.Parameters["$context"].Value = (object?)entry.ContextId ?? DBNull.Value;
            insert.Parameters["$context_kind"].Value = (object?)entry.ContextIdType ?? DBNull.Value;
            insert.Parameters["$kind"].Value = entry.RefType;
            insert.Parameters["$value"].Value = JsonSerializer.Serialize(entry);
            added += insert.ExecuteNonQuery();
        }
        return added;
    }

    private static List<LedgerSpan> Spans(SqliteTransaction tx, string kind)
    {
        using var command = Command(tx, "SELECT value FROM coverage WHERE kind = $kind", ("$kind", kind));
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<List<LedgerSpan>>(json)! : [];
    }

    private static void Extend(SqliteTransaction tx, string kind, LedgerSpan? span)
    {
        if (span is null) return;
        var spans = Spans(tx, kind);
        var merged = LedgerSpan.Add(spans, span);
        if (merged.SequenceEqual(spans)) return;
        using var command = Command(tx, """
            INSERT INTO coverage(kind, value) VALUES($kind, $value) ON CONFLICT(kind) DO UPDATE SET value = excluded.value
            """, ("$kind", kind), ("$value", JsonSerializer.Serialize(merged)));
        command.ExecuteNonQuery();
    }

    private T Read<T>(Func<SqliteTransaction?, T> read)
    {
        if (!File.Exists(path)) return read(null);
        try
        {
            using var db = Open(SqliteOpenMode.ReadOnly);
            using var tx = db.BeginTransaction(deferred: true);
            // An engine creating its first archive can expose the file before the schema commits.
            using var initialized = Command(tx, "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'coverage'");
            return read(initialized.ExecuteScalar() is null ? null : tx);
        }
        catch (SqliteException ex) { throw new IOException("Could not read wallet history.", ex); }
    }

    private T Write<T>(Func<SqliteTransaction, T> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            using var db = Open(SqliteOpenMode.ReadWriteCreate);
            using var tx = db.BeginTransaction();
            using var schema = Command(tx, Schema);
            schema.ExecuteNonQuery();
            var result = write(tx);
            tx.Commit();
            return result;
        }
        catch (SqliteException ex) { throw new IOException("Could not update wallet history.", ex); }
    }

    private SqliteConnection Open(SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 10
        }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    private static SqliteCommand Command(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static List<T> Query<T>(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(tx, sql, parameters);
        using var reader = command.ExecuteReader();
        var result = new List<T>();
        while (reader.Read())
            result.Add(JsonSerializer.Deserialize<T>(reader.GetString(0))!);
        return result;
    }
}
