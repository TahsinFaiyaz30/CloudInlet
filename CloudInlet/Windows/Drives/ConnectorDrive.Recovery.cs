using System.Security.Cryptography;
using System.Text.Json;
using CloudInlet.Application;
using CloudInlet.Core;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Windows.Drives;

internal sealed partial class ConnectorDrive
{
    // DriveRuntime serializes writes. File work is limited to immutable, non-overwriting
    // provider copies/moves. Folder work separately records reviewed version metadata.
    // Never save streams, overwrites or permanent purges for automatic replay.
    internal string? WorkDirectory { get; init; }
    internal CancellationToken Shutdown { get; set; }
    private string? WorkPath => WorkDirectory is null ? null : Path.Combine(WorkDirectory, "pending.dat");
    private sealed record Work(TransferEntry Entry, string Target, bool Move, string Id);

    private byte[] Scope() => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[]
    {
        "CloudInlet.DriveWork.v1", source.Location.Provider, source.Location.AccountId,
        objects!.StorageIdentity, objects.Container, objects.Prefix, source.Location.FolderId
    }));

    private async Task CopyInStorageAsync(ICloudMoveStore storage, Work work, CloudObject original,
        DriveOperation operation, CancellationToken ct)
    {
        var file = WorkPath;
        if (file is not null && !File.Exists(file))
        {
            Directory.CreateDirectory(WorkDirectory!);
            ClientStorage.AtomicWrite(file, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(work),
                Scope(), DataProtectionScope.CurrentUser));
        }
        var interrupted = false;
        try
        {
            var destination = objects!.Prefix + work.Target;
            var progress = new ControlledProgress<CloudDeletionProgress>(operation.Control, p =>
                operation.Progress.Report(new(p.BytesCopied, p.TotalBytes ?? original.Size)));
            var copied = await storage.CopyForMoveAsync(objects.Container, original, destination, work.Id, progress, ct)
                .ConfigureAwait(false);
            if (copied.Key != destination || copied.Action != "upload" || copied.IsTrashPlaceholder ||
                copied.Size != original.Size || string.IsNullOrWhiteSpace(copied.FileId) ||
                !string.IsNullOrEmpty(original.Sha1) && !string.Equals(original.Sha1, copied.Sha1, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The cloud copy did not match. The original was kept.");
            if (!work.Move) return;
            operation.Verify();
            using var commit = await operation.Control.EnterRequestAsync(ct).ConfigureAwait(false);
            await storage.FinishMoveAsync(objects.Container, original, copied, work.Id, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Shutdown.IsCancellationRequested && !operation.Control.CancelledByUser)
        {
            interrupted = true;
            throw;
        }
        finally
        {
            if (file is not null && !interrupted) File.Delete(file);
        }
    }

    internal async Task ResumePendingAsync(CancellationToken token)
    {
        if (objects is not null && Writable) await ResumeTreeAsync(token).ConfigureAwait(false);
        if (WorkPath is not { } file || !File.Exists(file) || objects?.Store is not ICloudMoveStore || !Writable) return;
        try
        {
            token.ThrowIfCancellationRequested();
            var work = JsonSerializer.Deserialize<Work>(ProtectedData.Unprotect(File.ReadAllBytes(file),
                Scope(), DataProtectionScope.CurrentUser)) ?? throw new InvalidDataException();
            if (work.Entry.IsFolder || !Visible(work.Entry.RelativePath) || !Visible(work.Target) ||
                work.Move && !CanDelete || work.Id.Length != 64 || !work.Id.All(Uri.IsHexDigit))
                throw new InvalidDataException();
            await TransferAsync(work.Entry, work.Target, null, work.Move, token, work.Id).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            // A stale plan or an unavailable folder must never displace a newer file.
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            DeletionFinished?.Invoke(new(DateTimeOffset.UtcNow, ActivityKind.Error, Label,
                "Could not resume the drive transfer. Check both folders before trying again."));
        }
    }
}
