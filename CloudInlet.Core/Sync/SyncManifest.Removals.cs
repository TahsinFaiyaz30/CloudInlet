using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CloudInlet.Core.Sync;

// Evidence of a reviewed version, never a command to delete everything under a prefix.
// Every replay goes back through inventory, local absence, exclusion and version checks.
internal sealed record RemovalIntent(string Item, string Key, string Version, string? Folder,
    Guid Batch, string Anchor, bool Permanent, bool Approved)
{
    public string Path => Item[2..];
    public bool Directory => Item.StartsWith("D:", StringComparison.Ordinal);
    public bool Matches(CloudObject file, bool permanent) =>
        file.Action == "upload" && Key == file.Key && Version == file.FileId && Permanent == permanent;
}

public sealed partial class SyncManifest
{
    internal List<(string Source, string Version, string Target)> FolderMoves(string scope)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT source, version, target FROM folder_moves WHERE scope=$scope";
        cmd.Parameters.AddWithValue("$scope", scope);
        using var reader = cmd.ExecuteReader();
        var entries = new List<(string, string, string)>();
        while (reader.Read()) entries.Add((PathRules.ValidateRelative(reader.GetString(0)),
            reader.GetString(1), PathRules.ValidateRelative(reader.GetString(2))));
        return entries;
    }

    internal void SaveFolderMoves(string scope, IEnumerable<(string Source, string Version, string? Target)> updates)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$scope", scope);
        var source = cmd.Parameters.Add("$source", SqliteType.Text);
        var version = cmd.Parameters.Add("$version", SqliteType.Text);
        var target = cmd.Parameters.Add("$target", SqliteType.Text);
        foreach (var entry in updates)
        {
            cmd.CommandText = entry.Target is null ?
                "DELETE FROM folder_moves WHERE scope=$scope AND source=$source AND version=$version" :
                "INSERT OR REPLACE INTO folder_moves(scope,source,version,target) VALUES($scope,$source,$version,$target)";
            source.Value = entry.Source;
            version.Value = entry.Version;
            target.Value = entry.Target ?? "";
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    internal Dictionary<string, RemovalIntent> ReadRemovals(string scope)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT item, version, intent FROM pending_removals WHERE scope=$scope";
        cmd.Parameters.AddWithValue("$scope", scope);
        using var reader = cmd.ExecuteReader();
        var result = new Dictionary<string, RemovalIntent>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            var entry = JsonSerializer.Deserialize<RemovalIntent>(reader.GetString(2));
            if (entry is null || entry.Item != reader.GetString(0) || entry.Version != reader.GetString(1) ||
                !(entry.Directory || entry.Item.StartsWith("F:", StringComparison.Ordinal)) || entry.Batch == Guid.Empty ||
                PathRules.ValidateRelative(entry.Path) != entry.Path || PathRules.ValidateRelative(entry.Anchor) != entry.Anchor ||
                entry.Folder is { } folder && (entry.Anchor != folder ||
                    !(entry.Directory && entry.Path == folder || entry.Path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException("The saved removal could not be verified.");
            result.Add(entry.Item, entry);
        }
        return result;
    }

    internal void SaveRemovals(string scope, IReadOnlyCollection<RemovalIntent> plan, IReadOnlyCollection<string> discard)
    {
        if (plan.Count == 0 && discard.Count == 0) return;
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$scope", scope);
        var item = cmd.Parameters.Add("$item", SqliteType.Text);
        cmd.CommandText = "DELETE FROM pending_removals WHERE scope=$scope AND item=$item";
        foreach (var stale in discard) { item.Value = stale; cmd.ExecuteNonQuery(); }
        cmd.CommandText = "INSERT OR REPLACE INTO pending_removals(scope,item,version,intent) VALUES($scope,$item,$version,$intent)";
        var version = cmd.Parameters.Add("$version", SqliteType.Text);
        var intent = cmd.Parameters.Add("$intent", SqliteType.Text);
        foreach (var entry in plan)
        {
            item.Value = entry.Item;
            version.Value = entry.Version;
            intent.Value = JsonSerializer.Serialize(entry);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // With the sync cycle gate held, retire only confirmed versions. The checkpoint
    // and its baseline always survive or disappear together, including on power loss.
    internal void CompleteRemovals(string scope, IReadOnlyCollection<RemovalIntent> confirmed)
    {
        if (confirmed.Count == 0) return;
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM pending_removals WHERE scope=$scope AND item=$item AND version=$version;
            DELETE FROM files WHERE path=$path AND $directory=0;
            DELETE FROM pending_native_marks WHERE path=$path AND $directory=0;
            DELETE FROM directories WHERE path=$path AND $directory=1;
            DELETE FROM registration_recovery WHERE path=$item;
            """;
        cmd.Parameters.AddWithValue("$scope", scope);
        var item = cmd.Parameters.Add("$item", SqliteType.Text);
        var path = cmd.Parameters.Add("$path", SqliteType.Text);
        var version = cmd.Parameters.Add("$version", SqliteType.Text);
        var directory = cmd.Parameters.Add("$directory", SqliteType.Integer);
        foreach (var entry in confirmed)
        {
            item.Value = entry.Item;
            path.Value = entry.Path;
            version.Value = entry.Version;
            directory.Value = entry.Directory ? 1 : 0;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
