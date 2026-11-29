using System.Text.Json;
using CloudInlet.Connectors;
using CloudInlet.Core.Sync;
using Microsoft.Data.Sqlite;

namespace CloudInlet.Core.Transfers;

public sealed record CloudPurgeResult(long Removed, long Unconfirmed, string? FirstIssue);

/// <summary>A private, temporary inventory of exactly the versions shown for confirmation. Only metadata is stored.</summary>
public sealed class CloudPurgePreview : IDisposable
{
    private readonly SqliteConnection _db = new("Data Source=;Pooling=False");
    private int _started;
    public TransferLocation Location { get; }
    public long Count { get; private set; }
    public long Bytes { get; private set; }
    public long Protected { get; private set; }

    public bool IncludesVersions { get; }
    private CloudPurgePreview(TransferLocation location, bool includeVersions)
    {
        Location = location;
        IncludesVersions = includeVersions;
        _db.Open();
        using var schema = _db.CreateCommand();
        schema.CommandText = "CREATE TABLE candidates (id TEXT NOT NULL UNIQUE, path TEXT NOT NULL, entry TEXT NOT NULL); CREATE TABLE pages (cursor TEXT PRIMARY KEY);";
        if (!includeVersions) schema.CommandText += " CREATE UNIQUE INDEX current_path ON candidates(path);";
        schema.ExecuteNonQuery();
    }

    public static async Task<CloudPurgePreview> CreateAsync(ITransferEndpoint endpoint, IReadOnlyList<CloudPurgeRule> rules,
        Func<TransferEntry, bool> protectedByBackup, CancellationToken token, bool includeVersions = false)
    {
        TransferValidation.ValidateLocation(endpoint.Location);
        if (endpoint.Location.Provider == "local" || endpoint is not IConnectorPurgeEndpoint purge)
            throw new NotSupportedException("This connector does not support cloud purge.");
        if (PathRules.IsExcluded(endpoint.Location.Path, Array.Empty<string>()))
            throw new InvalidOperationException("CloudInlet recovery and transfer metadata are protected from purge.");
        if (rules.Count is 0 or > 4096) throw new InvalidDataException("Add at least one purge rule (up to 4,096).");
        var matches = rules.Distinct().Select(rule => rule.Compile()).ToArray();
        var history = endpoint as IConnectorVersionPurgeEndpoint;
        if (includeVersions && history is null) throw new NotSupportedException("This connector cannot purge retained versions.");
        var preview = new CloudPurgePreview(endpoint.Location, includeVersions);
        try
        {
            string? cursor = null;
            do
            {
                token.ThrowIfCancellationRequested();
                var page = includeVersions ? await history!.DiscoverVersionsAsync(cursor, token).ConfigureAwait(false)
                    : await endpoint.DiscoverAsync(cursor, token).ConfigureAwait(false);
                if (page.Entries.Count > 10_000 || page.NextCursor is { Length: > 1_048_576 })
                    throw new InvalidDataException("The connector returned an invalid purge preview page.");
                using var transaction = preview._db.BeginTransaction();
                using var insert = preview._db.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO candidates(id,path,entry) VALUES($id,$path,$entry)";
                var id = insert.Parameters.Add("$id", SqliteType.Text);
                var path = insert.Parameters.Add("$path", SqliteType.Text);
                var json = insert.Parameters.Add("$entry", SqliteType.Text);
                foreach (var entry in page.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.IsFolder && !purge.SupportsFolderMarkers) continue;
                    var relative = entry.RelativePath.TrimEnd('/');
                    if (PathRules.IsExcluded(relative, Array.Empty<string>()) || !matches.Any(match => match(relative, entry.IsFolder))) continue;
                    TransferValidation.ValidateEntry(entry);
                    if (protectedByBackup(entry)) { preview.Protected++; continue; }
                    id.Value = entry.Id; path.Value = relative; json.Value = JsonSerializer.Serialize(entry);
                    insert.ExecuteNonQuery();
                    preview.Count++; preview.Bytes = checked(preview.Bytes + entry.Size);
                }
                if (page.NextCursor is { } next)
                {
                    using var seen = preview._db.CreateCommand();
                    seen.Transaction = transaction; seen.CommandText = "INSERT INTO pages(cursor) VALUES($cursor)";
                    seen.Parameters.AddWithValue("$cursor", next); seen.ExecuteNonQuery();
                }
                transaction.Commit();
                cursor = page.NextCursor;
            } while (cursor is not null);
            return preview;
        }
        catch { preview.Dispose(); throw; }
    }

    public IReadOnlyList<TransferEntry> Page(long offset, int limit = 50)
    {
        if (offset < 0 || limit is < 1 or > 256) throw new ArgumentOutOfRangeException();
        using var cmd = _db.CreateCommand();
        // Version inventories are newest-first per name. Delete the oldest first, leaving
        // a current hide marker in place until its underlying versions are gone.
        cmd.CommandText = IncludesVersions ? "SELECT entry FROM candidates WHERE rowid <= $last ORDER BY rowid DESC LIMIT $limit"
            : "SELECT entry FROM candidates WHERE rowid > $offset ORDER BY rowid LIMIT $limit";
        if (IncludesVersions) cmd.Parameters.AddWithValue("$last", Count - offset);
        else cmd.Parameters.AddWithValue("$offset", offset);
        cmd.Parameters.AddWithValue("$limit", limit);
        using var rows = cmd.ExecuteReader();
        var page = new List<TransferEntry>();
        while (rows.Read()) page.Add(JsonSerializer.Deserialize<TransferEntry>(rows.GetString(0))!);
        return page;
    }

    public async Task<CloudPurgeResult> ExecuteAsync(ITransferEndpoint endpoint, Func<TransferEntry, bool> protectedByBackup,
        IProgress<long>? progress, CancellationToken token)
    {
        if (endpoint.Location != Location || Location.Provider == "local" || endpoint is not IConnectorPurgeEndpoint purge)
            throw new InvalidOperationException("Reopen the cloud account and location used for this preview.");
        var history = endpoint as IConnectorVersionPurgeEndpoint;
        if (IncludesVersions && history is null) throw new NotSupportedException("Version cleanup is unavailable on this connector.");
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("Preview again before another purge.");
        long removed = 0, retained = 0;
        string? issue = null;
        for (long offset = 0; offset < Count;)
        {
            var page = Page(offset, 128);
            foreach (var entry in page)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (protectedByBackup(entry) || entry.IsFolder && !purge.SupportsFolderMarkers)
                        throw new InvalidOperationException("This item is protected.");
                    if (IncludesVersions) await history!.PurgeVersionAsync(entry, token).ConfigureAwait(false);
                    else await purge.PurgeAsync(entry, token).ConfigureAwait(false);
                    removed++;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    retained++; issue ??= $"{entry.RelativePath} — {error.Message}";
                }
                if ((removed + retained) % 32 == 0 || removed + retained == Count) progress?.Report(removed + retained);
            }
            offset += page.Count;
        }
        return new(removed, retained, issue);
    }

    public void Dispose() => _db.Dispose();
}
