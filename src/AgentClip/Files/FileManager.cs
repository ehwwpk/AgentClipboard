using Microsoft.Win32.SafeHandles;

namespace AgentClip;

internal sealed class MaterializedFiles(List<ClipFile> files, string? validUntil = null,
    SafeFileHandle? pin = null, Action? renew = null) : IDisposable
{
    public List<ClipFile> Files { get; } = files;
    public string? ValidUntil { get; } = validUntil;
    private SafeFileHandle? held = pin;

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref held, null);
        if (handle is null) return;
        try { renew?.Invoke(); }
        catch (ClipError) { /* The previously committed deadline remains valid. */ }
        finally { handle.Dispose(); }
    }
}

internal sealed class FileManager(Policy policy, Vault vault, NativeClipboard native,
    Action<SafeFileHandle, byte[], CancellationToken>? writer = null)
{
    private readonly LeaseTable leases = new(policy, vault);
    private const string StagingName = "materialized";
    private const int MaxGcPerCall = 8;

    public byte[] ReadImage(FolderPath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var source = LocalFiles.OpenSource(path.Path, path.Roots, stable: true);
        return SourceIo(() => LocalFiles.Read(source, policy.MaxNativeBytes, ct));
    }

    public List<ClipFile> PrepareFiles(IEnumerable<string> paths, string mode, bool direct, CancellationToken ct,
        FolderAccess? folders = null, string? approvedName = null, bool stored = false)
    {
        if (mode is not ("reference" or "snapshot")) throw ClipError.Argument("file_mode must be reference or snapshot.", "file_mode");
        var snapshot = mode == "snapshot";
        var roots = snapshot || direct ? policy.AllowRoots : null;
        var result = new List<ClipFile>();
        long bytes = 0, nativeBytes = 22;
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (result.Count >= policy.MaxFiles || path is null) throw LocalFiles.Limit();
            string input = direct || stored ? path : LocalFiles.Normalize(path);
            var resolved = folders?.Resolve(input,stored,unrestricted:roots == null,useName:approvedName) ?? new FolderPath(input, roots);
            using var file = LocalFiles.OpenSource(resolved.Path, resolved.Roots, stable: snapshot);
            var canonical = LocalFiles.DosPath(file);
            var name = Path.GetFileName(canonical);
            LocalFiles.ValidateName(name);
            var publicPath = LocalFiles.ExplorerPath(canonical);
            nativeBytes += 2L * (publicPath.Length + 1);
            if (nativeBytes > policy.MaxNativeBytes) throw LocalFiles.Limit();
            var item = new ClipFile { Name = name };
            if (snapshot)
            {
                item.Bytes = SourceIo(() => LocalFiles.Read(file, policy.MaxSnapshotBytes - bytes, ct));
                bytes += item.Bytes.LongLength;
            }
            else item.Path = stored ? publicPath : resolved.Reference(canonical);
            result.Add(item);
        }
        if (result.Count == 0) throw ClipError.Argument("files requires at least one path.", "files");
        return result;
    }

    public async Task<MaterializedFiles> ForStageAsync(string clipId, ClipData data, CancellationToken ct, FolderAccess? folders = null)
    {
        ct.ThrowIfCancellationRequested();
        if (data.FileMode != "snapshot")
        {
            var paths = data.Files.Select(f => f.Path ?? throw Corrupt());
            return new MaterializedFiles(PrepareFiles(paths, "reference", false, ct,folders,stored:true));
        }
        if (data.Files.Count is 0 || data.Files.Count > policy.MaxFiles || data.SnapshotBytes > policy.MaxSnapshotBytes)
            throw LocalFiles.Limit();
        foreach (var item in data.Files)
        {
            LocalFiles.ValidateName(item.Name);
            if (item.Bytes is null) throw Corrupt();
        }

        string station = native.Station;
        if (native.Status()["clipboard_available"]?.GetValue<bool>() != true)
            throw new ClipError("clipboard_unavailable", "The originating clipboard is unavailable.",
                "Run in the same interactive session as the receiver.");
        // If the budget is exhausted, expired leases on this station can make room.
        await CleanupAsync(ct).ConfigureAwait(false);
        using var vaultDir = LocalFiles.OpenSource(policy.DataDir, null, stable: false);
        using var staging = LocalFiles.Directory(vaultDir, StagingName, openOrCreate: true);
        LocalFiles.EnsurePrivateDirectory(staging);
        foreach (var candidate in leases.Reusable(clipId, station))
        {
            ct.ThrowIfCancellationRequested();
            SafeFileHandle? dir = null;
            try
            {
                dir = LocalFiles.Directory(staging, candidate);
                var files = PrepareOutputs(dir, data.Files, write: false, ct);
                long deadline = LeaseTable.Deadline;
                if (files != null && leases.Renew(candidate, clipId, station, deadline))
                {
                    var result = Pinned(files, dir, deadline, candidate, station);
                    dir = null;
                    return result;
                }
            }
            catch (ClipError ex) when (ex.Code is "source_missing" or "source_unavailable" or "path_denied")
            {
                // A destination may have changed the previous materialization.
                // Make a fresh copy; an existing lease retains its own lifetime.
            }
            finally { dir?.Dispose(); }
        }

        LocalFiles.EnsureFreeSpace(staging, data.SnapshotBytes);
        string id = Guid.NewGuid().ToString("N"), fence = Guid.NewGuid().ToString("N");
        leases.Reserve(id, fence, clipId, station, data, ct);
        SafeFileHandle? newDir = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            newDir = LocalFiles.Directory(staging, id, createNew: true);
            var files = PrepareOutputs(newDir, data.Files, write: true, ct) ?? throw Corrupt();
            ct.ThrowIfCancellationRequested();
            long deadline = LeaseTable.Deadline;
            leases.Ready(id, fence, deadline);
            var result = Pinned(files, newDir, deadline, id, station);
            newDir = null;
            return result;
        }
        catch
        {
            // This invocation has not offered any of these paths for publication.
            // Interruptions before here leave the durable preparing row for restart.
            bool created = newDir != null;
            if (newDir != null) { newDir.Dispose(); newDir = null; }
            leases.Abandon(id, fence, created);
            throw;
        }
        finally { newDir?.Dispose(); }
    }

    private MaterializedFiles Pinned(List<ClipFile> files, SafeFileHandle pin, long deadline,
        string id, string station) =>
        new(files, DateTimeOffset.FromUnixTimeSeconds(deadline).ToString("O"), pin,
            () => leases.ReleasePin(id, station));

    private List<ClipFile>? PrepareOutputs(SafeFileHandle leaseDir, List<ClipFile> source,
        bool write, CancellationToken ct)
    {
        var result = new List<ClipFile>(source.Count);
        var basePath = LocalFiles.DosPath(leaseDir);
        for (int i = 0; i < source.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = source[i];
            string index = ItemDirectory(i);
            using var child = LocalFiles.Directory(leaseDir, index, createNew: write);
            if (write)
            {
                using var output = LocalFiles.CreateOutput(child, item.Name);
                SourceIo(() =>
                {
                    (writer ?? WriteFile)(output, item.Bytes!, ct);
                    return true;
                });
            }
            else if (!SourceIo(() => LocalFiles.Matches(child, item.Name, item.Bytes!, ct))) return null;
            result.Add(new ClipFile { Name = item.Name, Path = LocalFiles.ExplorerPath(Path.Combine(basePath, index, item.Name)) });
        }
        return result;
    }

    internal static void WriteFile(SafeFileHandle output, byte[] bytes, CancellationToken ct)
    {
        using var stream = new FileStream(output, FileAccess.Write);
        for (int offset = 0; offset < bytes.Length; offset += 65536)
        {
            ct.ThrowIfCancellationRequested();
            stream.Write(bytes, offset, Math.Min(65536, bytes.Length - offset));
        }
        stream.Flush(flushToDisk: true);
    }

    // Probe only from the original station. A phase + fence in SQLite excludes
    // restages, while the held directory handle fences an in-flight native write.
    public async Task CleanupAsync(CancellationToken ct)
    {
        var station = native.Station;
        if (string.IsNullOrEmpty(station)) return;
        foreach (var candidate in leases.Expired(station, MaxGcPerCall))
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(candidate.Id, "N", out _)) throw Corrupt();
            string fence = Guid.NewGuid().ToString("N");
            if (!leases.Claim(candidate, station, fence)) continue;
            bool deleted = false;
            try
            {
                var path = Path.Combine(policy.DataDir, StagingName, candidate.Id);
                if (await native.ReferencesDirectoryAsync(path, ct).ConfigureAwait(false) == false)
                    deleted = RemoveMaterialization(candidate, ct);
            }
            catch (ClipError ex) when (ex.Code is "source_unavailable" or "path_denied" or "clipboard_busy" or "desktop_unavailable")
            {
                // A sharing violation, inaccessible station or substituted path
                // leaves the bytes reserved and eligible for a later retry.
            }
            finally { leases.Finish(candidate, fence, deleted); }
        }
    }

    private bool RemoveMaterialization(ExpiredLease candidate, CancellationToken ct)
    {
        var names = leases.Names(candidate.Manifest);
        try
        {
            using var vaultDir = LocalFiles.OpenSource(policy.DataDir, null, false);
            using var staging = LocalFiles.Directory(vaultDir, StagingName);
            using var directory = LocalFiles.Directory(staging, candidate.Id, forDeletion: true);
            for (int i = 0; i < names.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var itemDir = LocalFiles.Directory(directory, ItemDirectory(i), forDeletion: true);
                    try { LocalFiles.RemoveFile(itemDir, names[i]); }
                    catch (ClipError e) when (e.Code == "source_missing") { }
                    LocalFiles.MarkForDeletion(itemDir);
                }
                catch (ClipError e) when (e.Code == "source_missing") { }
            }
            // If anything unexpected was placed here, the nonrecursive disposition
            // fails and the reservation stays in the database. Never chase links.
            LocalFiles.MarkForDeletion(directory);
            return true;
        }
        catch (ClipError e) when (e.Code == "source_missing") { return true; }
    }

    private static string ItemDirectory(int index) => index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture);
    internal static ClipError Corrupt() => new("vault_corrupt", "The stored file selection is invalid.",
        "Preserve the vault and restore a trusted backup.");
    internal static T SourceIo<T>(Func<T> work)
    {
        try { return work(); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 39 or 112) { throw LocalFiles.DiskFull(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw LocalFiles.Unavailable(); }
    }
}
