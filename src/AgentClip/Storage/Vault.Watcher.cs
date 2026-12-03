using System.Diagnostics;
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
        try
        {
            if (!acquired)
            {
                var state=WatcherStatus();
                throw new ClipError("watcher_running","This Windows logon already has a foreground clipboard watcher.",
                    "Use the existing watcher, or stop it before starting another workspace.",false,
                    new JsonObject { ["workspace"]=state["workspace"]?.DeepClone() });
            }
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
            return new WatcherRegistration(this,mutex,session,nonce);
        }
        catch { mutex.Dispose(); throw; }
    });

    private static bool? Alive(int pid,long birth)
    {
        try { using var process=Process.GetProcessById(pid); return !process.HasExited && process.StartTime.ToUniversalTime().Ticks==birth; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    internal JsonObject WatcherStatus() => Guard(() => {
        using var c=Open();
        using var cmd=Statement(c,null,"SELECT workspace,pid,birth,stopped,captured,skipped,busy,oversize FROM watchers WHERE session=$s",("$s",WatchSession()));
        using var r=cmd.ExecuteReader();
        if (!r.Read()) return new JsonObject { ["state"]="stopped",["running"]=false };
        bool? alive=r.GetBoolean(3) ? false : Alive(r.GetInt32(1),r.GetInt64(2));
        return new JsonObject {
            ["state"]=alive switch { true=>"running",false=>"stopped",null=>"unknown" }, ["running"]=alive,
            ["workspace"]=r.GetString(0),["captured"]=r.GetInt64(4),["skipped"]=r.GetInt64(5),
            ["busy"]=r.GetInt64(6),["oversize"]=r.GetInt64(7)
        };
    });

    internal sealed class WatcherRegistration : IDisposable
    {
        private readonly Vault vault;
        private readonly Mutex claim;
        private readonly string session,nonce;
        private long captured,skipped,busy,oversize;
        private bool disposed;
        internal WatcherRegistration(Vault vault,Mutex claim,string session,string nonce)
        {
            this.vault=vault; this.claim=claim; this.session=session; this.nonce=nonce;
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
                Persist(false);
            }
        }
        private void Persist(bool stopped) => Guard(() => {
            using var c=vault.Open();
            Exec(c,null,"UPDATE watchers SET captured=$c,skipped=$n,busy=$b,oversize=$o,stopped=$stop WHERE session=$s AND nonce=$id",
                ("$c",captured),("$n",skipped),("$b",busy),("$o",oversize),("$stop",stopped),("$s",session),("$id",nonce));
            return true;
        });
        public void Dispose()
        {
            lock (this)
            {
                if (disposed) return;
                disposed=true;
                try { Persist(true); }
                finally { claim.Dispose(); }
            }
        }
    }
}
