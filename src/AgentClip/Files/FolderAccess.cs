namespace AgentClip;

internal sealed record FolderPath(string Path, IReadOnlyList<string>? Roots, FolderGrant? Grant = null)
{
    internal string Reference(string canonical) => Grant == null ? LocalFiles.ExplorerPath(canonical) :
        $"@{Grant.Name}#{Grant.Token}/{System.IO.Path.GetRelativePath(Grant.Path, canonical)}";
}

// One scope per operation. Named folders are re-read from the shared vault, verified by
// identity, and kept open until the operation completes. Launch-time roots retain their rules.
internal sealed class FolderAccess(Policy policy, Vault vault, ApprovalSession approvals, string access) : IDisposable
{
    private readonly List<LocalFiles.DeliveryFolder> pins = [];
    private List<FolderGrant>? grants;
    private readonly HashSet<string> verified = [];
    private List<FolderGrant> Grants => grants ??= vault.Folders(access);
    private List<string> Configured => access == "deliver" ? policy.DeliverRoots : policy.AllowRoots;
    internal bool HasRoots => Configured.Count != 0 || Grants.Count != 0;

    internal static ClipError Unapproved() => new("folder_not_approved", "This named folder is unavailable for this workspace and access mode.",
        "Check folders in clip_status, or ask the user to approve an existing folder.");
    private static ClipError Changed() => new("folder_changed", "The approved folder moved or its identity changed.",
        "Remove the old grant and approve the current directory again.");

    internal void Approve(string input, string alias, CancellationToken ct)
    {
        string name = Names.Slot(alias, "approve_as");
        var pin = new LocalFiles.DeliveryFolder();
        pins.Add(pin);
        var folder = pin.OpenGrant(input, policy.DataDir);
        var existing = Grants.FirstOrDefault(g => g.Name == name);
        if (existing != null && (existing.Identity != folder.Identity || !string.Equals(existing.Path,folder.Path,StringComparison.Ordinal)))
            throw FolderGrant.Conflict();
        if (existing == null)
        {
            approvals.Confirm(policy.Workspace, access, name, folder.Path, folder.Identity, ct);
            ct.ThrowIfCancellationRequested();
            existing = vault.GrantFolder(access, name, folder.Path, folder.Identity);
            Grants.Add(existing);
        }
        verified.Add(existing.Token);
    }

    internal string ResolveImportApproval(IEnumerable<string> paths)
    {
        var parents = paths.Select(p => Path.GetDirectoryName(LocalFiles.Normalize(p)))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (parents.Length != 1 || string.IsNullOrEmpty(parents[0]))
            throw ClipError.Argument("approve_as requires files in one existing parent folder. Approve other folders separately.", "approve_as");
        return parents[0]!;
    }

    internal FolderPath Resolve(string input, bool stored = false, bool unrestricted = false, string? useName = null)
    {
        if (input.StartsWith('@'))
        {
            string[] parts = input[1..].Replace('/','\\').Split('\\');
            var key = parts[0].Split('#');
            if (key.Length > 2 || (stored ? key.Length != 2 : key.Length != 1)) throw Unapproved();
            string name = Names.Slot(key[0], "folder");
            var grant = Grants.FirstOrDefault(g => g.Name == name);
            if (grant == null || (stored && grant.Token != key[1])) throw Unapproved();
            Pin(grant);
            string path = grant.Path;
            foreach (var component in parts.Skip(1))
            {
                LocalFiles.ValidateName(component);
                path = Path.Combine(path, component);
            }
            return new(path, [grant.Path], grant);
        }
        string absolute = LocalFiles.Normalize(input);
        if (unrestricted) return new(absolute, null);
        if (useName == null && Configured.Any(r => LocalFiles.RelativeToAllowedRoot(absolute,r) != null))
            return new(absolute, Configured);
        foreach (var grant in Grants.OrderByDescending(g => g.Path.Length))
        {
            if (useName != null && !grant.Name.Equals(useName, StringComparison.OrdinalIgnoreCase)) continue;
            if (LocalFiles.RelativeToAllowedRoot(absolute, grant.Path) == null) continue;
            Pin(grant);
            return new(absolute, [grant.Path], grant);
        }
        if (useName != null) throw Unapproved();
        if (Grants.Count != 0 && Configured.Count == 0) throw LocalFiles.Denied();
        return new(absolute, Configured);
    }

    private void Pin(FolderGrant grant)
    {
        if (verified.Contains(grant.Token)) return;
        var pin = new LocalFiles.DeliveryFolder();
        pins.Add(pin);
        try
        {
            var current = pin.OpenGrant(grant.Path,policy.DataDir);
            if (current.Identity != grant.Identity || current.Path != grant.Path) throw Changed();
        }
        catch (ClipError e) when (e.Code is "source_missing" or "path_denied") { throw Changed(); }
        verified.Add(grant.Token);
    }

    public void Dispose()
    {
        foreach (var pin in pins) pin.Dispose();
    }
}
