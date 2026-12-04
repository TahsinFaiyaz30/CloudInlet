using System.Security.Cryptography;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Application;

public sealed partial class ClientController
{
    private async Task<IReadOnlyList<TransferEntry>> ReviewFolderJobForShare(TransferJobPlan plan, ITransferEndpoint destination,
        AppSettings settings, string[] selected, IProgress<string> progress, CancellationToken ct)
    {
        try { return await ReviewCloudCopies(destination, settings, selected, progress, ct); }
        catch (FileNotFoundException)
        {
            progress.Report("Running the folder backup to " + plan.Destination.DisplayName + "…");
            var manager = _cloudTransferEngine ?? throw new IOException("Reconnect this folder backup.");
            if (_cloudTransferRuns.TryGetValue(plan.Id, out var active)) await active.WaitAsync(ct);
            var relative = selected.Select(p => Path.GetRelativePath(settings.RootPath, p).Replace('\\', '/')).ToArray();
            if (manager.BeginBackupPass(plan.Id, relative)) QueueCloudTransferRun(plan.Id);
            if (_cloudTransferRuns.TryGetValue(plan.Id, out var running)) await running.WaitAsync(ct);
            var job = CloudTransferJobs.SingleOrDefault(j => j.Plan.Id == plan.Id);
            if (job?.State != TransferJobState.Completed)
                throw new IOException(job?.Error ?? "Resume this folder backup in Activity, then try sharing again.");
            return await ReviewCloudCopies(destination, settings, selected, progress, ct);
        }
    }

    private static async Task<IReadOnlyList<TransferEntry>> ReviewCloudCopies(ITransferEndpoint destination, AppSettings settings,
        string[] selected, IProgress<string> progress, CancellationToken ct)
    {
        var pending = new Stack<string>(selected);
        var needed = new Dictionary<string, bool>(StringComparer.Ordinal);
        while (pending.TryPop(out var path))
        {
            ct.ThrowIfCancellationRequested();
            var relative = PathRules.ValidateRelative(Path.GetRelativePath(settings.RootPath, path).Replace('\\', '/'));
            var safe = PathRules.FullPath(settings.RootPath, relative);
            var attributes = File.GetAttributes(safe);
            var folder = attributes.HasFlag(FileAttributes.Directory);
            if (PathRules.IsExcluded(relative, settings, folder))
            {
                if (selected.Contains(path, StringComparer.OrdinalIgnoreCase)) throw new IOException("The folder backup excludes " + relative);
                continue;
            }
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Share the actual source instead of a linked item.");
            if (needed.Count >= 5000) throw new IOException("Share up to 5,000 files and folders at once.");
            needed.Add(relative, folder);
            if (folder) foreach (var child in Directory.EnumerateFileSystemEntries(safe)) pending.Push(child);
        }
        string? cursor = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var found = new Dictionary<string, TransferEntry>(StringComparer.Ordinal);
        do
        {
            var page = await destination.DiscoverAsync(cursor, ct);
            foreach (var entry in page.Entries)
            {
                if (needed.TryGetValue(entry.RelativePath, out var folder) && folder == entry.IsFolder)
                    found.Add(entry.RelativePath, entry);
            }
            cursor = page.NextCursor;
            if (cursor is not null && !cursors.Add(cursor)) throw new IOException("The connector returned a repeated listing.");
        } while (cursor is not null && found.Count < needed.Count);
        foreach (var (relative, folder) in needed)
        {
            if (!found.TryGetValue(relative, out var entry))
            {
                if (folder && found.Keys.Any(p => p.StartsWith(relative + "/", StringComparison.Ordinal)))
                {
                    found.Add(relative, new("", relative, "", 0, Directory.GetLastWriteTimeUtc(PathRules.FullPath(settings.RootPath, relative)), IsFolder: true));
                    continue;
                }
                throw new FileNotFoundException("The connector has not confirmed the cloud copy of " + relative);
            }
            if (entry.IsFolder) continue;
            progress.Report("Verifying " + relative);
            var localPath = PathRules.FullPath(settings.RootPath, relative);
            await using var local = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            if (local.Length != entry.Size) throw new FileNotFoundException("A matching cloud version is unavailable for " + relative);
            bool equal;
            if (entry.Sha1 is { Length: 40 } sha1 && sha1.All(Uri.IsHexDigit))
                equal = Convert.ToHexString(await SHA1.HashDataAsync(local, ct)).Equals(sha1, StringComparison.OrdinalIgnoreCase);
            else
            {
                var source = destination.OpenSource(entry);
                await source.ValidateAsync(ct);
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[65536];
                for (long offset = 0; offset < entry.Size;)
                {
                    var size = Math.Min(4 * 1024 * 1024L, entry.Size - offset);
                    await using var remote = await source.OpenReadAsync(offset, size, ct);
                    for (long left = size; left > 0;)
                    {
                        var count = await remote.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, buffer.Length)), ct);
                        if (count == 0) throw new EndOfStreamException("The connector returned an incomplete file.");
                        digest.AppendData(buffer, 0, count); left -= count;
                    }
                    offset += size;
                }
                await source.ValidateAsync(ct);
                var localHash = await SHA256.HashDataAsync(local, ct);
                equal = CryptographicOperations.FixedTimeEquals(digest.GetHashAndReset(), localHash);
            }
            if (!equal) throw new FileNotFoundException("A matching cloud version is unavailable for " + relative + ". Review the folder backup in Activity.");
        }
        return found.Values.ToArray();
    }

    internal async Task<GatewayShare?> ShareGatewayForBackupAsync(ShareBackup root, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var location = root.Location;
        var (session, owner) = await OpenTransferSessionAsync(location.Provider, location.AccountId, ct);
        using var lease = owner;
        var scope = session is CloudInlet.Connectors.IConnectorFolderScope scoped ? await scoped.GetFolderScopeAsync(location, ct) :
            new CloudInlet.Connectors.TransferFolderScope(root.Settings.AccountId, location.Path);
        var full = paths.Select(p => string.Join("/", new[] { scope.Path.Trim('/'), p }.Where(x => x.Length > 0))).ToArray();
        return await Web.FindShareGatewayAsync(WebStorageScope.Id(location.Provider, scope.AccountScope, location.ContainerId), full, ct);
    }
}
