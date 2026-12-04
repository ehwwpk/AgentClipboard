using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentClip;

internal sealed record Reply(JsonObject Data, byte[]? Image = null);
internal sealed class ClipService(Policy policy) : IDisposable
{
    private readonly Lazy<Vault> vault = new(() => new Vault(policy));
    private readonly Lazy<NativeClipboard> native = new(() => new NativeClipboard(policy));
    private FileManager Files => new(policy, vault.Value, native.Value);
    private readonly SemaphoreSlim payloadGate = new(1);
    private readonly ApprovalSession approvals = new();
    private int activeCalls;
    public void Dispose()
    {
        if (native.IsValueCreated) native.Value.Dispose();
    }

    public async Task<Reply> Call(string name, JsonObject input, CancellationToken ct, bool lite = false)
    {
        if (Interlocked.Increment(ref activeCalls) > 24)
        {
            Interlocked.Decrement(ref activeCalls);
            return new(Busy().ToJson());
        }
        bool entered = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var a = new Arguments(input);
            if (lite)
            {
                switch (name)
                {
                    case "clip_save":
                        a.Only("slot");
                        a.Required("slot",64);
                        input["replace"] = true;
                        break;
                    case "clip_stage": a.Only("ref"); break;
                    case "clip_list": a.Only("cursor"); break;
                    default: throw ClipError.Argument("The lite profile offers clip_save, clip_stage and clip_list.", "name");
                }
            }
            if (name is "clip_save" or "clip_stage" or "clip_deliver" ||
                name == "clip_read" && a.String("view") is "text" or "files" or "thumbnail" ||
                name == "clip_list" && a.Has("query"))
            {
                if (!await payloadGate.WaitAsync(6000, ct)) throw Busy();
                entered = true;
            }
            return name switch
            {
                "clip_save" => new(await Save(a, ct)),
                "clip_stage" => new(await Stage(a, ct)),
                "clip_deliver" => new(Deliver(a, ct)),
                "clip_read" => Read(a),
                "clip_list" => new(List(a)),
                "clip_drop" => new(Drop(a)),
                "clip_status" => new(Status(a)),
                _ => throw ClipError.Argument("Unknown tool name. Select a tool returned by tools/list.", "name")
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { return new(Translate(e).ToJson()); }
        finally
        {
            if (entered) payloadGate.Release();
            Interlocked.Decrement(ref activeCalls);
        }
    }

    internal static ClipError Translate(Exception e) => e switch
    {
        ClipError domain => domain,
        SqliteException { SqliteErrorCode: 5 or 6 } => new("storage_busy","Another process is writing to the vault.",
            "Retry the operation with the same request ID.",true),
        SqliteException { SqliteErrorCode: 13 } => new("disk_full","The storage volume is full.","Free disk space and retry.",true),
        SqliteException { SqliteErrorCode: 11 or 26 } => new("storage_corrupt","SQLite could not read the vault.",
            "Keep the vault intact and recover it from a known-good copy."),
        UnauthorizedAccessException => new("access_denied","Access to local storage was denied.",
            "Check the vault or import root permissions for this Windows account."),
        CryptographicException => new("key_unavailable","Windows could not unlock protected data.",
            "Open the vault in the Windows profile that created it."),
        JsonException or ArgumentException or FormatException => ClipError.Argument("The arguments or versioned configuration could not be read."),
        IOException => new("storage_io","The operation encountered a local I/O failure.",
            "Check permissions, free space and source availability before retrying.",true),
        _ => new("internal_error","The operation could not complete.","Run doctor and check the release verification guide.")
    };

    private static ClipError Busy() => new("server_busy","The local work queue is full.",
        "Let the current operation finish and retry.",true);
    private async Task<JsonObject> Save(Arguments a, CancellationToken ct)
    {
        a.Only("slot","text","image_path","files","from_id","after_sequence","wait_ms","expect_kind",
            "require_all_supported","file_mode","if_current","replace","request_id","approve_as");
        var sources = ToolCatalog.SaveSources.Where(a.Has).ToArray();
        if (sources.Length > 1) throw ClipError.Argument($"{sources[1]} cannot be combined with {sources[0]}. Supply one source.", sources[1]);
        if (sources.Length != 0) a.Without($"requires a clipboard capture and cannot be used with {sources[0]}", "after_sequence","wait_ms","expect_kind","require_all_supported");
        if (!a.Has("after_sequence")) a.Without("requires after_sequence", "wait_ms");
        if (sources.Length != 0 && !a.Has("files")) a.Without("requires files or a clipboard file drop", "file_mode");
        string? approveAs = a.String("approve_as",64) is string alias ? Names.Slot(alias,"approve_as") : null;
        if (!a.Has("files") && !a.Has("image_path")) a.Without("requires explicit files or image_path","approve_as");
        string? slot = a.String("slot",64) is string label ? Names.Slot(label) : null;
        string? current = a.String("if_current",41) is string guard ? Names.Id(guard, "if_current") : null;
        if (slot == null) a.Without("requires slot", "if_current");
        bool replace = a.Bool("replace");
        if (replace && slot == null) throw ClipError.Argument("replace:true requires slot.", "replace");
        if (replace && current != null) throw ClipError.Argument("Use either replace:true or if_current.", "replace");
        string? from = a.String("from_id",41) is string id ? Names.Id(id, "from_id") : null;
        string? request = a.String("request_id",128);
        if (request is { Length: 0 } || request?.Any(char.IsControl) == true)
            throw ClipError.Argument("request_id must be nonempty and contain no control characters.", "request_id");
        string canonical = request == null ? "" : a.Canonical();
        async Task<JsonObject> Execute()
        {
            if (request != null && vault.Value.Replay(request, canonical) is { } replay) return replay;
            if (slot != null && !replace) vault.Value.CheckSlot(slot, current, from);
            ClipData? data = null;
            using var folders = FolderScope("import");
            var fileMode = a.Choice("file_mode","reference","snapshot") ?? "reference";
            if (sources.Length == 0)
            {
                data = await native.Value.CaptureAsync(a.String("after_sequence"), a.Int("wait_ms",750,0,5000),
                    a.Choice("expect_kind","text","html","image","files"),a.Bool("require_all_supported"),ct);
                if (data.Files.Count > 0)
                {
                    data.Files = Files.PrepareFiles(data.Files.Select(f => f.Path!), fileMode, false, ct,folders);
                    data.FileMode = fileMode;
                }
                else if (a.Has("file_mode")) throw ClipError.Argument("file_mode requires a clipboard file drop.", "file_mode");
            }
            else if (a.Has("text"))
            {
                string raw = a.Required("text",Policy.MaxTextInput);
                int count;
                try { count = new UTF8Encoding(false,true).GetByteCount(raw); }
                catch (EncoderFallbackException) { throw ClipError.Argument("text contains an invalid Unicode scalar.", "text"); }
                if (raw.Contains('\0') || count > Policy.MaxTextInput)
                    throw ClipError.Argument("text must be valid Unicode without NUL and at most 1 MiB UTF-8.", "text");
                data = new() { Text = raw.Replace("\r\n","\n").Replace('\r','\n').Replace("\n","\r\n") };
            }
            else if (a.Has("files"))
            {
                var paths = a.Strings("files", policy.MaxFiles)!;
                if (paths.Count == 0) throw ClipError.Argument("files must contain at least one path.", "files");
                if (approveAs != null) folders.Approve(folders.ResolveImportApproval(paths),approveAs,ct);
                data = new() { Files = Files.PrepareFiles(paths, fileMode, true, ct,folders,approveAs), FileMode = fileMode };
            }
            else if (a.Has("image_path"))
            {
                string path = a.Required("image_path",32767);
                if (approveAs != null) folders.Approve(folders.ResolveImportApproval([path]),approveAs,ct);
                byte[] png = Files.ReadImage(folders.Resolve(path,useName:approveAs),ct);
                var size = ImageCodec.ValidatePng(png,policy);
                data = new() { Png=png, Width=size.Width, Height=size.Height };
            }
            ct.ThrowIfCancellationRequested();
            return vault.Value.Save(data, from, slot, current, request, canonical, ct, replace);
        }
        if (request == null) return await Execute();
        // A named mutex has an owning thread. Keep acquisition/release on that thread, including on abandonment.
        return await Task.Run(() =>
        {
            var key = SHA256.HashData(Encoding.UTF8.GetBytes(policy.DataDir.ToUpperInvariant()+"\n"+policy.Workspace+"\n"+request));
            using var mutex = new Mutex(false, @"Local\AgentClip.Save." + Convert.ToHexString(key));
            int acquired;
            try { acquired = WaitHandle.WaitAny([mutex, ct.WaitHandle],TimeSpan.FromSeconds(12)); }
            catch (AbandonedMutexException) { acquired = 0; }
            if (acquired != 0) { ct.ThrowIfCancellationRequested(); throw Busy(); }
            try { return Execute().GetAwaiter().GetResult(); }
            finally { mutex.ReleaseMutex(); }
        }, ct);
    }

    private async Task<JsonObject> Stage(Arguments a, CancellationToken ct)
    {
        a.Only("ref","as","if_sequence");
        string id = Resolve(a);
        string kind = a.Choice("as","auto","text","html","image","files") ?? "auto";
        string? guard = a.String("if_sequence");
        ClipData data = vault.Value.Load(id,kind);
        if (data.Kinds.Length == 0 || kind != "auto" && !data.Kinds.Contains(kind))
            throw new ClipError("format_unavailable","The clip has no retained representation of that kind.","Read its metadata and choose an available kind.");
        using var folders = FolderScope("import");
        using var handoff = data.Files.Count == 0 ? null : await Files.ForStageAsync(id, data, ct,folders);
        if (handoff != null) data.Files = handoff.Files;
        var receipt = await native.Value.StageAsync(data,kind,guard,ct);
        receipt["id"] = id;
        if (data.Source != null) receipt["source"] = data.Source.DeepClone();
        if (handoff?.ValidUntil != null) receipt["files_valid_until"] = handoff.ValidUntil;
        return receipt;
    }

    private JsonObject Deliver(Arguments a, CancellationToken ct)
    {
        a.Only("ref","folder","as","name","if_exists","create_folders","approve_as");
        string folder = a.Required("folder",32767);
        string? approveAs = a.String("approve_as",64) is string alias ? Names.Slot(alias,"approve_as") : null;
        string kind = a.Choice("as","auto","files","image") ?? "auto";
        bool replace = (a.Choice("if_exists","fail","replace") ?? "fail") == "replace";
        bool create = a.Bool("create_folders");
        string? name = a.String("name",255);
        // Fail before reading up to a snapshot's worth of payload from the vault.
        using var destinations = FolderScope("deliver");
        if (approveAs == null && !folder.StartsWith('@') && !destinations.HasRoots) throw LocalFiles.DeliverRootRequired();
        string id = Resolve(a);
        ClipData data = vault.Value.Load(id, kind == "auto" ? "all" : kind);
        bool files = data.Files.Count > 0 && kind is "auto" or "files";
        bool image = !files && data.Png != null && kind is "auto" or "image";
        if (!files && !image)
            throw new ClipError("format_unavailable","The clip has no file or image representation to deliver.",
                "Deliver a file or image clip. Enter text through the destination's own input.");
        var delivery = new FileDelivery(policy);
        using var sources = FolderScope("import");
        List<DeliveryItem> items;
        if (files)
        {
            a.Without("applies only to image clips", "name");
            items = data.FileMode == "snapshot"
                ? data.Files.Select(f => new DeliveryItem(f.Name, f.Bytes ?? throw FileManager.Corrupt())).ToList()
                : delivery.ReadReferences(data.Files, sources, ct);
        }
        else
        {
            if (name == null) throw ClipError.Argument("name is required to deliver an image clip.", "name");
            try { LocalFiles.ValidateName(name); }
            catch (ClipError) { throw ClipError.Argument("name must be a plain Windows file name without a folder.", "name"); }
            if (!name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                throw ClipError.Argument("name must end in .png because image clips hold PNG bytes.", "name");
            items = [new DeliveryItem(name, data.Png!)];
        }
        if (approveAs != null) destinations.Approve(folder, approveAs, ct);
        var target = destinations.Resolve(folder,useName:approveAs);
        var receipt = delivery.Deliver(items, target.Path, replace, create, ct,target.Roots);
        receipt["id"] = id;
        return receipt;
    }

    private string Resolve(Arguments a) => (string)vault.Value.Metadata(Names.Reference(a.Required("ref",64)))["id"]!;
    private JsonObject List(Arguments a)
    {
        a.Only("slot","prefix","kind","scope","query","limit","cursor");
        if (a.String("slot",64) is string slot)
        {
            a.Without("cannot be combined with slot", "prefix","kind","scope","query");
            return vault.Value.SlotHistory(Names.Slot(slot),a.Int("limit",20,1,100),a.String("cursor",1024));
        }
        var prefix = a.String("prefix",64);
        if (prefix != null && prefix.Any(c=> !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            throw ClipError.Argument("prefix accepts ASCII letters, digits, dots, underscores and hyphens.", "prefix");
        return vault.Value.List(prefix?.ToLowerInvariant(),a.Choice("kind","files","image","html","text"),
            a.Choice("scope","named","history","all")??"named",a.String("query",256),a.Int("limit",20,1,100),a.String("cursor",1024));
    }
    private JsonObject Drop(Arguments a)
    {
        a.Only("ref","if_current","purge");
        var reference = Names.Reference(a.Required("ref",64));
        string? guard = a.String("if_current",41) is string current ? Names.Id(current,"if_current") : null;
        if (guard != null && reference.StartsWith("clip_",StringComparison.Ordinal))
            throw ClipError.Argument("if_current requires a slot name in ref.", "if_current");
        return vault.Value.Drop(reference,guard,a.Bool("purge"));
    }

    private Reply Read(Arguments a)
    {
        a.Only("ref","view","limit","offset","full_paths");
        var reference = Names.Reference(a.Required("ref",64));
        string view = a.Choice("view","metadata","text","files","thumbnail") ?? "metadata";
        if (view != "text") a.Without("requires view='text'", "offset","limit");
        if (view != "files") a.Without("requires view='files'", "full_paths");
        var result = vault.Value.Metadata(reference);
        if (view == "metadata") return new(result);
        string id = (string)result["id"]!;
        result = new() { ["ok"]=true, ["id"]=id, ["view"]=view };
        bool paths = a.Bool("full_paths");
        var data = vault.Value.Load(id, view == "files" ? paths ? "file_paths" : "file_names" : view);
        if (view == "thumbnail" && data.Png != null)
        {
            byte[] thumb = ImageCodec.Thumbnail(data.Png,policy);
            result["format"]="image/png"; result["bytes"]=thumb.Length;
            return new(result,thumb);
        }
        if (view == "files" && data.Files.Count != 0)
        {
            if (paths && data.FileMode != "reference") throw ClipError.Argument("full_paths:true requires a reference file clip.", "full_paths");
            result["format"]="CF_HDROP"; result["file_mode"]=data.FileMode;
            using var folders = FolderScope("import");
            result["files"]=JsonWire.Strings(data.Files.Select(f => paths
                ? LocalFiles.ExplorerPath(folders.Resolve(f.Path!,stored:true,unrestricted:true).Path) : f.Name));
            return new(result);
        }
        if (view == "text" && data.Text != null)
        {
            int offset=a.Int("offset",0,0,int.MaxValue), limit=a.Int("limit",4096,1,16384);
            var page=new StringBuilder(); int total=0, used=0, scalars=0;
            foreach (var rune in data.Text.EnumerateRunes())
            {
                if (total == offset + (long)scalars && scalars < limit && used + rune.Utf8SequenceLength <= Policy.MaxReadBytes)
                { page.Append(rune.ToString()); used += rune.Utf8SequenceLength; scalars++; }
                total++;
            }
            if (offset > total) throw ClipError.Argument("offset exceeds the text length in Unicode scalars.", "offset");
            result["format"]="CF_UNICODETEXT"; result["text"]=page.ToString(); result["offset"]=offset;
            result["total"]=total; result["truncated"]=offset+scalars<total;
            if (offset+scalars<total) result["next_offset"]=offset+scalars;
            return new(result);
        }
        throw new ClipError("format_unavailable","The requested preview is unavailable.","Check the kinds returned by clip_read with view metadata.");
    }

    private JsonObject Status(Arguments a)
    {
        a.Only();
        var result = native.Value.Status();
        result["ok"]=true; result["workspace"]=policy.Workspace; result["version"]=Program.Version;
        result["contract_version"]="2"; result["policy"]=policy.Describe(); result["storage"]=vault.Value.Status();
        result["watcher"]=vault.Value.WatcherStatus();
        var grants = vault.Value.Folders();
        result["folders"] = PublicFolders(grants);
        result["policy"]!["import_roots"] = policy.AllowRoots.Concat(grants.Where(g=>g.Access=="import").Select(g=>g.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        result["policy"]!["deliver_roots"] = policy.DeliverRoots.Concat(grants.Where(g=>g.Access=="deliver").Select(g=>g.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if ((int)result["policy"]!["import_roots"]! == 0 || (int)result["policy"]!["deliver_roots"]! == 0)
            result["folder_hint"]="To approve an existing folder, pass approve_as with an explicit file save or delivery. Confirm on the Windows desktop.";
        result["capabilities"]=JsonWire.Strings(["text","html","image","files","snapshot","history","conditional_stage","request_replay","delivery","slot_history","named_folders"]);
        return result;
    }

    private FolderAccess FolderScope(string access) => new(policy,vault.Value,approvals,access);
    private static JsonArray PublicFolders(IEnumerable<FolderGrant> grants) => new(grants.Select(g =>
        (JsonNode)new JsonObject { ["name"]=g.Name, ["access"]=g.Access }).ToArray());

    internal JsonObject ManageFolders(string[] command, CancellationToken ct)
    {
        if (command is ["roots","list"])
            return new() { ["ok"]=true, ["workspace"]=policy.Workspace, ["folders"]=PublicFolders(vault.Value.Folders()) };
        if (command.Length < 4 || command[2] is not ("import" or "deliver"))
            throw ClipError.Argument("Use roots list, roots allow import|deliver NAME FOLDER, or roots remove import|deliver NAME.");
        string access = command[2], name = Names.Slot(command[3],"name");
        var result = new JsonObject { ["ok"]=true,["workspace"]=policy.Workspace,["access"]=access,["name"]=name };
        if (command is ["roots","allow",_,_,var path])
        {
            using var folders = FolderScope(access);
            folders.Approve(path,name,ct);
            result["state"]="approved";
        }
        else if (command is ["roots","remove",_,_]) result["removed"]=vault.Value.RevokeFolder(access,name);
        else throw ClipError.Argument("Use roots allow import|deliver NAME FOLDER, or roots remove import|deliver NAME.");
        return result;
    }

    public async Task Watch(CancellationToken ct)
    {
        using var registration = vault.Value.StartWatcher(native.Value.Station);
        await native.Value.WatchAsync((data, token) =>
        {
            if (data.Files.Count != 0)
            {
                data.Files=Files.PrepareFiles(data.Files.Select(f=>f.Path!),"reference",false,token);
                data.FileMode="reference";
            }
            vault.Value.Save(data,null,null,null,null,"",token);
            registration.Record("captured");
            return Task.CompletedTask;
        }, registration.Record,ct);
    }
}

