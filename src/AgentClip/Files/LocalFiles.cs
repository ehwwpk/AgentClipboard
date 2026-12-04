using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentClip;

// Walk one component relative to a verified directory handle. A name substituted
// between operations can never redirect an earlier prefix to a network share.
internal static class LocalFiles
{
    private const uint ReadAttributes = 0x80, Traverse = 0x20, Synchronize = 0x100000;
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, Delete = 0x10000;
    private const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4;
    private const uint DirectoryFile = 1, NonDirectoryFile = 0x40, Synchronous = 0x20;
    private const uint OpenReparsePoint = 0x00200000, NoRecall = 0x00400000;
    private const uint DirectoryAttribute = 0x10, Reparse = 0x400, Offline = 0x1000;
    private const uint RecallOnOpen = 0x40000, RecallOnData = 0x400000;
    private const uint Open = 1, Create = 2, OpenIf = 3;
    private const int MaxDepth = 192;
    private static readonly UnicodeEncoding StrictUnicode = new(false, false, true);

    internal static ClipError Denied() => new("path_denied",
        "This path is outside the local file policy.", "Choose an ordinary local disk path within an allowed import root.");
    internal static ClipError Unavailable() => new("source_unavailable",
        "A local file is unavailable or changed during the operation.", "Close writers, check file access and retry.", true);
    internal static ClipError Missing() => new("source_missing",
        "A referenced file or directory is missing.", "Restore the original or save a new selection.");
    internal static ClipError Limit() => new("payload_too_large",
        "The file selection exceeds a configured limit.", "Select fewer or smaller files.");
    internal static ClipError DiskFull() => new("disk_full",
        "The local disk has insufficient free space.", "Free disk space before trying again.", true);
    internal static ClipError DeliverRootRequired() => new("deliver_root_required",
        "Delivering files requires a delivery root.",
        "Choose an existing folder and pass approve_as with a short name for Windows confirmation, or run agentclip roots allow deliver NAME FOLDER.");
    internal static ClipError FolderMissing() => new("folder_missing",
        "The delivery folder does not exist.", "Create the folder or pass create_folders:true.");
    internal static ClipError DestinationExists() => new("destination_exists",
        "A file with that name already exists in the delivery folder.",
        "Pass if_exists:\"replace\" to overwrite it, or choose another folder or name.");
    private static ClipError FromError(int code) => code switch
    {
        2 or 3 => Missing(),
        39 or 112 => DiskFull(),
        1920 or 4390 or 4392 or 4393 or 4394 or 681 => Denied(),
        _ => Unavailable()
    };

    internal static void ValidateName(string name)
    {
        if (name.Length is 0 or > 255 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.Any(c => c < ' ' || "<>:\"/\\|?*".Contains(c)))
            throw Denied();
        try { StrictUnicode.GetByteCount(name); }
        catch (EncoderFallbackException) { throw Denied(); }
        var stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
              stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3])))
            throw Denied();
    }

    // Accept drive-absolute paths and the extended form of the same grammar.
    // No call into the file system occurs while parsing an untrusted path.
    internal static string Normalize(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 32760) throw Denied();
        path = path.Replace('/', '\\');
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            throw Denied();
        path = char.ToUpperInvariant(path[0]) + path[1..];
        if (path.Length > 3) path = path.TrimEnd('\\');
        if (path.Length > 3)
        {
            string[] components = path[3..].Split('\\');
            if (components.Length > MaxDepth) throw Denied();
            foreach (var component in components) ValidateName(component);
        }
        return path;
    }

    internal static string ExplorerPath(string canonical) =>
        canonical.Length >= 260 ? @"\\?\" + canonical : canonical;

    private static bool Beneath(string child, string root, StringComparison comparison) =>
        child.Equals(root, comparison) ||
        child.StartsWith(root.TrimEnd('\\') + "\\", comparison);

    private static SafeFileHandle OpenVolume(char drive)
    {
        // Query the object-manager link, not a filesystem path. Mapped drives,
        // SUBST, UNC and third-party redirectors never receive a source probe.
        var chars = new char[32768];
        if (QueryDosDeviceW($"{drive}:", chars, (uint)chars.Length) == 0) throw Denied();
        var end = Array.IndexOf(chars, '\0');
        if (end < 0) throw Denied();
        var device = new string(chars, 0, end);
        const string prefix = @"\Device\HarddiskVolume";
        if (!device.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            device.Length <= prefix.Length || !device[prefix.Length..].All(char.IsAsciiDigit)) throw Denied();
        var handle = CreateFileW(@"\\?\GLOBALROOT" + device + "\\", ReadAttributes | Traverse | Synchronize,
            ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, 3,
            0x02000000 | OpenReparsePoint | 0x00100000, IntPtr.Zero);
        return Checked(handle);
    }

    internal static SafeFileHandle OpenSource(string input, IReadOnlyList<string>? roots, bool stable)
    {
        var path = Normalize(input);
        if (roots == null) return Walk(path, stable);
        if (roots.Count == 0) throw new ClipError("import_root_required",
            "Direct paths and snapshots require an import root.",
            "Pass approve_as with a short name for the file's parent folder, or run agentclip roots allow import NAME FOLDER.");
        string? root = null, relative = null;
        foreach (var candidate in roots.Select(Normalize).OrderByDescending(r => r.Length))
        {
            relative = RelativeToAllowedRoot(path, candidate);
            if (relative == null) continue;
            root = candidate;
            break;
        }
        if (root == null || relative == null) throw Denied();
        using var anchor = Walk(root, false);
        if (!IsDirectory(Info(anchor))) throw Denied();
        var rootGuidPath = FinalPath(anchor, 1);
        SafeFileHandle result = relative.Length == 0 ? Walk(root, stable) :
            Descend(anchor, relative.Split('\\'), stable);
        try
        {
            // GUID + exact normalized components include the volume and preserve
            // boundaries even in a directory with per-directory case sensitivity.
            if (!Beneath(FinalPath(result, 1), rootGuidPath, StringComparison.Ordinal)) throw Denied();
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    // Open, and optionally create, a folder beneath a delivery root. Every component is opened
    // relative to its verified parent, so links and reparse points are refused rather than
    // followed. The vault directory is never a destination, even inside a configured root.
    internal static DeliveryFolder OpenDeliveryFolder(string input, IReadOnlyList<string> roots, string vault, bool create)
    {
        var path = Normalize(input);
        if (roots.Count == 0) throw DeliverRootRequired();
        string? root = null, relative = null;
        foreach (var candidate in roots.Select(Normalize).OrderByDescending(r => r.Length))
        {
            relative = RelativeToAllowedRoot(path, candidate);
            if (relative == null) continue;
            root = candidate;
            break;
        }
        if (root == null || relative == null) throw Denied();
        var folder = new DeliveryFolder();
        try
        {
            folder.OpenExistingPath(Normalize(vault));
            string vaultPath = FinalPath(folder.Handle, 1);
            try { folder.OpenExistingPath(root); }
            catch (ClipError e) when (e.Code == "source_missing")
            { throw new ClipError("folder_missing", "The delivery root does not exist.", "Create the configured delivery root folder."); }
            string rootPath = FinalPath(folder.Handle, 1);
            if (Beneath(rootPath, vaultPath, StringComparison.OrdinalIgnoreCase)) throw Denied();

            foreach (string component in relative.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                // Only a checked, pinned parent can receive a new child. Check the child before
                // descending again, including when Windows resolved an alternate spelling.
                try { folder.OpenChild(component, create); }
                catch (ClipError e) when (e.Code == "source_missing") { throw FolderMissing(); }
                string final = FinalPath(folder.Handle, 1);
                if (!Beneath(final, rootPath, StringComparison.Ordinal) ||
                    Beneath(final, vaultPath, StringComparison.OrdinalIgnoreCase)) throw Denied();
            }
            return folder;
        }
        catch { folder.Dispose(); throw; }
    }

    // Keep both directory chains in place through publication. An open descendant alone does
    // not establish that all of its ancestors will keep their verified names.
    internal sealed class DeliveryFolder : IDisposable
    {
        private readonly List<SafeFileHandle> pinned = [];
        internal SafeFileHandle Handle => pinned[^1];

        // Record both the resolved path and NTFS directory identity. A later directory at
        // the same spelling must receive its own consent. Hold both chains during use.
        internal (string Path, string Identity) OpenGrant(string path, string vault)
        {
            OpenExistingPath(Normalize(vault));
            string privatePath = FinalPath(Handle, 1);
            OpenExistingPath(Normalize(path));
            string final = FinalPath(Handle, 1), dos = DosPath(Handle);
            var info = Info(Handle);
            if (new DriveInfo(dos[..3]).DriveType != DriveType.Fixed || dos.Length <= 3 ||
                (info.IndexHigh | info.IndexLow) == 0 || Beneath(final, privatePath, StringComparison.OrdinalIgnoreCase) ||
                Beneath(privatePath, final, StringComparison.OrdinalIgnoreCase) ||
                dos.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
                throw Denied();
            foreach (var special in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu })
            {
                var restricted = Environment.GetFolderPath(special);
                if (restricted.Length != 0 && (Beneath(dos, restricted, StringComparison.OrdinalIgnoreCase) ||
                    Beneath(restricted, dos, StringComparison.OrdinalIgnoreCase))) throw Denied();
            }
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (Beneath(profile, dos, StringComparison.OrdinalIgnoreCase) ||
                dos.Split('\\').Any(c => c.Equals("Startup", StringComparison.OrdinalIgnoreCase) ||
                    c.Equals("Start Menu", StringComparison.OrdinalIgnoreCase))) throw Denied();
            return (dos, $"{final[..(final.IndexOf('}') + 1)]}:{info.Volume:x8}:{info.IndexHigh:x8}{info.IndexLow:x8}:{info.CreationHigh:x8}{info.CreationLow:x8}");
        }

        internal void OpenExistingPath(string normalized)
        {
            pinned.Add(OpenVolume(normalized[0]));
            foreach (string component in normalized[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
                OpenChild(component, create: false);
        }

        internal void OpenChild(string name, bool create)
        {
            var child = Relative(Handle, name, ReadAttributes | Traverse, ShareRead | ShareWrite,
                create ? OpenIf : Open, create ? DirectoryFile : 0);
            pinned.Add(child);
            if (!IsDirectory(Info(child))) throw Denied();
        }

        public void Dispose()
        {
            for (int i = pinned.Count - 1; i >= 0; i--) pinned[i].Dispose();
        }
    }

    internal static string? RelativeToAllowedRoot(string path, string root)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (Beneath(path, root, comparison)) return path[root.Length..].TrimStart('\\');
        if (path[0] != root[0]) return null;
        var requested = path[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var declared = root[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (requested.Length < declared.Length) return null;
        string prefix = root[..3];
        for (int i = 0; i < declared.Length; i++)
        {
            prefix = Path.Combine(prefix, declared[i]);
            if (requested[i].Equals(declared[i], comparison)) continue;
            if (requested[i].Length > 12 && declared[i].Length > 12) return null;
            // Query only the operator's configured directory. An untrusted spelling never
            // selects the object being probed, and the suffix is still opened from the verified anchor.
            try
            {
                using var directory = Walk(prefix, false);
                if (!IsDirectory(Info(directory))) return null;
                if (!requested[i].Equals(Path.GetFileName(DosPath(directory)), comparison) &&
                    !MatchesShortName(directory, requested[i])) return null;
            }
            catch (ClipError) { return null; }
        }
        return string.Join('\\', requested, declared.Length, requested.Length - declared.Length);
    }

    private static unsafe bool MatchesShortName(SafeFileHandle directory, string requested)
    {
        // FileAlternateNameInformation returns a byte length and at most twelve UTF-16 characters.
        const int capacity = 32, alternateNameInformation = 21;
        byte* buffer = stackalloc byte[capacity];
        if (NtQueryInformationFile(directory, out var io, buffer, capacity, alternateNameInformation) < 0 ||
            io.Information < sizeof(uint)) return false;
        uint bytes = *(uint*)buffer;
        if (bytes > 24 || bytes % 2 != 0 || io.Information < sizeof(uint) + bytes) return false;
        return new ReadOnlySpan<char>(buffer + sizeof(uint), (int)bytes / 2)
            .Equals(requested.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    private static SafeFileHandle Walk(string path, bool stable)
    {
        var root = OpenVolume(path[0]);
        if (path.Length == 3) return root;
        using (root) return Descend(root, path[3..].Split('\\'), stable);
    }

    private static SafeFileHandle Descend(SafeFileHandle anchor, string[] components, bool stable)
    {
        SafeFileHandle? current = null;
        try
        {
            for (var i = 0; i < components.Length; i++)
            {
                bool last = i == components.Length - 1;
                var next = Relative(current ?? anchor, components[i], ReadAttributes | (last ? 0 : Traverse),
                    last && stable ? ShareRead : ShareRead | ShareWrite | ShareDelete, Open,
                    0);
                current?.Dispose();
                current = next;
                if (!IsDirectory(Info(current)) && !last) throw Unavailable();
            }
            var result = current!;
            current = null;
            return result;
        }
        finally { current?.Dispose(); }
    }

    internal static SafeFileHandle Directory(SafeFileHandle parent, string name, bool createNew = false,
        bool openOrCreate = false, bool forDeletion = false)
    {
        const uint readControl = 0x20000;
        var handle = Relative(parent, name, ReadAttributes | Traverse | readControl | (forDeletion ? Delete : 0),
            // Pin a live handoff against a cleaner trying to acquire DELETE.
            forDeletion ? ShareRead : ShareRead | ShareWrite,
            createNew ? Create : openOrCreate ? OpenIf : Open, DirectoryFile);
        try { Info(handle); return handle; }
        catch { handle.Dispose(); throw; }
    }

    internal static SafeFileHandle FileForRead(SafeFileHandle parent, string name) =>
        Relative(parent, name, ReadAttributes, ShareRead, Open, NonDirectoryFile);

    internal static SafeFileHandle CreateOutput(SafeFileHandle parent, string name) =>
        Relative(parent, name, GenericWrite | ReadAttributes, ShareRead, Create, NonDirectoryFile);

    // A new file that can later be renamed or deleted through the same handle.
    internal static SafeFileHandle CreateRenamable(SafeFileHandle parent, string name) =>
        Relative(parent, name, GenericWrite | ReadAttributes | Delete, ShareRead, Create, NonDirectoryFile);

    // True when a regular file has this name. A folder or link with the name is refused,
    // because a file rename can never replace it.
    internal static bool Exists(SafeFileHandle parent, string name)
    {
        SafeFileHandle entry;
        try { entry = Relative(parent, name, ReadAttributes, ShareRead | ShareWrite | ShareDelete, Open, 0); }
        catch (ClipError e) when (e.Code == "source_missing") { return false; }
        using (entry)
            if (IsDirectory(Info(entry)))
                throw new ClipError("destination_exists", "A folder already uses that name in the delivery folder.",
                    "Deliver to a different folder.");
        return true;
    }

    internal static bool TryPublishNew(SafeFileHandle staged, string name)
    {
        int error = RenameError(staged, name, replace: false);
        if (error == 0) return true;
        if (error is 80 or 183) return false;
        throw FromError(error);
    }

    internal static void PublishAfterCollision(SafeFileHandle target, SafeFileHandle staged, string name)
    {
        // Another publisher may have completed its rename and still be closing the handle.
        // Windows reports access denied or a sharing violation for an open destination.
        ReadOnlySpan<int> delaysMs = [1, 4, 16];
        for (int attempt = 0; ; attempt++)
        {
            // An absent name is allowed here. A directory or reparse point is still refused.
            Exists(target, name);
            int error = RenameError(staged, name, replace: true);
            if (error == 0) return;
            if (error is 80 or 183) throw DestinationExists();
            if (error is not (5 or 32) || attempt == delaysMs.Length) throw FromError(error);
            Thread.Sleep(delaysMs[attempt]);
        }
    }

    // Rename within the file's current directory. At the native layer a simple name with no root
    // handle renames in place without resolving any path, and replacing swaps the directory entry
    // without following links. SetFileInformationByHandle(FileRenameInfo) cannot be used here:
    // kernelbase converts every name to a DOS path first, so a bare name resolves against the
    // process's current directory and the file would move there or fail across volumes.
    private static unsafe int RenameError(SafeFileHandle file, string name, bool replace)
    {
        ValidateName(name);
        int nameBytes = checked(name.Length * sizeof(char));
        int nameOffset = (int)Marshal.OffsetOf<RenameHeader>(nameof(RenameHeader.FileNameLength)) + sizeof(uint);
        int size = Math.Max(sizeof(RenameHeader), nameOffset + nameBytes);
        byte* buffer = stackalloc byte[size];
        new Span<byte>(buffer, size).Clear();
        var header = (RenameHeader*)buffer;
        header->ReplaceIfExists = replace ? 1u : 0u;
        header->FileNameLength = (uint)nameBytes;
        name.AsSpan().CopyTo(new Span<char>(buffer + nameOffset, name.Length));
        int status = NtSetInformationFile(file, out _, buffer, (uint)size, FileRenameInformation);
        return status >= 0 ? 0 : (int)RtlNtStatusToDosError(status);
    }

    internal static void FlushToDisk(SafeFileHandle file)
    {
        if (!FlushFileBuffers(file)) throw FromError(Marshal.GetLastWin32Error());
    }

    internal static void EnsurePrivateDirectory(SafeFileHandle directory)
    {
        static ClipError Access() => new("vault_unavailable", "The snapshot staging folder is not private.",
            "Use a private vault directory owned by the current Windows user.");
        // A directory already present inside an otherwise private vault can
        // carry an explicit, more permissive ACL. Inspect the opened object.
        const uint ownerAndDacl = 1 | 4, fileObject = 1;
        uint rc = GetSecurityInfo(directory, fileObject, ownerAndDacl, out _, IntPtr.Zero,
            out _, IntPtr.Zero, out var descriptor);
        if (rc != 0 || descriptor == IntPtr.Zero) throw Access();
        try
        {
            uint size = GetSecurityDescriptorLength(descriptor);
            if (size == 0 || size > 131072) throw Access();
            var bytes = new byte[size];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            var security = new RawSecurityDescriptor(bytes, 0);
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User;
            static bool Privileged(SecurityIdentifier sid) =>
                sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
                sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
            if (user is null || security.Owner is not { } owner || owner != user && !Privileged(owner) ||
                security.DiscretionaryAcl is not { } acl) throw Access();
            foreach (GenericAce ace in acl)
            {
                if (ace is not QualifiedAce entry) throw Access();
                if (entry.AceQualifier == AceQualifier.AccessAllowed && entry.SecurityIdentifier != user &&
                    !Privileged(entry.SecurityIdentifier) && !entry.SecurityIdentifier.IsWellKnown(WellKnownSidType.CreatorOwnerSid))
                    throw Access();
            }
        }
        finally { LocalFree(descriptor); }
    }

    internal static void RemoveFile(SafeFileHandle parent, string name)
    {
        using var handle = Relative(parent, name, ReadAttributes | Delete, ShareRead, Open, NonDirectoryFile);
        Info(handle);
        MarkForDeletion(handle);
    }

    internal static void MarkForDeletion(SafeFileHandle handle)
    {
        var disposition = new FileDisposition { DeleteFile = 1 };
        if (!SetFileInformationByHandle(handle, 4, ref disposition, 1)) throw FromError(Marshal.GetLastWin32Error());
    }

    internal static string DosPath(SafeFileHandle file) => Normalize(FinalPath(file, 0));

    private static string FinalPath(SafeFileHandle file, uint flags)
    {
        var result = new StringBuilder(512);
        uint length = GetFinalPathNameByHandleW(file, result, (uint)result.Capacity, flags);
        if (length >= result.Capacity && length <= 32768)
        {
            result.EnsureCapacity((int)length);
            length = GetFinalPathNameByHandleW(file, result, (uint)result.Capacity, flags);
        }
        if (length == 0 || length >= result.Capacity) throw Unavailable();
        return result.ToString();
    }

    internal static void EnsureFreeSpace(SafeFileHandle onVolume, long bytes)
    {
        string volumePath = FinalPath(onVolume, 1);
        int end = volumePath.IndexOf('}');
        if (end < 0 || !GetDiskFreeSpaceExW(volumePath[..(end + 1)] + "\\", out ulong free, out _, out _))
            throw Unavailable();
        if ((ulong)bytes > free) throw DiskFull();
    }

    internal static bool IsDirectory(FileInfoNative info) => (info.Attributes & DirectoryAttribute) != 0;
    internal static FileInfoNative Info(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info) || GetFileType(handle) != 1) throw Unavailable();
        if ((info.Attributes & (Reparse | Offline | RecallOnOpen | RecallOnData)) != 0) throw Denied();
        return info;
    }

    internal static byte[] Read(SafeFileHandle verified, long maxBytes, CancellationToken ct)
    {
        var before = Info(verified);
        if (IsDirectory(before)) throw new ClipError("source_unavailable", "A regular local file is required.",
            "Select individual files for snapshots and image imports.");
        long length = before.Length;
        if (length < 0 || length > maxBytes || length > Array.MaxLength) throw Limit();
        using var data = Checked(ReOpenFile(verified, GenericRead, ShareRead, OpenReparsePoint));
        var opened = Info(data);
        if (!before.SameVersion(opened)) throw Unavailable();
        var bytes = GC.AllocateUninitializedArray<byte>((int)length);
        using var stream = new FileStream(data, FileAccess.Read);
        int offset = 0;
        while (offset < bytes.Length)
        {
            ct.ThrowIfCancellationRequested();
            int read = stream.Read(bytes, offset, Math.Min(65536, bytes.Length - offset));
            if (read <= 0) throw Unavailable();
            offset += read;
        }
        ct.ThrowIfCancellationRequested();
        if (stream.ReadByte() != -1 || !before.SameVersion(Info(data))) throw Unavailable();
        return bytes;
    }

    internal static bool Matches(SafeFileHandle parent, string name, byte[] expected, CancellationToken ct)
    {
        using var file = FileForRead(parent, name);
        var before = Info(file);
        if (before.Length != expected.Length || IsDirectory(before)) return false;
        using var data = Checked(ReOpenFile(file, GenericRead, ShareRead, OpenReparsePoint));
        if (!before.SameVersion(Info(data))) return false;
        using var stream = new FileStream(data, FileAccess.Read);
        var buffer = new byte[Math.Min(65536, Math.Max(1, expected.Length))];
        var offset = 0;
        while (offset < expected.Length)
        {
            ct.ThrowIfCancellationRequested();
            var count = stream.Read(buffer, 0, Math.Min(buffer.Length, expected.Length - offset));
            if (count == 0 || !expected.AsSpan(offset, count).SequenceEqual(buffer.AsSpan(0, count))) return false;
            offset += count;
        }
        return stream.ReadByte() == -1 && before.SameVersion(Info(data));
    }

    private static SafeFileHandle Checked(SafeFileHandle handle)
    {
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw FromError(error);
    }

    private static unsafe SafeFileHandle Relative(SafeFileHandle parent, string name, uint access,
        uint share, uint disposition, uint type)
    {
        ValidateName(name);
        bool acquired = false;
        try
        {
            parent.DangerousAddRef(ref acquired);
            fixed (char* text = name)
            {
                var length = checked((ushort)(name.Length * 2));
                var unicode = new UnicodeString { Length = length, MaximumLength = length, Buffer = text };
                var attributes = new ObjectAttributes { Length = (uint)sizeof(ObjectAttributes),
                    Root = parent.DangerousGetHandle(), Name = &unicode, Flags = 0x40 | 0x1000 };
                int status = NtCreateFile(out var result, access | Synchronize, &attributes, out _,
                    IntPtr.Zero, 0, share, disposition,
                    type | OpenReparsePoint | Synchronous | (type == DirectoryFile ? 0 : NoRecall),
                    IntPtr.Zero, 0);
                if (status < 0)
                {
                    result?.Dispose();
                    if (status == unchecked((int)0xC000050B)) throw Denied();
                    throw FromError((int)RtlNtStatusToDosError(status));
                }
                return result!;
            }
        }
        finally { if (acquired) parent.DangerousRelease(); }
    }

    [StructLayout(LayoutKind.Sequential)] internal struct FileInfoNative
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        public readonly long Length => unchecked((long)(((ulong)SizeHigh << 32) | SizeLow));
        public readonly bool SameVersion(FileInfoNative other) => Volume == other.Volume && IndexHigh == other.IndexHigh &&
            IndexLow == other.IndexLow && SizeHigh == other.SizeHigh && SizeLow == other.SizeLow &&
            WriteLow == other.WriteLow && WriteHigh == other.WriteHigh;
    }
    [StructLayout(LayoutKind.Sequential)] private unsafe struct UnicodeString
    { public ushort Length, MaximumLength; public char* Buffer; }
    [StructLayout(LayoutKind.Sequential)] private unsafe struct ObjectAttributes
    { public uint Length; public IntPtr Root; public UnicodeString* Name; public uint Flags; public IntPtr Security, Quality; }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatus { public IntPtr Status; public nuint Information; }
    [StructLayout(LayoutKind.Sequential)] private struct FileDisposition { public byte DeleteFile; }
    // FILE_RENAME_INFORMATION without its trailing WCHAR array. The name starts right after
    // FileNameLength and needs no terminator.
    [StructLayout(LayoutKind.Sequential)] private struct RenameHeader
    { public uint ReplaceIfExists; public IntPtr RootDirectory; public uint FileNameLength; }
    private const int FileRenameInformation = 10;

    [DllImport("ntdll.dll")]
    private static extern unsafe int NtQueryInformationFile(SafeFileHandle handle, out IoStatus status,
        void* information, uint length, int informationClass);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern unsafe int NtSetInformationFile(SafeFileHandle handle, out IoStatus status,
        void* information, uint length, int informationClass);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string name, [Out] char[] result, uint capacity);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint disposition, uint attributes, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle ReOpenFile(SafeFileHandle file, uint access, uint share, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder name, uint capacity, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoNative info);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(SafeFileHandle file);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref FileDisposition data, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushFileBuffers(SafeFileHandle file);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong available, out ulong total, out ulong free);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, uint kind, uint securityInformation,
        out IntPtr owner, IntPtr group, out IntPtr dacl, IntPtr sacl, out IntPtr securityDescriptor);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern unsafe int NtCreateFile(out SafeFileHandle file, uint access, ObjectAttributes* attributes,
        out IoStatus io, IntPtr size, uint fileAttributes, uint share, uint disposition, uint options, IntPtr ea, uint eaSize);
    [DllImport("ntdll.dll", ExactSpelling = true)] private static extern uint RtlNtStatusToDosError(int status);
}
