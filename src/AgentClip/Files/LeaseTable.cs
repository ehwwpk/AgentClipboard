using System.Security.Cryptography;
using System.Text.Json;

namespace AgentClip;

internal sealed record ExpiredLease(string Id, string State, string Fence, byte[] Manifest);

internal sealed class LeaseTable(Policy policy, Vault vault)
{
    // Extra hour covers a native writer waiting for an unresponsive owner. The
    // publication pin survives that wait, and its disposal renews the deadline.
    internal static long Deadline => DateTimeOffset.UtcNow.AddHours(25).ToUnixTimeSeconds();
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private const int MaxLeases = 1024, MaxManifest = 160 * 1024;
    private static readonly byte[] Purpose = "AgentClipboard/lease/names/v1"u8.ToArray();

    internal IReadOnlyList<string> Reusable(string clip, string station) => Vault.Guard(() =>
    {
        using var c = vault.Open();
        using var q = Vault.Statement(c, null, """
            SELECT id FROM file_leases WHERE workspace=$w AND clip_id=$clip AND station=$s AND state='ready'
            ORDER BY expires DESC,id LIMIT 2
            """, ("$w", policy.Workspace), ("$clip", clip), ("$s", station));
        using var reader = q.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            if (!Guid.TryParseExact(id, "N", out _)) throw FileManager.Corrupt();
            ids.Add(id);
        }
        return ids;
    });

    internal void Reserve(string id, string fence, string clip, string station, ClipData data, CancellationToken ct)
    {
        Vault.Guard(() =>
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(data.Files.Select(f => f.Name).ToArray(), ClipJson.Default.StringArray);
            byte[] wrapped;
            try { wrapped = ProtectedData.Protect(json, Purpose, DataProtectionScope.CurrentUser); }
            finally { CryptographicOperations.ZeroMemory(json); }
            if (wrapped.Length > MaxManifest) throw LocalFiles.Limit();
            using var c = vault.Open();
            using var tx = c.BeginTransaction(deferred: false);
            ct.ThrowIfCancellationRequested();
            // A deletion that wins the transaction first prevents creating a new
            // lease. A later deletion will observe this committed reservation.
            long exists = Vault.Number(c, tx, """
                SELECT count(*) FROM clips WHERE workspace=$w AND id=$clip
                    AND (unbound_since IS NULL OR unbound_since >= $cutoff)
                """, ("$w", policy.Workspace), ("$clip", clip), ("$cutoff", Cutoff));
            if (exists == 0) throw new ClipError("clip_not_found", "The clip is no longer available in this workspace.",
                "Refresh the slot or choose another clip before staging.");
            using var count = Vault.Statement(c, tx, "SELECT count(*),coalesce(sum(bytes),0) FROM file_leases");
            using (var reader = count.ExecuteReader())
            {
                if (!reader.Read() || reader.GetInt64(0) >= MaxLeases ||
                    data.SnapshotBytes > policy.MaxMaterializationBytes - reader.GetInt64(1))
                    throw new ClipError("quota_exceeded", "The snapshot materialization budget is full.",
                        "Use references, allow existing leases to expire, or increase the launch policy's materialization budget.");
            }
            using var insert = Vault.Statement(c, tx, """
                INSERT INTO file_leases(id,workspace,clip_id,station,bytes,expires,state,fence,manifest)
                VALUES($id,$w,$clip,$s,$bytes,$expires,'preparing',$f,$manifest)
                """, ("$id", id), ("$w", policy.Workspace), ("$clip", clip), ("$s", station),
                ("$bytes", data.SnapshotBytes), ("$expires", Deadline), ("$f", fence), ("$manifest", wrapped));
            insert.ExecuteNonQuery();
            ct.ThrowIfCancellationRequested();
            tx.Commit();
            return true;
        });
    }

    private long Cutoff => DateTimeOffset.UtcNow.AddDays(-policy.HistoryDays).ToUnixTimeMilliseconds();

    internal void Ready(string id, string fence, long expires)
    {
        bool ready = Change("""
            UPDATE file_leases SET state='ready',expires=$e WHERE id=$id AND fence=$f AND state='preparing'
            """, ("$id", id), ("$e", expires), ("$f", fence));
        if (!ready) throw new ClipError("lease_unavailable", "The staging reservation has changed.",
            "Retry staging the snapshot.", true);
    }

    internal bool Renew(string id, string clip, string station, long expires) => Change("""
        UPDATE file_leases SET expires=max(expires,$e),fence=$f
        WHERE id=$id AND workspace=$w AND clip_id=$clip AND station=$s AND state='ready'
            AND EXISTS (SELECT 1 FROM clips WHERE workspace=$w AND id=$clip
              AND (unbound_since IS NULL OR unbound_since >= $cutoff))
        """, ("$id", id), ("$w", policy.Workspace), ("$clip", clip), ("$s", station),
        ("$e", expires), ("$f", Guid.NewGuid().ToString("N")), ("$cutoff", Cutoff));

    internal void ReleasePin(string id, string station) => Change("""
        UPDATE file_leases SET expires=max(expires,$e),state='ready',fence=$f
        WHERE id=$id AND station=$s AND state IN ('ready','cleaning')
        """, ("$id", id), ("$s", station), ("$e", Deadline), ("$f", Guid.NewGuid().ToString("N")));

    internal void Abandon(string id, string fence, bool created)
    {
        try
        {
            if (created) Change("UPDATE file_leases SET expires=0 WHERE id=$id AND fence=$f AND state='preparing'",
                ("$id", id), ("$f", fence));
            else Change("DELETE FROM file_leases WHERE id=$id AND fence=$f AND state='preparing'",
                ("$id", id), ("$f", fence));
        }
        catch (ClipError) { /* Preserve the original error and recover the reservation after expiry. */ }
    }

    internal IReadOnlyList<ExpiredLease> Expired(string station, int limit) => Vault.Guard(() =>
    {
        using var c = vault.Open();
        using var q = Vault.Statement(c, null, """
            SELECT id,state,fence,length(manifest),manifest FROM file_leases
            WHERE station=$s AND expires <= $now ORDER BY expires,id LIMIT $n
            """, ("$s", station), ("$now", Now), ("$n", limit));
        using var reader = q.ExecuteReader();
        var rows = new List<ExpiredLease>();
        while (reader.Read())
        {
            if (reader.GetInt64(3) is < 1 or > MaxManifest) throw FileManager.Corrupt();
            rows.Add(new ExpiredLease(reader.GetString(0), reader.GetString(1), reader.GetString(2), (byte[])reader[4]));
        }
        return rows;
    });

    internal bool Claim(ExpiredLease row, string station, string newFence) => Change("""
        UPDATE file_leases SET state='cleaning',fence=$new,expires=$retry
        WHERE id=$id AND station=$s AND fence=$prev AND state=$state AND expires <= $now
        """, ("$id", row.Id), ("$s", station), ("$prev", row.Fence), ("$new", newFence),
        ("$state", row.State), ("$now", Now), ("$retry", Now + 300));

    internal void Finish(ExpiredLease row, string fence, bool deleted)
    {
        if (deleted) Change("DELETE FROM file_leases WHERE id=$id AND state='cleaning' AND fence=$f",
            ("$id", row.Id), ("$f", fence));
        else Change("""
            UPDATE file_leases SET state=$previous,expires=$retry
            WHERE id=$id AND state='cleaning' AND fence=$f
            """, ("$id", row.Id), ("$previous", row.State), ("$retry", Now + 600), ("$f", fence));
    }

    internal string[] Names(byte[] manifest) => Vault.Guard(() =>
    {
        var clear = ProtectedData.Unprotect(manifest, Purpose, DataProtectionScope.CurrentUser);
        try
        {
            // Use the v1 format's hard limit, so a lower current policy can
            // still reclaim materializations made under an earlier configuration.
            var names = JsonSerializer.Deserialize(clear, ClipJson.Default.StringArray) ?? throw FileManager.Corrupt();
            if (names.Length is 0 or > 64) throw FileManager.Corrupt();
            foreach (var name in names)
            {
                if (name == null) throw FileManager.Corrupt();
                LocalFiles.ValidateName(name);
            }
            return names;
        }
        catch (JsonException) { throw FileManager.Corrupt(); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    });

    private bool Change(string sql, params (string Name, object? Value)[] parameters) => Vault.Guard(() =>
    {
        using var c = vault.Open();
        using var q = Vault.Statement(c, null, sql, parameters);
        return q.ExecuteNonQuery() == 1;
    });
}
