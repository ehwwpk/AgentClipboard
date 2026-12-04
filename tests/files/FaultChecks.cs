using System.IO;
using System.Text;
using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using AgentClip;

internal static class FaultChecks
{
    private static readonly List<string> Passed = [];
    private static void Check(string name, bool ok)
    {
        if (!ok) throw new InvalidOperationException(name);
        Passed.Add(name);
        Console.WriteLine("PASS " + name);
    }
    private static async Task Expect(string label, string code, Func<Task> action)
    {
        try { await action(); }
        catch (ClipError e) when (e.Code == code) { Check(label, true); return; }
        throw new InvalidOperationException(label);
    }

    public static async Task<int> Main(string[] args)
    {
        // This suite creates only private data, and will inspect a clipboard
        // solely on the independently created test window station.
        var station = new StringBuilder(512);
        Win32.GetUserObjectInformation(Win32.GetProcessWindowStation(), 2, station, station.Capacity * 2, out _);
        if (args.Length > 1 || station.Length == 0 || station.ToString().Equals("WinSta0", StringComparison.OrdinalIgnoreCase) ||
            station.ToString() != Environment.GetEnvironmentVariable("AGENTCLIP_TEST_STATION")) return 2;

        var temp = Directory.CreateTempSubdirectory("AgentClip-faults-").FullName;
        try
        {
            var policy = new Policy { DataDir = Path.Combine(temp, "vault"), Workspace = "faults", AllowRoots = [temp] };
            using var native = new NativeClipboard(policy);
            var vault = new Vault(policy);
            var files = new FileManager(policy, vault, native);
            string a = Path.Combine(temp, "a.bin"), b = Path.Combine(temp, "b.bin");
            File.WriteAllBytes(a, [0, 8, 16]);
            File.WriteAllBytes(b, [255, 128, 0]);

            using (var root = LocalFiles.OpenSource(temp, null, false))
            {
                await Expect("actual free-space probe rejects an impossible reservation", "disk_full", () =>
                {
                    LocalFiles.EnsureFreeSpace(root, long.MaxValue);
                    return Task.CompletedTask;
                });
            }

            using (var destination = LocalFiles.OpenDeliveryFolder(temp, [temp], policy.DataDir, create: false))
            {
                const string name = "published.bin";
                using var first = LocalFiles.CreateRenamable(destination.Handle, "first-staged.tmp");
                using var second = LocalFiles.CreateRenamable(destination.Handle, "second-staged.tmp");
                RandomAccess.Write(second, new byte[] { 42 }, 0);
                Check("both staged writers start with a free name", !LocalFiles.Exists(destination.Handle, name));
                Check("only the first publisher can claim the name", LocalFiles.TryPublishNew(first, name));
                first.Dispose();
                Check("the second publisher observes the collision at rename time", !LocalFiles.TryPublishNew(second, name));
                var published = Path.Combine(temp, name);
                File.Delete(published);
                LocalFiles.PublishAfterCollision(destination.Handle, second, name);
                second.Dispose();
                Check("an authorized collision can publish after the earlier file disappears",
                    File.ReadAllBytes(published).SequenceEqual(new byte[] { 42 }));
            }

            using (var writer = new FileStream(a, FileMode.Open, FileAccess.Write, FileShare.Read))
            {
                await Expect("snapshot refuses a concurrent writer", "source_unavailable", () =>
                {
                    files.PrepareFiles([a], "snapshot", true, default);
                    return Task.CompletedTask;
                });
            }
            File.SetAttributes(a, File.GetAttributes(a) | FileAttributes.Offline);
            try
            {
                await Expect("offline file rejected at handle metadata check", "path_denied", () =>
                {
                    files.PrepareFiles([a], "snapshot", true, default);
                    return Task.CompletedTask;
                });
            }
            finally { File.SetAttributes(a, File.GetAttributes(a) & ~FileAttributes.Offline); }

            var data = new ClipData { FileMode = "snapshot", Files = files.PrepareFiles([a,b], "snapshot", true, default) };
            string id = vault.Save(data, null, "pair", null, null, "", default)["id"]!.GetValue<string>();
            int writes = 0;
            var failing = new FileManager(policy, vault, native, (handle, bytes, token) =>
            {
                if (++writes == 2) throw new IOException("Synthetic write failure", unchecked((int)0x80070070));
                FileManager.WriteFile(handle, bytes, token);
            });
            await native.StageAsync(new ClipData { Text = "file fault fixture" }, "text", null, default);
            var before = Win32.GetClipboardSequenceNumber();
            await Expect("disk-full during the second materialized file fails prepublication", "disk_full", async () =>
            {
                using var unused = await failing.ForStageAsync(id, data, default);
            });
            Check("failure leaves the native clipboard sequence unchanged", before != 0 && before == Win32.GetClipboardSequenceNumber());
            Check("failed materialization leaves the slot binding intact", id == vault.Metadata("pair")["id"]!.GetValue<string>());
            using (var conn = vault.Open())
            {
                Check("partial reservation marked for recovery", Vault.Number(conn, null,
                    "SELECT count(*) FROM file_leases WHERE state='preparing' AND expires=0") == 1);
            }
            await files.CleanupAsync(default);
            using (var conn = vault.Open())
                Check("failed write reclaimed on next cleanup", Vault.Number(conn,null,"SELECT count(*) FROM file_leases") == 0);

            var staging = new DirectoryInfo(Path.Combine(policy.DataDir, "materialized"));
            var broader = staging.GetAccessControl();
            var added = new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow);
            broader.AddAccessRule(added);
            staging.SetAccessControl(broader);
            try
            {
                await Expect("pre-existing shared folder cannot receive plaintext snapshots", "vault_unavailable", async () =>
                {
                    using var unused = await files.ForStageAsync(id, data, default);
                });
            }
            finally
            {
                broader.RemoveAccessRuleSpecific(added);
                staging.SetAccessControl(broader);
            }

            // Simulate an expired row while another process still owns a live
            // publication handle. A cleanup transaction may claim it but may
            // not delete contents through the active pin.
            using (var handoff = await files.ForStageAsync(id, data, default))
            {
                using (var conn = vault.Open())
                using (var expire = Vault.Statement(conn,null,"UPDATE file_leases SET expires=0"))
                    expire.ExecuteNonQuery();
                await new FileManager(policy, new Vault(policy), native).CleanupAsync(default);
                Check("a publication pin fences concurrent expiry", handoff.Files.All(f => File.Exists(f.Path)));
                using (var conn = vault.Open())
                    Check("fenced deletion retains its durable reservation", Vault.Number(conn,null,
                        "SELECT count(*) FROM file_leases WHERE state='ready'") == 1);
            }
            using (var conn = vault.Open())
                Check("closing the pin renews the promised lifetime", Vault.Number(conn,null,
                    "SELECT max(expires) FROM file_leases") > DateTimeOffset.UtcNow.AddHours(24).ToUnixTimeSeconds());

            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try { files.PrepareFiles([a,b], "snapshot", true, canceled.Token); throw new InvalidOperationException(); }
            catch (OperationCanceledException) { Check("cancelled path capture does no subsequent I/O", true); }
            if (args.Length == 1)
                await File.WriteAllTextAsync(args[0], JsonSerializer.Serialize(new { tier="file-faults", passed=Passed.Count,
                    failed=0, checks=Passed }, new JsonSerializerOptions { WriteIndented=true }) + "\n");
            Console.WriteLine($"{Passed.Count} passed, 0 failed");
            return 0;
        }
        finally
        {
            var full = Path.GetFullPath(temp);
            if (Directory.GetParent(full)?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) &&
                Path.GetFileName(full).StartsWith("AgentClip-faults-", StringComparison.Ordinal))
                Directory.Delete(full, recursive: true);
        }
    }
}
