using Microsoft.Data.Sqlite;

namespace AgentClip;

// Per-slot binding history. The table is additive and leaves PRAGMA user_version at 1, so
// 1.0.x and 1.1.0 clients that share the vault keep opening it. Those releases do not record
// bindings; when this release displaces one of their bindings it records it with no start time.
// Rows reference clips with ON DELETE CASCADE, so history follows clip retention in every release.
internal sealed partial class Vault
{
    private const int HistoryPerSlot = 64;

    private static void EnsureSlotHistory(SqliteConnection c)
    {
        if (Number(c, null, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='slot_history'") != 0)
            return;
        using var tx = c.BeginTransaction(deferred: false);
        Exec(c, tx, """
            CREATE TABLE IF NOT EXISTS slot_history(
              h INTEGER PRIMARY KEY AUTOINCREMENT, workspace TEXT NOT NULL, name TEXT NOT NULL,
              k INTEGER NOT NULL, bound INTEGER, unbound INTEGER,
              FOREIGN KEY(workspace,k) REFERENCES clips(workspace,k) ON DELETE CASCADE);
            CREATE INDEX IF NOT EXISTS slot_history_name ON slot_history(workspace,name,h);
            CREATE INDEX IF NOT EXISTS slot_history_clip ON slot_history(workspace,k);
            """);
        tx.Commit();
    }

    // Call inside the write transaction that changes the binding.
    private void RecordBinding(SqliteConnection c, SqliteTransaction tx, string slot, Row? previous, long key, long now)
    {
        CloseBinding(c, tx, slot, previous, now);
        Exec(c, tx, "INSERT INTO slot_history(workspace,name,k,bound) VALUES($w,$n,$k,$now)",
            ("$w", policy.Workspace), ("$n", slot), ("$k", key), ("$now", now));
        Exec(c, tx, """
            DELETE FROM slot_history WHERE h IN (SELECT h FROM slot_history WHERE workspace=$w AND name=$n
              ORDER BY h DESC LIMIT -1 OFFSET $keep)
            """, ("$w", policy.Workspace), ("$n", slot), ("$keep", HistoryPerSlot));
    }

    private void CloseBinding(SqliteConnection c, SqliteTransaction tx, string slot, Row? previous, long now)
    {
        int closed = previous == null ? 0 : Exec(c, tx,
            "UPDATE slot_history SET unbound=$now WHERE workspace=$w AND name=$n AND k=$k AND unbound IS NULL",
            ("$w", policy.Workspace), ("$n", slot), ("$k", previous.Key), ("$now", now));
        // Rows still open for other clips were rebound by an earlier release without a record.
        Exec(c, tx, "UPDATE slot_history SET unbound=$now WHERE workspace=$w AND name=$n AND unbound IS NULL",
            ("$w", policy.Workspace), ("$n", slot), ("$now", now));
        if (previous != null && closed == 0)
            Exec(c, tx, "INSERT INTO slot_history(workspace,name,k,unbound) VALUES($w,$n,$k,$now)",
                ("$w", policy.Workspace), ("$n", slot), ("$k", previous.Key), ("$now", now));
    }

    internal JsonObject SlotHistory(string slot, int limit, string? cursor) => Guard(() => {
        if (limit is < 1 or > 100) throw ClipError.Argument("limit must be between 1 and 100.", "limit");
        slot = Slot(slot);
        string filters = new JsonObject { ["slot_history"] = slot }.ToJsonString();
        long before = CursorKey(cursor, filters);
        using var c = Open();
        using var tx = c.BeginTransaction(deferred: true);
        long? current = null;
        using (var binding = Statement(c, tx, "SELECT k FROM slots WHERE workspace=$w AND name=$n",
            ("$w", policy.Workspace), ("$n", slot)))
            if (binding.ExecuteScalar() is long k) current = k;
        var entries = new List<(Row Row, long History, long? Bound, long? Unbound)>();
        using (var find = Statement(c, tx, $"""
            SELECT {Columns},s.h,s.bound,s.unbound FROM slot_history s
            JOIN clips c ON c.workspace=s.workspace AND c.k=s.k
            WHERE s.workspace=$w AND s.name=$n AND s.h<$before AND (c.unbound_since IS NULL OR c.unbound_since>$cut)
            ORDER BY s.h DESC LIMIT $count
            """, ("$w", policy.Workspace), ("$n", slot), ("$before", before), ("$cut", Cutoff(Now)), ("$count", limit + 1)))
        using (var reader = find.ExecuteReader())
            while (reader.Read())
                entries.Add((ReadRow(reader), reader.GetInt64(13),
                    reader.IsDBNull(14) ? null : reader.GetInt64(14),
                    reader.IsDBNull(15) ? null : reader.GetInt64(15)));
        var items = new JsonArray();
        foreach (var entry in entries.Take(limit))
        {
            var item = ListMeta(entry.Row, Names(c, tx, entry.Row.Key));
            if (entry.Bound is long bound) item["bound_at"] = Iso(bound);
            if (entry.Unbound is long unbound) item["unbound_at"] = Iso(unbound);
            item["current"] = entry.Unbound == null && entry.Row.Key == current;
            items.Add((JsonNode)item);
        }
        var result = new JsonObject { ["ok"] = true, ["slot"] = slot, ["items"] = items };
        if (entries.Count > limit) result["next_cursor"] = Cursor(entries[limit - 1].History, filters);
        tx.Commit();
        return result;
    });
}
