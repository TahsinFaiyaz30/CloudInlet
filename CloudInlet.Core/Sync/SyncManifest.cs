using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CloudInlet.Core.Sync;

public sealed record SyncEntry(string RelativePath, CloudObject Remote, long LocalSize, DateTimeOffset LocalWriteUtc)
{
    // A verified immutable cloud version is durable independently of Explorer metadata.
    // Pending marking never certifies the current local bytes as clean.
    public bool NativeMarkPending { get; init; }
}
public sealed record SyncDirectoryEntry(string RelativePath, CloudObject Remote);

public sealed partial class SyncManifest
{
    private readonly string _connectionString;
    public SyncManifest(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; CREATE TABLE IF NOT EXISTS files (path TEXT PRIMARY KEY COLLATE NOCASE, remote TEXT NOT NULL, local_size INTEGER NOT NULL, local_write TEXT NOT NULL); CREATE TABLE IF NOT EXISTS directories (path TEXT PRIMARY KEY COLLATE NOCASE, remote TEXT NOT NULL); CREATE TABLE IF NOT EXISTS pending_native_marks (path TEXT PRIMARY KEY COLLATE NOCASE); CREATE TABLE IF NOT EXISTS registration_recovery (path TEXT PRIMARY KEY COLLATE NOCASE); CREATE TABLE IF NOT EXISTS local_root_identity (id INTEGER PRIMARY KEY, identity TEXT NOT NULL); CREATE TABLE IF NOT EXISTS inventory_stamp (id INTEGER PRIMARY KEY, scope TEXT NOT NULL); CREATE TABLE IF NOT EXISTS local_inventory (path TEXT PRIMARY KEY COLLATE NOCASE, data TEXT); CREATE TABLE IF NOT EXISTS local_changes (path TEXT PRIMARY KEY COLLATE NOCASE); CREATE TABLE IF NOT EXISTS trash_requests (scope TEXT NOT NULL, path TEXT NOT NULL, object_key TEXT NOT NULL, version TEXT NOT NULL, item TEXT NOT NULL, PRIMARY KEY(scope,object_key,version)); CREATE TABLE IF NOT EXISTS kept_local (path TEXT PRIMARY KEY COLLATE NOCASE); CREATE TABLE IF NOT EXISTS stopped_items (path TEXT PRIMARY KEY COLLATE NOCASE); CREATE TABLE IF NOT EXISTS change_checkpoint (id INTEGER PRIMARY KEY, scope TEXT NOT NULL, cursor TEXT NOT NULL, checked_at INTEGER NOT NULL);";
        command.CommandText += """
            CREATE TABLE IF NOT EXISTS folder_moves (
                scope TEXT NOT NULL, source TEXT NOT NULL COLLATE NOCASE,
                version TEXT NOT NULL, target TEXT NOT NULL, PRIMARY KEY(scope,source)
            );
            CREATE TABLE IF NOT EXISTS pending_removals (
                scope TEXT NOT NULL, item TEXT NOT NULL COLLATE NOCASE,
                version TEXT NOT NULL, intent TEXT NOT NULL, PRIMARY KEY(scope,item)
            );
            """;
        command.ExecuteNonQuery();
    }

    internal void BindLocalRoot(string identity)
    {
        using var db=Open(); using var transaction=db.BeginTransaction();
        using var command=db.CreateCommand(); command.Transaction=transaction;
        command.CommandText="SELECT identity FROM local_root_identity WHERE id=1";
        var previous=command.ExecuteScalar() as string;
        if(previous==identity) return;
        if(previous is not null)
        {
            // The directory at this path was replaced. Missing files here cannot prove a cloud deletion.
            command.CommandText="INSERT OR IGNORE INTO registration_recovery(path) SELECT 'F:' || path FROM files; " +
                "INSERT OR IGNORE INTO registration_recovery(path) SELECT 'D:' || path FROM directories; " +
                "DELETE FROM trash_requests; DELETE FROM pending_removals; DELETE FROM folder_moves; DELETE FROM kept_local; DELETE FROM inventory_stamp; DELETE FROM local_changes; DELETE FROM change_checkpoint;";
            command.ExecuteNonQuery();
        }
        command.CommandText="INSERT OR REPLACE INTO local_root_identity(id,identity) VALUES(1,$identity)";
        command.Parameters.AddWithValue("$identity",identity);command.ExecuteNonQuery();transaction.Commit();
    }

    internal (string Cursor, DateTimeOffset Checked)? ChangeCheckpoint(string scope)
    {
        using var db=Open();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT cursor,checked_at FROM change_checkpoint WHERE id=1 AND scope=$s"; cmd.Parameters.AddWithValue("$s",scope);
        using var reader=cmd.ExecuteReader();
        return reader.Read() ? (reader.GetString(0),DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1))) : null;
    }
    internal void SaveChangeCheckpoint(string scope,string cursor,DateTimeOffset checkedAt)
    {
        using var db=Open();using var cmd=db.CreateCommand();
        cmd.CommandText="INSERT OR REPLACE INTO change_checkpoint(id,scope,cursor,checked_at) VALUES(1,$s,$c,$t)";
        cmd.Parameters.AddWithValue("$s",scope);cmd.Parameters.AddWithValue("$c",cursor);cmd.Parameters.AddWithValue("$t",checkedAt.ToUnixTimeMilliseconds());cmd.ExecuteNonQuery();
    }
    internal void InvalidateInventory()
    {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM inventory_stamp"; cmd.ExecuteNonQuery();
    }
    internal bool RestoreInventory(string scope, Action<string,string?> add)
    {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT scope FROM inventory_stamp WHERE id=1";
        if (!Equals(cmd.ExecuteScalar(),scope)) return false;
        cmd.CommandText = "SELECT path,data FROM local_inventory";
        using var reader = cmd.ExecuteReader();
        while(reader.Read()) add(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
        return true;
    }
    internal string[] StoppedItems()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT path FROM stopped_items";
        using var reader = cmd.ExecuteReader();
        var paths = new List<string>();
        while (reader.Read()) paths.Add(reader.GetString(0));
        return paths.ToArray();
    }

    internal void SetStopped(string path, bool stopped)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = stopped ? "INSERT OR IGNORE INTO stopped_items(path) VALUES($path)" :
            "DELETE FROM stopped_items WHERE path=$path";
        cmd.Parameters.AddWithValue("$path", path);
        cmd.ExecuteNonQuery();
    }

    internal string[] PendingLocalChanges()
    {
        using var db=Open(); using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT path FROM local_changes"; using var reader=cmd.ExecuteReader();
        var paths=new List<string>(); while(reader.Read()) paths.Add(reader.GetString(0)); return paths.ToArray();
    }
    internal void JournalChanges(IReadOnlyList<string> paths)
    {
        using var db = Open(); using var tx=db.BeginTransaction(); using var cmd=db.CreateCommand(); cmd.Transaction=tx;
        cmd.CommandText="INSERT OR IGNORE INTO local_changes(path) VALUES($p)";
        var key=cmd.Parameters.Add("$p",SqliteType.Text);
        foreach(var path in paths) { key.Value=path; cmd.ExecuteNonQuery(); }
        tx.Commit();
    }
    internal void SaveInventory(string scope, bool replace, IEnumerable<(string Path,string? Data,bool Exists)> rows,
        IEnumerable<string>? outstanding = null)
    {
        using var db=Open(); using var tx=db.BeginTransaction(); using var cmd=db.CreateCommand(); cmd.Transaction=tx;
        if(replace) { cmd.CommandText="DELETE FROM local_inventory"; cmd.ExecuteNonQuery(); }
        var key=cmd.Parameters.Add("$p",SqliteType.Text); var value=cmd.Parameters.Add("$v",SqliteType.Text);
        foreach(var row in rows)
        {
            cmd.CommandText=row.Exists ? "INSERT OR REPLACE INTO local_inventory(path,data) VALUES($p,$v)" : "DELETE FROM local_inventory WHERE path=$p";
            key.Value=row.Path; value.Value=(object?)row.Data ?? DBNull.Value; cmd.ExecuteNonQuery();
        }
        cmd.Parameters.Clear();
        cmd.CommandText="INSERT OR REPLACE INTO inventory_stamp(id,scope) VALUES(1,$s); DELETE FROM local_changes";
        cmd.Parameters.AddWithValue("$s",scope); cmd.ExecuteNonQuery();
        // Acknowledging Windows and advancing a connector cursor must never strand a
        // failed transfer or a review. Publish the new baseline and its exceptions together.
        if (outstanding is not null)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = "INSERT OR IGNORE INTO local_changes(path) VALUES($path)";
            var path = cmd.Parameters.Add("$path", SqliteType.Text);
            foreach (var item in outstanding) { path.Value = item; cmd.ExecuteNonQuery(); }
        }
        tx.Commit();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    /// <summary>Commit before registering a missing native root. Windows package removal can
    /// remove its online-only placeholders; absence must not become a cloud deletion on restart.</summary>
    public void PrepareForNewRegistration()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Re-registration can remove placeholders, but a previously recorded deletion
        // is still valid on the same physical root. BindLocalRoot clears it on replacement.
        command.CommandText = "DELETE FROM inventory_stamp; DELETE FROM folder_moves; INSERT OR IGNORE INTO registration_recovery(path) SELECT 'F:' || path FROM files; INSERT OR IGNORE INTO registration_recovery(path) SELECT 'D:' || path FROM directories;";
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public HashSet<string> ReadRegistrationRecovery()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT path FROM registration_recovery";
        using var reader = command.ExecuteReader();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) paths.Add(reader.GetString(0));
        return paths;
    }

    public void CompleteRegistrationRecovery(string path, bool directory = false)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM registration_recovery WHERE path=$path";
        command.Parameters.AddWithValue("$path", (directory ? "D:" : "F:") + path);
        command.ExecuteNonQuery();
    }

    public IReadOnlyDictionary<string, SyncEntry> ReadAll(string? onlyPath = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT f.path,f.remote,f.local_size,f.local_write,EXISTS(SELECT 1 FROM pending_native_marks AS p WHERE p.path=f.path) FROM files AS f";
        if (onlyPath is not null) { command.CommandText += " WHERE f.path=$path"; command.Parameters.AddWithValue("$path", onlyPath); }
        using var reader = command.ExecuteReader();
        var entries = new Dictionary<string, SyncEntry>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            var path = reader.GetString(0);
            entries.Add(path, new(path, JsonSerializer.Deserialize<CloudObject>(reader.GetString(1))
                ?? throw new InvalidDataException("Sync state could not be read."), reader.GetInt64(2),
                DateTimeOffset.Parse(reader.GetString(3), System.Globalization.CultureInfo.InvariantCulture))
                { NativeMarkPending = reader.GetBoolean(4) });
        }
        return entries;
    }

    // Repair stale display paths only. Preserve the verified, case-sensitive remote
    // key and every checkpoint, including pending placeholder registrations.
    internal void RefreshLocalSpelling(IEnumerable<string> files, IEnumerable<string> folders,
        IReadOnlyDictionary<string, SyncEntry> baseline, IReadOnlyDictionary<string, SyncDirectoryEntry> directories)
    {
        var changes = files.Where(p => baseline.TryGetValue(p, out var row) && row.RelativePath != p)
            .Select(p => (Path: p, Previous: baseline[p].RelativePath, Folder: false))
            .Concat(folders.Where(p => directories.TryGetValue(p, out var row) && row.RelativePath != p)
                .Select(p => (Path: p, Previous: directories[p].RelativePath, Folder: true))).ToArray();
        if (changes.Length == 0) return;
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        var key = command.Parameters.Add("$path", SqliteType.Text);
        var previous = command.Parameters.Add("$previous", SqliteType.Text);
        foreach (var change in changes)
        {
            key.Value = change.Path;
            previous.Value = change.Previous;
            // SQLite NOCASE only folds ASCII. Match the saved spelling and keep the
            // related Windows registration records together for Unicode names.
            command.CommandText = change.Folder
                ? "UPDATE directories SET path=$path WHERE path=$previous; " +
                  "UPDATE registration_recovery SET path='D:' || $path WHERE path='D:' || $previous"
                : "UPDATE files SET path=$path WHERE path=$previous; " +
                  "UPDATE pending_native_marks SET path=$path WHERE path=$previous; " +
                  "UPDATE registration_recovery SET path='F:' || $path WHERE path='F:' || $previous";
            command.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void Put(SyncEntry entry)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO files(path,remote,local_size,local_write) VALUES($path,$remote,$size,$write) ON CONFLICT(path) DO UPDATE SET path=excluded.path,remote=$remote,local_size=$size,local_write=$write; DELETE FROM pending_native_marks WHERE path=$path; DELETE FROM registration_recovery WHERE path='F:' || $path;" +
            (entry.NativeMarkPending ? " INSERT INTO pending_native_marks(path) VALUES($path);" : "");
        command.Parameters.AddWithValue("$path", entry.RelativePath);
        command.Parameters.AddWithValue("$remote", JsonSerializer.Serialize(entry.Remote));
        command.Parameters.AddWithValue("$size", entry.LocalSize);
        command.Parameters.AddWithValue("$write", entry.LocalWriteUtc.ToString("O"));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    // Only an explicit, identity-checked Cloud Files notification may enqueue a
    // request. The path is for Activity. It is never used to resolve a new version.
    internal void SetTrashRequest(string scope, string path, CloudObject item, bool add)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = add
            ? "INSERT OR IGNORE INTO trash_requests(scope,path,object_key,version,item) VALUES($scope,$path,$key,$id,$item)"
            : "DELETE FROM trash_requests WHERE scope=$scope AND object_key=$key AND version=$id";
        cmd.Parameters.AddWithValue("$scope", scope);
        cmd.Parameters.AddWithValue("$key", item.Key);
        cmd.Parameters.AddWithValue("$id", item.FileId);
        if (add)
        {
            cmd.Parameters.AddWithValue("$path", path);
            cmd.Parameters.AddWithValue("$item", JsonSerializer.Serialize(item));
        }
        cmd.ExecuteNonQuery();
    }

    internal List<(string Path, CloudObject File)> TrashRequests(string scope)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT path,item,object_key,version FROM trash_requests WHERE scope=$scope ORDER BY rowid";
        cmd.Parameters.AddWithValue("$scope", scope);
        using var rows = cmd.ExecuteReader();
        var result = new List<(string, CloudObject)>();
        while (rows.Read())
        {
            var file = JsonSerializer.Deserialize<CloudObject>(rows.GetString(1));
            if (file is not { IsTrashPlaceholder: true, Action: "upload" } ||
                file.Key != rows.GetString(2) || file.FileId != rows.GetString(3))
                throw new InvalidDataException("A pending cloud Trash request is damaged.");
            result.Add((rows.GetString(0), file));
        }
        return result;
    }

    internal HashSet<string> KeptLocal()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT path FROM kept_local";
        using var rows = cmd.ExecuteReader();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (rows.Read()) paths.Add(rows.GetString(0));
        return paths;
    }

    internal void ReleaseLocal(string path)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM kept_local WHERE path=$path";
        cmd.Parameters.AddWithValue("$path", path);
        cmd.ExecuteNonQuery();
    }

    public void Remove(string path) => Remove(path, null);
    internal void Remove(string path, string? keepLocal)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (keepLocal is not null) command.Parameters.AddWithValue("$keep", keepLocal);
        command.CommandText = (keepLocal is not null ? "INSERT OR IGNORE INTO kept_local(path) VALUES($keep); " : "") +
            "DELETE FROM files WHERE path=$path; DELETE FROM pending_native_marks WHERE path=$path; DELETE FROM registration_recovery WHERE path='F:' || $path";
        command.Parameters.AddWithValue("$path", path);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public IReadOnlyDictionary<string, SyncDirectoryEntry> ReadDirectories()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT path,remote FROM directories";
        using var reader = command.ExecuteReader();
        var entries = new Dictionary<string, SyncDirectoryEntry>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            var path = reader.GetString(0);
            entries.Add(path, new(path, JsonSerializer.Deserialize<CloudObject>(reader.GetString(1))
                ?? throw new InvalidDataException("Directory sync state could not be read.")));
        }
        return entries;
    }

    public void PutDirectory(SyncDirectoryEntry entry)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO directories(path,remote) VALUES($path,$remote) ON CONFLICT(path) DO UPDATE SET path=excluded.path,remote=$remote; DELETE FROM registration_recovery WHERE path='D:' || $path";
        command.Parameters.AddWithValue("$path", entry.RelativePath);
        command.Parameters.AddWithValue("$remote", JsonSerializer.Serialize(entry.Remote));
        command.ExecuteNonQuery();
    }

    public void RemoveDirectory(string path) => RemoveDirectory(path, null);
    internal void RemoveDirectory(string path, string? hold)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        if (hold is not null) command.Parameters.AddWithValue("$hold", hold);
        command.CommandText = (hold is not null ? "INSERT OR IGNORE INTO kept_local(path) VALUES($hold); " : "") +
            "DELETE FROM directories WHERE path=$path; DELETE FROM registration_recovery WHERE path='D:' || $path";
        command.Parameters.AddWithValue("$path", path);
        command.ExecuteNonQuery();
        transaction.Commit();
    }
}
