using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentClip;

internal sealed partial class Vault
{
    private static string WatchSession()
    {
        using var identity=WindowsIdentity.GetCurrent();
        using var process=Process.GetCurrentProcess();
        var logon=identity.Groups?.OfType<SecurityIdentifier>().FirstOrDefault(s=>s.Value.StartsWith("S-1-5-5-",StringComparison.Ordinal))?.Value;
        string scope=(logon ?? identity.User?.Value)+"|"+process.SessionId;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)).AsSpan(0,16));
    }

    internal WatcherRegistration StartWatcher(string station) => Guard(() => {
        string session=WatchSession();
        // Existence of this handle is the claim. It has no thread affinity, and process death releases it.
        var mutex=new Mutex(false,@"Local\AgentClipboard.Watcher."+session,out bool acquired);
        WatchFeed? feed=null;
        try
        {
            if (!acquired)
            {
                var state=WatcherStatus();
                // A competing process may just have created the claim and be populating its owner field.
                for (int i=0;i<4 && state["running"]?.GetValue<bool>()!=true;i++)
                { Thread.Sleep(12); state=WatcherStatus(); }
                throw new ClipError("watcher_running","This Windows logon already has a foreground clipboard watcher.",
                    "Use the existing watcher, or stop it before starting another workspace.",false,
                    new JsonObject { ["workspace"]=state["workspace"]?.DeepClone() });
            }
            feed=new WatchFeed(session,policy.Workspace);
            string nonce=Guid.NewGuid().ToString("N");
            using var process=Process.GetCurrentProcess();
            long birth=process.StartTime.ToUniversalTime().Ticks;
            using var c=Open();
            using var tx=c.BeginTransaction(deferred:false);
            // Remove only sessions whose recorded process definitely exited. Keep unknown ones.
            List<string> obsolete=[];
            using (var list=Statement(c,tx,"SELECT session,pid,birth,stopped FROM watchers WHERE session!=$s",("$s",session)))
            using (var r=list.ExecuteReader())
                while (r.Read())
                    if (r.GetBoolean(3) || Alive(r.GetInt32(1),r.GetInt64(2))==false) obsolete.Add(r.GetString(0));
            foreach (string s in obsolete) Exec(c,tx,"DELETE FROM watchers WHERE session=$s",("$s",s));
            if (Number(c,tx,"SELECT count(*) FROM watchers WHERE session!=$s",("$s",session))>=128)
                throw Limit("The watcher session-state limit has been reached.");
            Exec(c,tx,"""
                INSERT INTO watchers VALUES($s,$w,$station,$pid,$birth,$nonce,0,0,0,0,0)
                ON CONFLICT(session) DO UPDATE SET workspace=excluded.workspace,station=excluded.station,
                  pid=excluded.pid,birth=excluded.birth,nonce=excluded.nonce,stopped=0,captured=0,skipped=0,busy=0,oversize=0
                """,("$s",session),("$w",policy.Workspace),("$station",station),("$pid",process.Id),
                ("$birth",birth),("$nonce",nonce));
            tx.Commit();
            return new WatcherRegistration(this,mutex,feed,session,nonce);
        }
        catch { feed?.Dispose(); mutex.Dispose(); throw; }
    });

    private static bool? Alive(int pid,long birth)
    {
        try { using var process=Process.GetProcessById(pid); return !process.HasExited && process.StartTime.ToUniversalTime().Ticks==birth; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    internal JsonObject WatcherStatus() => Guard(() => {
        string session=WatchSession();
        if (WatchFeed.Read(session) is { } live) return live;
        using var c=Open();
        using var cmd=Statement(c,null,"SELECT workspace,captured,skipped,busy,oversize FROM watchers WHERE session=$s",("$s",session));
        using var r=cmd.ExecuteReader();
        if (!r.Read()) return new JsonObject { ["state"]="stopped",["running"]=false };
        return new JsonObject {
            ["state"]="stopped",["running"]=false,["workspace"]=r.GetString(0),
            ["captured"]=r.GetInt64(1),["skipped"]=r.GetInt64(2),["busy"]=r.GetInt64(3),["oversize"]=r.GetInt64(4)
        };
    });

    // A session can use several private vault roots. Publish the live owner and counters without
    // disclosing paths or copying payloads across those vaults. Windows releases the map on exit.
    internal sealed class WatchFeed : IDisposable
    {
        private readonly MemoryMappedFile map;
        private readonly MemoryMappedViewAccessor view;
        private static string Name(string session)=>@"Local\AgentClipboard.Watcher.Info."+session;
        internal WatchFeed(string session,string workspace)
        {
            map=MemoryMappedFile.CreateOrOpen(Name(session),128);
            try { view=map.CreateViewAccessor(); }
            catch { map.Dispose(); throw; }
            var name=Encoding.ASCII.GetBytes(workspace);
            view.Write(0,0);
            Totals(0,0,0,0);
            view.WriteArray(48,name,0,name.Length);
            view.Write(0,name.Length);
        }
        internal void Totals(long captured,long skipped,long busy,long oversize)
        { view.Write(8,captured); view.Write(16,skipped); view.Write(24,busy); view.Write(32,oversize); }
        internal static JsonObject? Read(string session)
        {
            try
            {
                using var map=MemoryMappedFile.OpenExisting(Name(session),MemoryMappedFileRights.Read);
                using var view=map.CreateViewAccessor(0,128,MemoryMappedFileAccess.Read);
                int length=view.ReadInt32(0);
                if (length is <1 or >64) return null;
                var bytes=new byte[length]; view.ReadArray(48,bytes,0,length);
                return new JsonObject { ["state"]="running",["running"]=true,["workspace"]=Encoding.ASCII.GetString(bytes),
                    ["captured"]=view.ReadInt64(8),["skipped"]=view.ReadInt64(16),["busy"]=view.ReadInt64(24),["oversize"]=view.ReadInt64(32) };
            }
            catch (FileNotFoundException) { return null; }
        }
        public void Dispose() { view.Write(0,0); view.Dispose(); map.Dispose(); }
    }

    internal sealed class WatcherRegistration : IDisposable
    {
        private readonly Vault vault;
        private readonly Mutex claim;
        private readonly WatchFeed feed;
        private readonly string session,nonce;
        private long captured,skipped,busy,oversize;
        private bool disposed;
        internal WatcherRegistration(Vault vault,Mutex claim,WatchFeed feed,string session,string nonce)
        {
            this.vault=vault; this.claim=claim; this.feed=feed; this.session=session; this.nonce=nonce;
        }

        internal void Record(string outcome)
        {
            lock (this)
            {
                if (disposed) return;
                if (outcome=="captured") captured++;
                else
                {
                    skipped++;
                    if (outcome.Contains("busy",StringComparison.OrdinalIgnoreCase)) busy++;
                    if (outcome.Contains("limit",StringComparison.OrdinalIgnoreCase) ||
                        outcome.Contains("size",StringComparison.OrdinalIgnoreCase) ||
                        outcome.Contains("large",StringComparison.OrdinalIgnoreCase) || outcome=="quota_exceeded") oversize++;
                }
                feed.Totals(captured,skipped,busy,oversize);
                TryPersist(false);
            }
        }
        private void Persist(bool stopped) => Guard(() => {
            using var c=vault.Open();
            Exec(c,null,"UPDATE watchers SET captured=$c,skipped=$n,busy=$b,oversize=$o,stopped=$stop WHERE session=$s AND nonce=$id",
                ("$c",captured),("$n",skipped),("$b",busy),("$o",oversize),("$stop",stopped),("$s",session),("$id",nonce));
            return true;
        });
        private void TryPersist(bool stopped)
        {
            try { Persist(stopped); }
            catch (ClipError e) when (e.Code is "storage_busy" or "disk_full")
            { /* The live counters remain readable. A later observation flushes all four totals. */ }
        }
        public void Dispose()
        {
            lock (this)
            {
                if (disposed) return;
                disposed=true;
                try { TryPersist(true); }
                finally { feed.Dispose(); claim.Dispose(); }
            }
        }
    }
}
