using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgentClip;

// Install SQLite's documented per-connection extension only inside this test executable.
// No environment switch, fault injection or trace callback is present in the release.
internal static unsafe class Faults
{
    private const string Lib="e_sqlite3";
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)]
    private static extern int sqlite3_auto_extension(delegate* unmanaged[Cdecl]<nint,nint,nint,int> callback);
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)]
    private static extern void sqlite3_reset_auto_extension();
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)]
    private static extern int sqlite3_exec(nint db,[MarshalAs(UnmanagedType.LPUTF8Str)] string sql,nint callback,nint arg,nint err);
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)]
    private static extern int sqlite3_trace_v2(nint db,uint flags,delegate* unmanaged[Cdecl]<uint,nint,nint,nint,int> callback,nint context);
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)] private static extern nint sqlite3_sql(nint stmt);
    private static bool full;
    private static string? prefix;
    private static Action? action;

    internal static void LimitPages() { full=true; Install(); }
    internal static void Trace(string statement,Action callback)
    { prefix=statement; action=callback; Install(); }
    private static void Install()
    {
        if (sqlite3_auto_extension(&OnOpen)!=0) throw new Exception("Could not configure SQLite test extension");
    }
    internal static void Reset() { sqlite3_reset_auto_extension(); full=false; prefix=null; action=null; }

    [UnmanagedCallersOnly(CallConvs=[typeof(CallConvCdecl)])]
    private static int OnOpen(nint db,nint unusedError,nint unusedApi)
    {
        if (full) return sqlite3_exec(db,"PRAGMA max_page_count=1",0,0,0);
        return sqlite3_trace_v2(db,1,&OnStatement,0);
    }
    [UnmanagedCallersOnly(CallConvs=[typeof(CallConvCdecl)])]
    private static int OnStatement(uint eventType,nint context,nint stmt,nint unused)
    {
        if (eventType==1 && prefix!=null && Marshal.PtrToStringUTF8(sqlite3_sql(stmt))?.TrimStart().StartsWith(prefix,StringComparison.OrdinalIgnoreCase)==true)
        {
            prefix=null;
            action?.Invoke();
        }
        return 0;
    }
}

internal static class StorageChecks
{
    private static readonly List<string> Results=[];
    private const string Fixture="AgentClip-rollback-journal-fixture-4badb042-475c-4436-a6a1-ad871219c279";
    private static void Check(string name,bool condition)
    { if (!condition) throw new Exception(name); Results.Add(name); }
    private static JsonObject Save(Vault v,string text,string? name=null,string? request=null,CancellationToken ct=default) =>
        v.Save(new ClipData {Text=text},null,name,null,request,request==null ? "" : text,ct);
    private static bool Error(Action call,string code)
    {
        try { call(); return false; }
        catch (ClipError e) { return e.Code==code; }
    }
    private static Policy Project(string path,string workspace="main") => new() {DataDir=path,Workspace=workspace};

    private static void Child(string folder,string mode)
    {
        var policy=Project(folder);
        var marker=Path.Combine(Directory.GetParent(folder)!.FullName,"pause-"+mode);
        string sql=mode=="migration" ? "PRAGMA user_version=1" : "INSERT INTO receipts";
        Faults.Trace(sql,() => { File.WriteAllText(marker,"ready"); Thread.Sleep(Timeout.Infinite); });
        var v=new Vault(policy);
        if (mode=="write") Save(v,Fixture,"interrupted","interrupted-request");
        throw new Exception("The child did not reach its requested SQLite statement");
    }

    private static void Interrupt(string folder,string mode,Action paused)
    {
        var start=new ProcessStartInfo(Environment.ProcessPath!) {UseShellExecute=false,CreateNoWindow=true};
        if (string.Equals(Path.GetFileNameWithoutExtension(start.FileName),"dotnet",StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(StorageChecks).Assembly.Location);
        foreach (var arg in new[] {"child",folder,mode}) start.ArgumentList.Add(arg);
        string marker=Path.Combine(Directory.GetParent(folder)!.FullName,"pause-"+mode);
        using var process=Process.Start(start) ?? throw new Exception("Child launch failed");
        try
        {
            var timeout=Stopwatch.StartNew();
            while (!File.Exists(marker) && timeout.Elapsed<TimeSpan.FromSeconds(15) && !process.HasExited)
                Thread.Sleep(15);
            if (!File.Exists(marker)) throw new Exception("Timed out waiting for the SQLite fault location");
            paused();
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            process.WaitForExit(5000);
        }
    }

    internal static int Main(string[] args)
    {
        if (args is ["child",string childFolder,string mode]) { Child(childFolder,mode); return 1; }
        var scratch=Directory.CreateTempSubdirectory("AgentClipboard private faults ");
        var folder=Path.Combine(scratch.FullName,"vault");
        bool success=false;
        try
        {
            Interrupt(folder,"migration",()=>{});
            var v=new Vault(Project(folder));
            using (var c=v.Open())
                Check("restart recovers interrupted migration",Vault.Number(c,null,"PRAGMA user_version")==1 && Vault.Number(c,null,"SELECT count(*) FROM clips")==0);
            string original=(string)Save(v,"existing","original")["id"]!;
            Interrupt(folder,"write",() => {
                byte[] utf8=Encoding.UTF8.GetBytes(Fixture),wide=Encoding.Unicode.GetBytes(Fixture);
                // Windows locks byte ranges in the shared-memory WAL index. Payload pages live in the DB and WAL.
                var files=Directory.GetFiles(folder,"vault.sqlite3*").Where(f=>!f.EndsWith("-shm",StringComparison.Ordinal)).ToArray();
                bool privateJournal=files.Any(f=>f.EndsWith("-wal",StringComparison.Ordinal)) && files.All(f=>{
                    using var stream=new FileStream(f,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                    var bytes=new byte[stream.Length];
                    stream.ReadExactly(bytes);
                    return bytes.AsSpan().IndexOf(utf8)<0 && bytes.AsSpan().IndexOf(wide)<0;
                });
                Check("live SQLite WAL and database exclude pending sentinel",privateJournal);
            });
            v=new Vault(Project(folder));
            Check("interrupted save preserves previous binding",(string?)v.Metadata("original")["id"]==original);
            Check("interrupted new binding rolls back",Error(()=>v.Metadata("interrupted"),"clip_not_found"));
            Check("interrupted retry receipt rolls back",v.Replay("interrupted-request",Fixture)==null);
            using (var ct=new CancellationTokenSource())
            {
                Faults.Trace("INSERT INTO receipts",ct.Cancel);
                bool cancelled=false;
                try { Save(v,"cancel fixture","cancelled","cancel-request",ct.Token); }
                catch (OperationCanceledException) { cancelled=true; }
                finally { Faults.Reset(); }
                Check("cancellation just before commit rolls back slot and receipt",cancelled && Error(()=>v.Metadata("cancelled"),"clip_not_found") &&
                    v.Replay("cancel-request","cancel fixture")==null);
            }
            Faults.LimitPages();
            try { Check("SQLite disk-full at insertion is accurately classified",Error(()=>Save(v,new string('x',1_000_000),"large"),"disk_full")); }
            finally { Faults.Reset(); }
            Check("disk-full rolls back partial clip",Error(()=>v.Metadata("large"),"clip_not_found") && (string?)v.Metadata("original")["id"]==original);
            var registration=v.StartWatcher("storage-test-station");
            var other=new Vault(Project(folder,"other"));
            try
            {
                Check("second workspace cannot claim live watcher",Error(()=>other.StartWatcher("storage-test-station"),"watcher_running"));
                Task.Run(()=>{ registration.Record("captured"); registration.Record("clipboard_busy"); registration.Record("payload_limit"); }).GetAwaiter().GetResult();
                var state=other.WatcherStatus();
                Check("watcher owner and bounded counters cross process threads",(string?)state["workspace"]=="main" &&
                    (long?)state["captured"]==1 && (long?)state["skipped"]==2 && (long?)state["busy"]==1 && (long?)state["oversize"]==1);
                var separate=new Vault(Project(Path.Combine(scratch.FullName,"another vault"),"third"));
                Check("independent private vault identifies the active watcher owner",
                    (string?)separate.WatcherStatus()["workspace"]=="main" &&
                    Error(()=>separate.StartWatcher("other-station"),"watcher_running"));
                using var locked=v.Open();
                using var tx=locked.BeginTransaction(deferred:false);
                registration.Record("storage_busy");
                Check("transient database contention preserves watcher and live counters",
                    (long?)separate.WatcherStatus()["skipped"]==3 && (bool?)separate.WatcherStatus()["running"]==true);
            }
            finally { Task.Run(registration.Dispose).GetAwaiter().GetResult(); }
            using (other.StartWatcher("storage-test-station"))
                Check("cross-thread disposal permits a new watcher",(string?)other.WatcherStatus()["workspace"]=="other");
            Check("watcher stops without process-lifetime handle leak",(bool?)other.WatcherStatus()["running"]==false);
            success=true;
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e.GetType().Name+": "+e.Message); return 1; }
        finally
        {
            string output=JsonSerializer.Serialize(new {tier="private storage fault injection",status=success?"passed":"failed",passed=Results.Count,cases=Results},
                new JsonSerializerOptions {WriteIndented=true});
            if (args is ["--evidence",string target]) File.WriteAllText(target,output+"\n");
            Console.WriteLine(output);
            // Only the directory created by this process, directly inside the system temp directory.
            if (string.Equals(scratch.Parent?.FullName.TrimEnd('\\'),Path.GetTempPath().TrimEnd('\\'),StringComparison.OrdinalIgnoreCase) &&
                scratch.Name.StartsWith("AgentClipboard private faults ",StringComparison.Ordinal) &&
                (scratch.Attributes&FileAttributes.ReparsePoint)==0)
                scratch.Delete(true);
        }
    }
}
