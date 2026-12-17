using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CloudInlet.Core.B2;

public sealed partial class B2CloudStore
{
    // Shared with the hosted B2 adapter. The existing .cloudinlet namespace
    // is excluded from Windows sync, even for clients predating cloud Trash.
    private const string TrashDirectory = ".cloudinlet/trash/v1/";
    private (string Bucket, string Prefix, string Trash)? _syncTrash;

    private void BindSyncTrash(string bucket, string prefix)
    {
        if (prefix.Split('/').Contains(".cloudinlet", StringComparer.OrdinalIgnoreCase))
            throw new IOException("Choose a backup location outside CloudInlet's private storage.");
        // Key scope differs between a desktop installation and a delegated Web
        // grant. The backup location determines where new receipts belong.
        _syncTrash = (bucket, prefix, prefix + TrashDirectory);
    }

    private bool CanReadLegacyTrash((string Bucket, string Prefix, string Trash) sync) =>
        sync.Prefix.Length != 0 && string.IsNullOrEmpty(Current.Account.AllowedNamePrefix);

    private bool IsTrashKey((string Bucket, string Prefix, string Trash) sync, string key) =>
        key.StartsWith(sync.Trash, StringComparison.Ordinal) ||
        CanReadLegacyTrash(sync) && key.StartsWith(TrashDirectory, StringComparison.Ordinal);

    private static string TrashId(string key, string version) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes("cloudinlet-trash-v1\n" + key + "\n" + version))).ToLowerInvariant();

    private static string EncodeTrashPath(string key) => Convert.ToBase64String(Encoding.UTF8.GetBytes(key))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public IAsyncEnumerable<(string Path, CloudObject File)>? ListTrashAsync(string bucketId, string prefix,
        CancellationToken cancellationToken = default) =>
        _syncTrash is { } sync && bucketId == sync.Bucket && prefix == sync.Prefix
            ? ListTrashObjectsAsync(sync, cancellationToken) : null;

    private async IAsyncEnumerable<(string, CloudObject)> ListTrashObjectsAsync(
        (string Bucket, string Prefix, string Trash) sync, [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var row in ListTrashAtAsync(sync, token)) yield return row;
        if (CanReadLegacyTrash(sync))
            await foreach (var row in ListTrashAtAsync((sync.Bucket, sync.Prefix, TrashDirectory), token))
                yield return row;
    }

    private async IAsyncEnumerable<(string, CloudObject)> ListTrashAtAsync(
        (string Bucket, string Prefix, string Trash) sync, [EnumeratorCancellation] CancellationToken token)
    {
        ValidateAccess(sync.Bucket, sync.Trash, "listFiles");
        string? cursor = null;
        do
        {
            using var response = await ApiAsync("b2_list_file_names", new
                { bucketId = sync.Bucket, prefix = sync.Trash, startFileName = cursor, maxFileCount = 500 }, token).ConfigureAwait(false);
            var page = response.RootElement;
            var files = page.GetProperty("files");
            var next = page.GetProperty("nextFileName").GetString();
            if (files.GetArrayLength() > 500 || next is not null && (files.GetArrayLength() == 0 ||
                !next.StartsWith(sync.Trash, StringComparison.Ordinal) || string.CompareOrdinal(next, cursor) <= 0))
                throw new InvalidDataException("Backblaze returned an invalid Trash listing.");
            foreach (var item in files.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (TryReadTrashEntry(sync, item, out var relative, out var file)) yield return (relative, file);
            }
            cursor = next;
        } while (cursor is not null);
    }

    private static bool TryReadTrashEntry((string Bucket, string Prefix, string Trash) sync, JsonElement item,
        out string relative, out CloudObject file)
    {
        relative = "";
        file = null!;
        if (!item.TryGetProperty("fileInfo", out var info) || info.ValueKind != JsonValueKind.Object ||
            OptionalString(info, "cloudinlet_trash_path") is not { Length: > 0 and <= 1366 } encoded ||
            OptionalString(info, "cloudbay_source_id") is not { Length: > 0 } sourceId) return false;
        string name;
        try
        {
            var text = encoded.Replace('-', '+').Replace('_', '/');
            name = Encoding.UTF8.GetString(Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '=')));
        }
        catch (FormatException) { return false; }
        if (!name.StartsWith(sync.Prefix, StringComparison.Ordinal) || name.Length == sync.Prefix.Length ||
            EncodeTrashPath(name) != encoded || RequiredString(item, "fileName") != sync.Trash + TrashId(name, sourceId))
            return false;
        relative = name[sync.Prefix.Length..];
        var directory = relative.EndsWith('/');
        var path = directory ? relative[..^1] : relative;
        try { Sync.ConnectorPaths.ValidateRelative(path); }
        catch (InvalidDataException) { return false; }
        if (Sync.ConnectorPaths.IsExcluded(path, Array.Empty<string>())) return false;
        var origin = new TrashOrigin(sourceId);
        var group = OptionalString(info, "cloudinlet_trash_group");
        if (group is { Length: >= 34 and <= 37 } && group[32] == '.' && group[..32].All(Uri.IsHexDigit) &&
            int.TryParse(group.AsSpan(33), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var depth))
        {
            var parts = path.Split('/');
            if ((directory || depth > 0) && depth < parts.Length)
                origin = new(sourceId, string.Join('/', parts.Take(parts.Length - depth)), group[..32]);
        }
        file = ParseObject(item) with { TrashOrigin = origin };
        return file.Action == "upload" && !string.IsNullOrEmpty(file.FileId) && (!directory || file.Size == 0);
    }

    public async Task PurgeTrashItemAsync(string bucketId, string prefix, CloudObject expected, CancellationToken token)
    {
        var reviewed = await ReviewTrashItemAsync(bucketId, prefix, expected, token).ConfigureAwait(false);
        if (reviewed is not null) await DeleteExactVersionAsync(reviewed, token).ConfigureAwait(false);
    }

    private async Task<CloudObject?> ReviewTrashItemAsync(string bucketId, string prefix, CloudObject expected, CancellationToken token)
    {
        if (_syncTrash is not { } sync || sync.Bucket != bucketId || sync.Prefix != prefix ||
            !expected.IsTrashPlaceholder || expected.Action != "upload" || string.IsNullOrEmpty(expected.FileId) ||
            !IsTrashKey(sync, expected.Key))
            throw new IOException("This Trash item is outside the selected backup.");
        if (!expected.Key.StartsWith(sync.Trash, StringComparison.Ordinal))
            sync.Trash = TrashDirectory;
        if (expected.Key.Length != sync.Trash.Length + 64 ||
            !expected.Key[sync.Trash.Length..].All(Uri.IsHexDigit))
            throw new IOException("This Trash item is outside the selected backup.");
        ValidateAccess(bucketId, expected.Key, "deleteFiles");
        ValidateAccess(bucketId, expected.Key, "listFiles");
        using var versions = await ApiAsync("b2_list_file_versions", new
            { bucketId, prefix = expected.Key, startFileName = expected.Key, maxFileCount = 2 }, token).ConfigureAwait(false);
        var page = versions.RootElement;
        var files = page.GetProperty("files");
        if (files.GetArrayLength() == 0 && page.GetProperty("nextFileName").ValueKind == JsonValueKind.Null) return null;
        if (files.GetArrayLength() != 1 || page.GetProperty("nextFileName").ValueKind != JsonValueKind.Null ||
            RequiredString(files[0], "bucketId") != bucketId || RequiredString(files[0], "fileName") != expected.Key ||
            RequiredString(files[0], "fileId") != expected.FileId || RequiredString(files[0], "action") != "upload" ||
            !TryReadTrashEntry(sync, files[0], out _, out var reviewed) || reviewed.Size != expected.Size)
            throw new IOException("This Trash item changed or has other versions. Refresh Trash and review it again.");
        return reviewed;
    }

    private async Task MoveToTrashAsync((string Bucket, string Prefix, string Trash) sync,
        string bucketId, CloudObject expected, IProgress<CloudDeletionProgress>? progress, CancellationToken token)
    {
        if (bucketId != sync.Bucket || !expected.Key.StartsWith(sync.Prefix, StringComparison.Ordinal) ||
            expected.Key.Split('/').Contains(".cloudinlet", StringComparer.OrdinalIgnoreCase) ||
            expected.Action != "upload" || string.IsNullOrEmpty(expected.FileId))
            throw new IOException("The reviewed file is outside this backup.");
        var current = await FindTransferCurrentAsync(bucketId, expected.Key, token).ConfigureAwait(false);
        if (current is null) return;
        if (current.FileId != expected.FileId) throw new IOException("The file changed before it could be moved to Trash.");

        // One deterministic object per immutable version. A new file deleted
        // later at the same path must not replace the earlier recovery copy.
        var operation = TrashId(expected.Key, expected.FileId);
        var key = sync.Trash + operation;
        var encoded = EncodeTrashPath(expected.Key);
        CloudObject copy;
        await _uploads.EnterAsync(token).ConfigureAwait(false);
        try
        {
            progress?.Report(new(CloudDeletionStage.CopyingToTrash, TotalBytes: current.Size));
            await progress.CheckpointAsync(token).ConfigureAwait(false);
            copy = await CopyToCoreAsync(bucketId, key, current, operation, token, encoded, progress).ConfigureAwait(false);
        }
        finally { _uploads.Exit(); }

        progress?.Report(new(CloudDeletionStage.VerifyingTrash, current.Size, current.Size));
        bool hide;
        using (await progress.BeginRequestAsync(token).ConfigureAwait(false))
        {
            // Confirm the visible receipt, including its recovery path, before
            // removing anything. CopyToCore also verifies the immutable source,
            // resumes B2 copy_part uploads and reconciles lost acknowledgments.
            using var receipt = await ApiAsync("b2_list_file_names", new
                { bucketId, prefix = key, startFileName = key, maxFileCount = 1 }, token).ConfigureAwait(false);
            var files = receipt.RootElement.GetProperty("files");
            if (files.GetArrayLength() != 1 || RequiredString(files[0], "fileId") != copy.FileId ||
                RequiredString(files[0], "fileName") != key || RequiredString(files[0], "action") != "upload" ||
                !files[0].TryGetProperty("fileInfo", out var info) || info.ValueKind != JsonValueKind.Object ||
                OptionalString(info, "cloudinlet_trash_path") != encoded ||
                OptionalString(info, "cloudbay_source_id") != expected.FileId)
                throw new IOException("Backblaze could not confirm the Trash copy. The original was kept.");

            using var versions = await ApiAsync("b2_list_file_versions", new
                { bucketId, prefix = expected.Key, startFileName = expected.Key, maxFileCount = 2 }, token).ConfigureAwait(false);
            var page = versions.RootElement;
            var chain = page.GetProperty("files");
            if (chain.GetArrayLength() == 0 || RequiredString(chain[0], "fileName") != expected.Key ||
                RequiredString(chain[0], "fileId") != expected.FileId || RequiredString(chain[0], "action") != "upload")
                throw new IOException("A newer version arrived during the move. The Trash copy was kept.");
            hide = !Current.Account.Capabilities.Contains("deleteFiles") ||
                !page.TryGetProperty("nextFileName", out var next) || next.GetString() == expected.Key ||
                chain.GetArrayLength() > 1 && RequiredString(chain[1], "fileName") == expected.Key;
        }
        progress?.Report(new(CloudDeletionStage.RemovingOriginal, current.Size, current.Size));
        using var removal = await progress.BeginRequestAsync(token).ConfigureAwait(false);
        // A long pause can outlive the receipt we just reviewed. Recheck it
        // before retiring the source when the host supports controls.
        if (progress is ICloudRequestGate &&
            (await FindTransferCurrentAsync(bucketId, key, token).ConfigureAwait(false))?.FileId != copy.FileId)
            throw new IOException("The Trash copy changed. The original was kept.");
        // Deleting a B2 head can expose an older upload. Preserve the entire
        // prior history under a hide marker in that case, or for a write-only
        // backup grant that cannot remove individual versions.
        if (hide)
            await HideCurrentAsync(bucketId, expected, token, verifyPrevious: true).ConfigureAwait(false);
        else
            await DeleteExactVersionAsync(current, token).ConfigureAwait(false);
    }
}
