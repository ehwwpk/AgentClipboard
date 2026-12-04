using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace AgentClip;

internal sealed partial class Vault
{
    private sealed record RequestKey(byte[] Token, byte[] Arguments);

    private RequestKey Key(string requestId,string arguments)
    {
        if (requestId.Length is <1 or >128 || requestId.Any(char.IsControl))
            throw ClipError.Argument("request_id must contain 1–128 characters and no control characters.","request_id");
        return new(Mac("request-id",requestId),Mac("arguments",arguments));
    }

    internal JsonObject? Replay(string requestId,string canonicalArguments) => Guard(() => {
        using var c=Open();
        using var tx=c.BeginTransaction(deferred:true);
        var replay=Replay(c,tx,Key(requestId,canonicalArguments),Now);
        tx.Commit();
        return replay;
    });

    private JsonObject? Replay(SqliteConnection c, SqliteTransaction tx, RequestKey key,long now)
    {
        using var cmd=Statement(c,tx,"SELECT args,receipt FROM receipts WHERE workspace=$w AND token=$key AND expires>$now",
            ("$w",policy.Workspace),("$key",key.Token),("$now",now));
        byte[] raw;
        using (var r=cmd.ExecuteReader())
        {
            if (!r.Read()) return null;
            if (!CryptographicOperations.FixedTimeEquals((byte[])r[0],key.Arguments))
                throw new ClipError("request_id_conflict","This request ID was already used with different save arguments.","Retry with the original arguments or choose a new request ID.");
            raw=(byte[])r[1];
        }
        var receipt=JsonNode.Parse(Unwrap(raw))?.AsObject() ?? throw InvalidData();
        receipt["replayed"]=true;
        receipt["available"]=Number(c,tx,"SELECT count(*) FROM clips WHERE workspace=$w AND id=$id AND (unbound_since IS NULL OR unbound_since>$cut)",
            ("$w",policy.Workspace),("$id",receipt["id"]!.GetValue<string>()),("$cut",Cutoff(now)))==1;
        return receipt;
    }

    internal void CheckSlot(string slot, string? guard, string? fromId) => Guard(() => {
        using var connection = Open();
        return Binding(connection, null, slot, guard, fromId, false);
    });

    private Row? Binding(SqliteConnection connection, SqliteTransaction? transaction, string slot,
        string? guard, string? fromId, bool replace)
    {
        using var find = Statement(connection, transaction,
            $"SELECT {Columns} FROM clips c JOIN slots s ON s.k=c.k WHERE s.workspace=$w AND s.name=$slot",
            ("$w",policy.Workspace), ("$slot",slot));
        using var reader = find.ExecuteReader();
        var existing = reader.Read() ? ReadRow(reader) : null;
        if (guard != null ? existing?.Id != guard : !replace && existing != null && existing.Id != fromId)
            throw Conflict(existing?.Id);
        return existing;
    }

    internal JsonObject Save(ClipData? newData,string? fromId,string? slot,string? ifCurrent,string? requestId,
        string canonicalArguments,CancellationToken ct, bool replace = false) => Guard(() => {
        if ((newData==null)==(fromId==null))
            throw ClipError.Argument("Supply one capture or use from_id to alias an existing clip.","from_id");
        if (slot!=null) slot=Slot(slot);
        if (fromId!=null) fromId=Id(fromId);
        if (ifCurrent!=null)
        {
            if (slot==null) throw ClipError.Argument("if_current requires a slot.","if_current");
            ifCurrent=Id(ifCurrent);
        }
        var key=requestId==null ? null : Key(requestId,canonicalArguments);
        ct.ThrowIfCancellationRequested();
        // Check before doing any expensive serialization. The host also checks before clipboard/file access.
        if (key!=null && Replay(requestId!,canonicalArguments) is { } previous) return previous;
        List<Part>? parts=null;
        if (newData!=null)
        {
            if (newData.Kinds.Length==0) throw new ClipError("unsupported_format","No supported representation can be retained.","Copy text, a supported image, HTML or local files.");
            if (newData.NativeBytes>policy.MaxNativeBytes || newData.SnapshotBytes>policy.MaxSnapshotBytes || newData.Files.Count>policy.MaxFiles)
                throw Limit("The clip exceeds a per-item retention limit.");
            if (checked(newData.NativeBytes+newData.SnapshotBytes)>policy.MaxVaultBytes)
                throw Limit("This item alone exceeds the vault's logical byte quota.");
            parts=ProtectParts(newData,ct);
            long needed=parts.Sum(p=>p.Cipher.LongLength)+65536;
            if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(policy.DataDir))!).AvailableFreeSpace<needed)
                throw new ClipError("disk_full","The vault volume has insufficient space for this capture.","Free disk space and retry.");
        }
        using var c=Open();
        using var tx=c.BeginTransaction(deferred:false);
        long now=Now;
        if (key!=null && Replay(c,tx,key,now) is { } winner) { tx.Commit(); return winner; }
        ct.ThrowIfCancellationRequested();
        Expire(c,tx,now);
        // Recheck under the write lock. Another client can rebind a name during capture.
        var existing = slot == null ? null : Binding(c, tx, slot, ifCurrent, fromId, replace);
        Row row;
        if (newData!=null)
        {
            string id="clip_"+Guid.NewGuid().ToString("D");
            int mask=newData.Kinds.Aggregate(0,(bits,kind)=>bits|Mask(kind));
            Exec(c,tx,"""
                INSERT INTO clips(workspace,id,created,unbound_since,mask,native_bytes,snapshot_bytes,width,height,
                  file_count,file_mode,formats,partial,cloud_restricted)
                VALUES($w,$id,$now,$now,$mask,$native,$snapshot,$width,$height,$count,$mode,$formats,$partial,$cloud)
                """,("$w",policy.Workspace),("$id",id),("$now",now),("$mask",mask),("$native",newData.NativeBytes),
                ("$snapshot",newData.SnapshotBytes),("$width",newData.Width),("$height",newData.Height),
                ("$count",newData.Files.Count),("$mode",newData.FileMode),("$formats",JsonSerializer.Serialize(newData.Formats,ClipJson.Default.StringArray)),
                ("$partial",newData.Omitted.Count!=0),("$cloud",newData.CloudRestricted));
            long k=Number(c,tx,"SELECT last_insert_rowid()");
            foreach (var part in parts!)
            {
                ct.ThrowIfCancellationRequested();
                Exec(c,tx,"INSERT INTO parts(k,kind,ordinal,value) VALUES($k,$kind,$i,$value)",("$k",k),
                    ("$kind",part.Kind),("$i",part.Ordinal),("$value",part.Cipher));
            }
            row=new(k,id,now,mask,newData.NativeBytes,newData.SnapshotBytes,newData.Width,newData.Height,
                newData.Files.Count,newData.FileMode,newData.Formats,newData.Omitted.Count!=0,newData.CloudRestricted);
        }
        else row=Find(c,tx,fromId!);
        if (slot!=null && existing?.Key!=row.Key)
        {
            if (Number(c,tx,"SELECT count(*) FROM slots WHERE workspace=$w AND k=$k",("$w",policy.Workspace),("$k",row.Key))>=AliasLimit ||
                (existing==null && Number(c,tx,"SELECT count(*) FROM slots")>=SlotLimit))
                throw Limit("The vault's slot or per-clip alias limit has been reached.");
            Exec(c,tx,"""
                INSERT INTO slots(workspace,name,k) VALUES($w,$slot,$k)
                ON CONFLICT(workspace,name) DO UPDATE SET k=excluded.k
                """,("$w",policy.Workspace),("$slot",slot),("$k",row.Key));
            Exec(c,tx,"UPDATE clips SET unbound_since=NULL WHERE k=$k",("$k",row.Key));
            if (existing!=null) MarkUnbound(c,tx,existing.Key,now);
            RecordBinding(c,tx,slot,existing,row.Key,now);
        }
        Trim(c,tx,row.Key,chargeNewItem:newData!=null);
        var receipt=BaseMeta(row);
        receipt["ok"]=true;
        receipt["state"]="saved";
        if (slot!=null) receipt["slot"]=slot;
        if (existing != null && existing.Key != row.Key) receipt["previous_id"] = existing.Id;
        if (newData!=null)
        {
            if (newData.Source != null) receipt["source"] = newData.Source.DeepClone();
            if (newData.Omitted.Count>0) receipt["omitted"]=JsonSerializer.SerializeToNode(newData.Omitted,ClipJson.Default.ListString);
            if (newData.Transformations.Count>0) receipt["transformations"]=JsonSerializer.SerializeToNode(newData.Transformations,ClipJson.Default.ListString);
        }
        else if (Details(c,tx,row.Key) is { } details)
        {
            foreach (var field in details)
                if (field.Value is JsonArray { Count: >0 }) receipt[field.Key]=field.Value.DeepClone();
            if (policy.RecordSourceApp && details["source"] is JsonObject origin) receipt["source"] = origin.DeepClone();
        }
        if (key!=null)
        {
            if (Number(c,tx,"SELECT count(*) FROM receipts")>=ReceiptLimit)
                throw Limit("The vault's 24-hour retry receipt limit has been reached.");
            Exec(c,tx,"INSERT INTO receipts(workspace,token,args,expires,receipt) VALUES($w,$token,$args,$expiry,$receipt)",
                ("$w",policy.Workspace),("$token",key.Token),("$args",key.Arguments),("$expiry",now+86_400_000),
                ("$receipt",Wrap(JsonSerializer.SerializeToUtf8Bytes(receipt,ClipJson.Default.JsonObject))));
        }
        ct.ThrowIfCancellationRequested();
        tx.Commit();
        return receipt;
    });

    private static ClipError Conflict(string? current)
    {
        var details=new JsonObject();
        if (current!=null) details["current_id"]=current;
        return new ClipError("slot_conflict","The slot does not match the requested binding.","Use current_id as if_current for a guarded change, or use replace:true on a save to overwrite intentionally.",false,details);
    }

    private void Expire(SqliteConnection c,SqliteTransaction tx,long now)
    {
        Exec(c,tx,"DELETE FROM clips WHERE workspace=$w AND unbound_since<=$cut",("$w",policy.Workspace),("$cut",Cutoff(now)));
        Exec(c,tx,"DELETE FROM receipts WHERE expires<=$now",("$now",now));
    }

    private void MarkUnbound(SqliteConnection c,SqliteTransaction tx,long k,long now) =>
        Exec(c,tx,"UPDATE clips SET unbound_since=$now WHERE workspace=$w AND k=$k AND NOT EXISTS(SELECT 1 FROM slots WHERE workspace=$w AND k=$k)",
            ("$now",now),("$w",policy.Workspace),("$k",k));

    private void Trim(SqliteConnection c,SqliteTransaction tx,long keep,bool chargeNewItem)
    {
        long excessCount=Number(c,tx,"SELECT count(*) FROM clips WHERE workspace=$w AND unbound_since IS NOT NULL",("$w",policy.Workspace))-policy.MaxHistoryEntries;
        // Rebinding an immutable ID does not use additional payload space, including after a quota decrease.
        long excessBytes=chargeNewItem ? Number(c,tx,"SELECT coalesce(sum(native_bytes+snapshot_bytes),0) FROM clips")-policy.MaxVaultBytes : 0;
        if (chargeNewItem) excessCount=Math.Max(excessCount,Number(c,tx,"SELECT count(*) FROM clips")-65_536);
        if (excessCount<=0 && excessBytes<=0) return;
        var remove=new List<long>();
        using (var select=Statement(c,tx,"SELECT k,native_bytes+snapshot_bytes FROM clips WHERE workspace=$w AND unbound_since IS NOT NULL AND k!=$keep ORDER BY unbound_since,k",
            ("$w",policy.Workspace),("$keep",keep)))
        using (var reader=select.ExecuteReader())
            while ((excessCount>0 || excessBytes>0) && reader.Read())
            {
                remove.Add(reader.GetInt64(0));
                excessBytes-=reader.GetInt64(1);
                excessCount--;
            }
        if (excessCount>0 || excessBytes>0)
            throw Limit("The capture cannot fit without evicting a named item or another workspace's data.");
        foreach (long k in remove) Exec(c,tx,"DELETE FROM clips WHERE k=$k",("$k",k));
    }

    internal JsonObject Drop(string reference,string? ifCurrent,bool purge = false) => Guard(() => {
        bool byId=IdPrefix(reference);
        if (ifCurrent!=null && byId)
            throw ClipError.Argument("if_current requires a named slot in ref.","if_current");
        if (ifCurrent!=null) ifCurrent=Id(ifCurrent);
        using var c=Open();
        using var tx=c.BeginTransaction(deferred:false);
        long now=Now;
        Expire(c,tx,now);
        var row=Find(c,tx,reference);
        var receipt=new JsonObject { ["ok"]=true,["id"]=row.Id };
        if (byId)
        {
            var names=Names(c,tx,row.Key);
            if (names.Length!=0)
                throw new ClipError("slot_in_use","This clip still has active slot names.","Detach the listed names individually before dropping the immutable clip ID.",false,
                    new JsonObject { ["slots"]=JsonSerializer.SerializeToNode(names,ClipJson.Default.StringArray) });
            Exec(c,tx,"DELETE FROM clips WHERE workspace=$w AND k=$k",("$w",policy.Workspace),("$k",row.Key));
            receipt["state"]="deleted";
        }
        else
        {
            if (ifCurrent!=null && ifCurrent!=row.Id) throw Conflict(row.Id);
            string name=Slot(reference);
            Exec(c,tx,"DELETE FROM slots WHERE workspace=$w AND name=$name",("$w",policy.Workspace),("$name",name));
            CloseBinding(c,tx,name,row,now);
            var remaining = Names(c,tx,row.Key);
            if (purge && remaining.Length == 0)
            {
                Exec(c,tx,"DELETE FROM clips WHERE workspace=$w AND k=$k",("$w",policy.Workspace),("$k",row.Key));
                receipt["state"]="deleted";
            }
            else
            {
                MarkUnbound(c,tx,row.Key,now);
                // Detaching still works after a quota reduction.
                Exec(c,tx,"""
                    DELETE FROM clips WHERE k IN (SELECT k FROM clips WHERE workspace=$w AND unbound_since IS NOT NULL
                    AND k!=$keep ORDER BY unbound_since DESC,k DESC LIMIT -1 OFFSET $n)
                    """,("$w",policy.Workspace),("$keep",row.Key),
                    ("$n",Math.Max(0, policy.MaxHistoryEntries-(remaining.Length==0 ? 1 : 0))));
                receipt["state"]="detached";
            }
            receipt["slot"]=name;
            receipt["remaining_slots"]=JsonSerializer.SerializeToNode(remaining,ClipJson.Default.StringArray);
        }
        using (var leases=Statement(c,tx,"SELECT count(*),max(expires) FROM file_leases WHERE workspace=$w AND clip_id=$id",
            ("$w",policy.Workspace),("$id",row.Id)))
        using (var r=leases.ExecuteReader())
            if (r.Read() && r.GetInt64(0)>0)
                receipt["outstanding_leases"]=new JsonObject { ["count"]=r.GetInt64(0),
                    ["files_valid_until"]=DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(1)).ToString("O") };
        tx.Commit();
        return receipt;
    });
}
