using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudInlet.Application;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Windows.Drives;

internal sealed partial class ConnectorDrive
{
    private sealed record TreeWork(Guid Id, string Source, string? Target, ActivityKind Kind,
        bool Permanent, CloudObject[] Versions);
    private string? TreePath => WorkDirectory is null ? null : Path.Combine(WorkDirectory, "folder.dat");

    // A single paged object listing captures both implicit folders and actual
    // zero-byte markers. A synthetic Windows directory has no version to remove.
    private async Task StartTreeAsync(TransferEntry entry, string? target, ActivityKind kind, CancellationToken token)
    {
        if (entry == Root || !Visible(entry.RelativePath)) throw new UnauthorizedAccessException();
        if (File.Exists(TreePath)) await ResumeTreeAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (File.Exists(TreePath) || File.Exists(WorkPath)) throw new IOException("A drive operation is still pending.");
        var binding = objects!;
        var prefix = binding.Prefix + entry.RelativePath + "/";
        var versions = new List<CloudObject>();
        var names = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var file in binding.Store.ListCurrentAsync(binding.Container, prefix, token))
        {
            if (!file.Key.StartsWith(prefix, StringComparison.Ordinal) || file.Action != "upload" ||
                file.IsTrashPlaceholder || string.IsNullOrEmpty(file.FileId) || file.Size < 0)
                throw new TransferConflictException("The folder listing changed. Refresh the drive.");
            var marker = file.Key.EndsWith('/');
            var path = file.Key[binding.Prefix.Length..];
            if (marker) path = path[..^1];
            if (!Visible(path) || marker && file.Size != 0 || !names.TryAdd(path, marker))
                throw new TransferConflictException("A hidden or conflicting name prevents changing this folder safely.");
            versions.Add(file);
        }
        if (versions.Count == 0) throw new DirectoryNotFoundException();
        foreach (var (path, marker) in names)
            for (var parent = marker ? path : Parent(path); parent.Length > entry.RelativePath.Length; parent = Parent(parent))
            {
                if (names.TryGetValue(parent, out var directory) && !directory ||
                    !folders.TryAdd(parent, parent) && folders[parent] != parent)
                    throw new TransferConflictException("Two cloud paths use the same Windows name.");
            }
        var work = new TreeWork(Guid.NewGuid(), entry.RelativePath, target, kind,
            kind == ActivityKind.Delete && permanentDelete?.Invoke() == true, versions.ToArray());
        // Keep only provider metadata. Never persist an automatic permanent purge.
        if (!work.Permanent && TreePath is { } fileName)
        {
            Directory.CreateDirectory(WorkDirectory!);
            ClientStorage.AtomicWrite(fileName, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(work),
                Scope(), DataProtectionScope.CurrentUser));
        }
        await RunTreeAsync(work, token).ConfigureAwait(false);
    }

    private async Task ResumeTreeAsync(CancellationToken token)
    {
        if (TreePath is not { } path || !File.Exists(path)) return;
        TreeWork work;
        try
        {
            work = JsonSerializer.Deserialize<TreeWork>(ProtectedData.Unprotect(File.ReadAllBytes(path),
                Scope(), DataProtectionScope.CurrentUser)) ?? throw new InvalidDataException();
            if (work.Permanent || work.Id == Guid.Empty || work.Versions.Length == 0 ||
                work.Kind is not (ActivityKind.Copy or ActivityKind.Move or ActivityKind.Delete) ||
                work.Kind != ActivityKind.Copy && !CanDelete || !Visible(work.Source) ||
                (work.Kind == ActivityKind.Delete) != (work.Target is null) ||
                work.Target is not null && (!Visible(work.Target) || objects?.Store is not ICloudMoveStore) ||
                work.Versions.Any(v => !v.Key.StartsWith(objects!.Prefix + work.Source + "/", StringComparison.Ordinal)))
                throw new InvalidDataException();
        }
        catch (Exception error) when (error is IOException or JsonException or CryptographicException)
        {
            DeletionFinished?.Invoke(new(DateTimeOffset.UtcNow, ActivityKind.Error, Label,
                "The interrupted folder operation could not be confirmed. " + error.Message));
            return;
        }
        try { await RunTreeAsync(work, token).ConfigureAwait(false); }
        catch (Exception) { /* RunTreeAsync reports the outcome once per folder. */ }
    }

    private async Task RunTreeAsync(TreeWork work, CancellationToken token)
    {
        var binding = objects!;
        var root = work.Target ?? work.Source;
        var source = binding.Prefix + work.Source;
        var copying = work.Kind != ActivityKind.Delete;
        var move = work.Kind == ActivityKind.Move;
        var label = copying ? move ? "Moving in cloud storage" : "Copying in cloud storage" :
            work.Permanent ? "Deleting permanently" : "Moving to cloud Trash";
        string DisplayPath(CloudObject item) => root + item.Key[source.Length..];
        using var batch = new CloudBatch("drive:" + work.Id, Label, null, root, work.Kind, label, work.Versions.Length,
            false, row => DeletionChanged?.Invoke(work.Id, new(ClientState.Syncing, row.OperationLabel + " · " + root)
            { Deletion = row.Deletion, DeletionItem = row }), token, paths: work.Versions.Select(DisplayPath));
        var copies = new ConcurrentDictionary<string, (CloudObject File, string Id)>(StringComparer.Ordinal);
        async Task Execute(CloudObject file, CloudBatch group, CancellationToken ct)
        {
            var suffix = file.Key[source.Length..];
            if (!copying)
            {
                var depth = suffix.TrimEnd('/').Count(c => c == '/');
                await CloudDeletion.RunAsync(binding.Store, binding.Container, file, work.Permanent, root,
                    (message, value) => group.ReportItem(DisplayPath(file), message, value), ct, group.Control, work.Permanent ? null : (work.Id, depth)).ConfigureAwait(false);
                return;
            }
            var destination = binding.Prefix + work.Target + suffix;
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0',
                "CloudInlet-drive-tree-v1", work.Id.ToString("N"), file.Key, file.FileId, destination)))).ToLowerInvariant();
            var progress = new ControlledProgress<CloudDeletionProgress>(group.Control, p => group.ReportItem(DisplayPath(file), label, p));
            var copied = await ((ICloudMoveStore)binding.Store).CopyForMoveAsync(binding.Container,
                file, destination, id, progress, ct).ConfigureAwait(false);
            if (copied.Key != destination || copied.Action != "upload" || copied.IsTrashPlaceholder ||
                copied.Size != file.Size || string.IsNullOrWhiteSpace(copied.FileId) ||
                !string.IsNullOrEmpty(file.Sha1) && !string.Equals(file.Sha1, copied.Sha1, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The cloud copy did not match. The original was kept.");
            copies[file.Key] = (copied, id);
        }
        bool keep = false;
        try
        {
            var levels = work.Versions.GroupBy(v => v.Key.EndsWith('/') ? v.Key.Count(c => c == '/') : int.MaxValue)
                .OrderByDescending(g => g.Key).ToArray();
            foreach (var level in levels)
            {
                await CloudBatch.RunAsync(level, 6, _ => batch, Execute, (_, _) => { }, token, DisplayPath);
                if (batch.Failure is { } error) throw error;
            }
            // No source removal until every destination verified. Replay uses
            // the same operation IDs, never another copy of a completed version.
            if (move)
            {
                batch.BeginPhase("Finishing the move");
                async Task FinishAsync(CloudObject file, CloudBatch group, CancellationToken ct)
                {
                    var receipt = copies[file.Key];
                    using var lease = await group.Control.EnterRequestAsync(ct);
                    await ((ICloudMoveStore)binding.Store).FinishMoveAsync(binding.Container,
                        file, receipt.File, receipt.Id, ct).ConfigureAwait(false);
                    group.ReportItem(DisplayPath(file), "Finishing the move", new(CloudDeletionStage.RemovingOriginal));
                }
                foreach (var level in levels)
                {
                    await CloudBatch.RunAsync(level, 6, _ => batch, FinishAsync, (_, _) => { }, token, DisplayPath);
                    if (batch.Failure is { } error) throw error;
                }
            }
            if (work.Kind != ActivityKind.Copy)
                await foreach (var _ in binding.Store.ListCurrentAsync(binding.Container, source + "/", batch.Control.Token))
                    throw new TransferConflictException("The folder changed. New items were kept.");
            DeletionFinished?.Invoke(new(DateTimeOffset.UtcNow, work.Kind, root,
                work.Permanent ? "Permanently deleted the reviewed folder." : copying ?
                move ? "Moved the folder in storage." : "Copied the folder in storage." : "Moved the folder to cloud Trash."));
        }
        catch (Exception error)
        {
            keep = !work.Permanent && TreePath is not null && !batch.Control.CancelledByUser &&
                (Shutdown.IsCancellationRequested || error is HttpRequestException or TimeoutException or OperationCanceledException);
            DeletionFinished?.Invoke(new(DateTimeOffset.UtcNow, batch.Control.CancelledByUser ?
                ActivityKind.Cancelled : ActivityKind.Error, root, keep ? "Folder work saved for reconnection." :
                batch.Control.CancelledByUser ? "Folder operation stopped. Completed changes were kept." : error.Message));
            throw;
        }
        finally
        {
            if (!keep && !work.Permanent && TreePath is { } file) File.Delete(file);
            DeletionChanged?.Invoke(work.Id, null);
        }
    }
}
