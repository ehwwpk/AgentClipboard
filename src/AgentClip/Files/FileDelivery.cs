using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace AgentClip;

internal sealed record DeliveryItem(string Name, byte[] Bytes);

// Writes clip payloads into a folder beneath an operator-approved delivery root, such as a game
// project's asset folder. Each file is written under a temporary name that importers ignore (a
// leading dot and a .tmp extension), flushed, then renamed into place. A watcher never observes a
// partly written file, and a replacement keeps the destination path, so tools that key metadata by
// path, like Unity .meta files, keep their identity.
internal sealed class FileDelivery(Policy policy)
{
    private const string TemporaryPrefix = ".agentclip-";
    private const string TemporarySuffix = ".tmp";
    private const int WriteChunk = 1 << 16;

    public JsonObject Deliver(IReadOnlyList<DeliveryItem> items, string folder, bool replace, bool createFolders,
        CancellationToken ct)
    {
        if (items.Count == 0 || items.Count > policy.MaxFiles) throw LocalFiles.Limit();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            LocalFiles.ValidateName(item.Name);
            if (item.Name.StartsWith(TemporaryPrefix, StringComparison.OrdinalIgnoreCase)) throw LocalFiles.Denied();
            if (!names.Add(item.Name))
                throw new ClipError("name_collision", "The clip contains more than one file with the same name.",
                    "Save the files as separate clips and deliver each one.");
        }

        using var target = LocalFiles.OpenDeliveryFolder(folder, policy.DeliverRoots, policy.DataDir, createFolders);
        var existed = items.Select(item => LocalFiles.Exists(target, item.Name)).ToArray();
        if (!replace && existed.Any(found => found)) throw LocalFiles.DestinationExists();
        LocalFiles.EnsureFreeSpace(target, items.Sum(item => item.Bytes.LongLength));

        var staged = new List<SafeFileHandle>(items.Count);
        int renamed = 0;
        try
        {
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                staged.Add(LocalFiles.CreateRenamable(target, TemporaryPrefix + Guid.NewGuid().ToString("N") + TemporarySuffix));
                FileManager.SourceIo(() => { Write(staged[^1], item.Bytes, ct); return true; });
            }
            // Past this point each rename publishes one complete file. Without replace, a name
            // created concurrently since the check above still fails the rename atomically.
            for (; renamed < items.Count; renamed++)
                LocalFiles.RenameInPlace(staged[renamed], items[renamed].Name, replace);
        }
        catch (ClipError e) when (renamed > 0)
        {
            throw Partial(e, items.Take(renamed).Select(item => item.Name));
        }
        finally
        {
            for (int i = renamed; i < staged.Count; i++)
            {
                // Best effort. A remaining temporary file is ignored by importers and holds no new name.
                try { LocalFiles.MarkForDeletion(staged[i]); }
                catch (ClipError) { }
            }
            foreach (var handle in staged) handle.Dispose();
        }

        var files = new JsonArray();
        for (int i = 0; i < items.Count; i++)
            files.Add((JsonNode)new JsonObject
            {
                ["name"] = items[i].Name, ["bytes"] = items[i].Bytes.LongLength,
                ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(items[i].Bytes)), ["replaced"] = existed[i]
            });
        // Like every other receipt, this one carries no local path. The caller chose the folder.
        return new JsonObject { ["ok"] = true, ["state"] = "delivered", ["files"] = files };
    }

    // A reference clip delivers the current bytes of each referenced file, bounded like a snapshot.
    public List<DeliveryItem> ReadReferences(IReadOnlyList<ClipFile> files, CancellationToken ct)
    {
        if (files.Count > policy.MaxFiles) throw LocalFiles.Limit();
        var result = new List<DeliveryItem>(files.Count);
        long remaining = policy.MaxSnapshotBytes;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            using var source = LocalFiles.OpenSource(file.Path ?? throw FileManager.Corrupt(), null, stable: true);
            var bytes = FileManager.SourceIo(() => LocalFiles.Read(source, remaining, ct));
            remaining -= bytes.LongLength;
            result.Add(new DeliveryItem(file.Name, bytes));
        }
        return result;
    }

    private static void Write(SafeFileHandle output, byte[] bytes, CancellationToken ct)
    {
        for (int offset = 0; offset < bytes.Length; offset += WriteChunk)
        {
            ct.ThrowIfCancellationRequested();
            RandomAccess.Write(output, bytes.AsSpan(offset, Math.Min(WriteChunk, bytes.Length - offset)), offset);
        }
        LocalFiles.FlushToDisk(output);
    }

    private static ClipError Partial(ClipError cause, IEnumerable<string> delivered) =>
        new(cause.Code, cause.Message,
            "Some files were delivered before the failure. Inspect the folder, then deliver again with if_exists:\"replace\".",
            cause.Retryable, new JsonObject { ["delivered"] = JsonWire.Strings(delivered) });
}
