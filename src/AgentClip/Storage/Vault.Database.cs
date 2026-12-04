using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace AgentClip;

internal sealed partial class Vault
{
    private const int Version = 1;
    private const int ReceiptLimit = 16_384;
    private const int SlotLimit = 32_768;
    private const int AliasLimit = 128;
    private static readonly byte[] Entropy = "AgentClipboard/v1/CurrentUser"u8.ToArray();
    private readonly Policy policy;
    private readonly string connectionString;
    private readonly byte[] authKey;

    internal Vault(Policy p)
    {
        policy = p;
        connectionString = new SqliteConnectionStringBuilder {
            DataSource = Path.Combine(Path.GetFullPath(p.DataDir), "vault.sqlite3"),
            ForeignKeys = true, Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 2
        }.ToString();
        authKey = Guard(() => {
            PrepareDirectory(p.DataDir);
            using var c = Open();
            using var probe = Statement(c, null, "PRAGMA user_version");
            var version = Convert.ToInt32(probe.ExecuteScalar());
            if (version != Version)
                Migrate(c);
            using var journal = Statement(c, null, "PRAGMA journal_mode=WAL");
            if (!string.Equals(journal.ExecuteScalar() as string, "wal", StringComparison.OrdinalIgnoreCase))
                throw new ClipError("vault_unavailable", "The vault could not enable write-ahead logging.", "Use a private directory on a local disk.");
            EnsureSlotHistory(c);
            Exec(c, null, """
                CREATE TABLE IF NOT EXISTS folder_grants(
                  workspace TEXT NOT NULL, access TEXT NOT NULL, name TEXT NOT NULL,
                  token TEXT NOT NULL, folder BLOB NOT NULL, identity TEXT NOT NULL,
                  PRIMARY KEY(workspace,access,name))
                """);
            using var key = Statement(c, null, "SELECT value FROM settings WHERE name='auth_key'");
            if (key.ExecuteScalar() is not byte[] wrapped)
                throw new ClipError("key_unavailable", "The vault authentication key is missing.", "Restore the complete vault from a trusted backup.");
            var plain = Unwrap(wrapped);
            if (plain.Length != 32)
                throw new ClipError("key_unavailable", "The vault authentication key is invalid.", "Restore the complete vault from a trusted backup.");
            return plain;
        });
    }

    internal SqliteConnection Open() => Guard(() => {
        var c = new SqliteConnection(connectionString);
        try
        {
            c.Open();
            Exec(c, null, "PRAGMA synchronous=NORMAL");
            return c;
        }
        catch { c.Dispose(); throw; }
    });

    private static void PrepareDirectory(string path)
    {
        string full = Path.GetFullPath(path);
        DirectoryInfo dir = new(full);
        var user = WindowsIdentity.GetCurrent().User ?? throw new UnauthorizedAccessException();
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var creator = new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null);
        // A caller-specified existing directory may contain other data. Verify its ACL without changing it.
        if (!dir.Exists)
        {
            if (dir.Parent is null) throw new UnauthorizedAccessException();
            Directory.CreateDirectory(dir.Parent.FullName);
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { user, system })
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
            dir.Create(security);
        }
        dir.Refresh();
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException();
        var acl = dir.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        var owner = acl.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner != user && owner != admins && owner != system)
            throw new UnauthorizedAccessException();
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            var sid = (SecurityIdentifier)rule.IdentityReference;
            if (sid != user && sid != system && sid != admins && sid != creator)
                throw new UnauthorizedAccessException();
        }
        foreach (string suffix in new[] { "", "-journal", "-wal", "-shm" })
        {
            string file = Path.Combine(full, "vault.sqlite3" + suffix);
            if (File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException();
        }
    }

    private static void Migrate(SqliteConnection c)
    {
        // The revision check is repeated after acquiring the write lock to serialize first launch.
        using var tx = c.BeginTransaction(deferred: false);
        long version = Number(c, tx, "PRAGMA user_version");
        if (version == Version) { tx.Commit(); return; }
        if (version != 0)
            throw new ClipError("vault_version", "This vault uses an unsupported database version.", "Use a compatible release or restore a backup to a separate directory.");
        if (Number(c, tx, "SELECT count(*) FROM sqlite_master WHERE name NOT LIKE 'sqlite_%'") != 0)
            throw new ClipError("vault_corrupt", "The unversioned database contains existing objects.", "Inspect a backup before choosing a new private data directory.");
        using var create = Statement(c, tx, """
            CREATE TABLE settings(name TEXT PRIMARY KEY,value BLOB NOT NULL);
            CREATE TABLE clips(
              k INTEGER PRIMARY KEY AUTOINCREMENT, workspace TEXT NOT NULL, id TEXT NOT NULL UNIQUE,
              created INTEGER NOT NULL, unbound_since INTEGER, mask INTEGER NOT NULL,
              native_bytes INTEGER NOT NULL, snapshot_bytes INTEGER NOT NULL,
              width INTEGER,height INTEGER,file_count INTEGER NOT NULL,file_mode TEXT,
              formats TEXT NOT NULL,partial INTEGER NOT NULL,cloud_restricted INTEGER NOT NULL,
              UNIQUE(workspace,k));
            CREATE INDEX clips_workspace ON clips(workspace,k);
            CREATE INDEX clips_history ON clips(workspace,unbound_since,k) WHERE unbound_since IS NOT NULL;
            CREATE TABLE slots(workspace TEXT NOT NULL,name TEXT NOT NULL,k INTEGER NOT NULL,
              PRIMARY KEY(workspace,name),FOREIGN KEY(workspace,k) REFERENCES clips(workspace,k));
            CREATE INDEX slots_clip ON slots(workspace,k,name);
            CREATE TABLE parts(k INTEGER NOT NULL REFERENCES clips(k) ON DELETE CASCADE,
              kind TEXT NOT NULL,ordinal INTEGER NOT NULL,value BLOB NOT NULL,PRIMARY KEY(k,kind,ordinal));
            CREATE TABLE receipts(workspace TEXT NOT NULL,token BLOB NOT NULL,args BLOB NOT NULL,
              expires INTEGER NOT NULL,receipt BLOB NOT NULL,PRIMARY KEY(workspace,token));
            CREATE INDEX receipts_expires ON receipts(expires);
            CREATE TABLE watchers(session TEXT PRIMARY KEY,workspace TEXT NOT NULL,station TEXT NOT NULL,
              pid INTEGER NOT NULL,birth INTEGER NOT NULL,nonce TEXT NOT NULL,stopped INTEGER NOT NULL,
              captured INTEGER NOT NULL,skipped INTEGER NOT NULL,busy INTEGER NOT NULL,oversize INTEGER NOT NULL);
            CREATE TABLE file_leases(id TEXT PRIMARY KEY,workspace TEXT NOT NULL,clip_id TEXT NOT NULL,
              station TEXT NOT NULL,bytes INTEGER NOT NULL CHECK(bytes>=0),expires INTEGER NOT NULL,
              state TEXT NOT NULL CHECK(state IN ('preparing','ready','cleaning')),fence TEXT NOT NULL,manifest BLOB NOT NULL);
            CREATE INDEX file_leases_gc ON file_leases(station,expires);
            CREATE INDEX file_leases_clip ON file_leases(workspace,clip_id);
            PRAGMA user_version=1;
            """);
        create.ExecuteNonQuery();
        var key = RandomNumberGenerator.GetBytes(32);
        try { Exec(c, tx, "INSERT INTO settings VALUES('auth_key',$key)", ("$key", Wrap(key))); }
        finally { CryptographicOperations.ZeroMemory(key); }
        tx.Commit();
    }

    private static byte[] Wrap(byte[] value) => ProtectedData.Protect(value, Entropy, DataProtectionScope.CurrentUser);
    private static byte[] Unwrap(byte[] value) => ProtectedData.Unprotect(value, Entropy, DataProtectionScope.CurrentUser);

    private byte[] Mac(string domain, string value)
    {
        using var h = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, authKey);
        h.AppendData(Encoding.UTF8.GetBytes(domain));
        h.AppendData([0]);
        h.AppendData(Encoding.UTF8.GetBytes(policy.Workspace));
        h.AppendData([0]);
        h.AppendData(Encoding.UTF8.GetBytes(value));
        return h.GetHashAndReset();
    }

    internal static SqliteCommand Statement(SqliteConnection c, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = c.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    internal static long Number(SqliteConnection c, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var cmd = Statement(c, tx, sql, parameters);
        var value = cmd.ExecuteScalar();
        return value == null || value is DBNull ? 0 : Convert.ToInt64(value);
    }

    private static int Exec(SqliteConnection c, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var cmd = Statement(c, tx, sql, parameters);
        return cmd.ExecuteNonQuery();
    }

    private static string Iso(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("O");
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private long Cutoff(long now) => now - (long)policy.HistoryDays * 86_400_000;
    private static ClipError Missing() => new("clip_not_found", "This clip is unavailable in the active workspace.", "Check the slot, workspace and history retention with clip_list.");
    private static ClipError Limit(string message) => new("quota_exceeded", message, "Release unused clips or increase the appropriate limit at launch.");

    internal static T Guard<T>(Func<T> work)
    {
        try { return work(); }
        catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6)
        { throw new ClipError("storage_busy", "The vault is busy with another transaction.", "Retry the operation after the other writer finishes.", true); }
        catch (SqliteException e) when (e.SqliteErrorCode == 13)
        { throw new ClipError("disk_full", "The vault volume has insufficient space.", "Free space on the local vault volume and retry."); }
        catch (SqliteException e) when (e.SqliteErrorCode is 11 or 26)
        { throw new ClipError("vault_corrupt", "SQLite could not read a valid vault database.", "Preserve the database and restore a backup to a separate directory."); }
        catch (SqliteException)
        { throw new ClipError("storage_error", "The vault database operation failed.", "Check private directory access and available disk space."); }
        catch (CryptographicException)
        { throw new ClipError("key_unavailable", "Windows could not protect or recover vault data for this account.", "Use the original Windows user profile and check its DPAPI keys."); }
        catch (IOException e) when ((e.HResult & 0xffff) is 112 or 39)
        { throw new ClipError("disk_full", "The local volume is full.", "Free disk space and retry."); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { throw new ClipError("vault_unavailable", "The private vault directory is unavailable or has unsuitable permissions.", "Choose a new private local data directory owned by the current Windows user."); }
    }
}
