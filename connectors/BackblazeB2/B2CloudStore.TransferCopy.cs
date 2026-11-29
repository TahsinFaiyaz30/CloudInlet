using System.Globalization;
using System.Text.Json;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Core.B2;

public sealed partial class B2CloudStore
{
    private const string CopySourceVersion = "cloudinlet_copy_source_version";
    private sealed record NativeCopySource(string FileId, string ContentType, Dictionary<string, string> Metadata);

    private async Task<NativeCopySource> GetNativeCopySourceAsync(string bucket, CloudObject file, CancellationToken token)
    {
        ValidateAccess(bucket, file.Key, "readFiles");
        using var result = await ApiAsync("b2_get_file_info", new { fileId = file.FileId }, token).ConfigureAwait(false);
        var raw = result.RootElement;
        if (RequiredString(raw, "bucketId") != bucket || RequiredString(raw, "accountId") != TransferAccountId || ParseObject(raw) != file)
            throw new TransferSourceChangedException("The B2 source version no longer matches the selected account, bucket and object.");
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (raw.TryGetProperty("fileInfo", out var info) && info.ValueKind == JsonValueKind.Object)
            foreach (var property in info.EnumerateObject())
                if (property.Value.ValueKind == JsonValueKind.String && property.Name is not ("cloudbay_import_id" or "cloudbay_upload_id" or "cloudbay_source_id" or CopySourceVersion))
                    metadata[property.Name] = property.Value.GetString()!;
        return new(file.FileId, OptionalString(raw, "contentType") ?? "b2/x-auto", metadata);
    }

    private static Dictionary<string, string> TransferMetadata(TransferEntry entry, string operation, string sourceId, NativeCopySource? native)
    {
        var metadata = native is null ? new Dictionary<string, string>() : new(native.Metadata);
        metadata["cloudbay_upload_id"] = operation;
        metadata["cloudbay_source_id"] = sourceId;
        metadata["src_last_modified_millis"] = entry.ModifiedUtc.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        if (IsSha1(entry.Sha1)) metadata["large_file_sha1"] = entry.Sha1!.ToLowerInvariant();
        if (native is not null) metadata[CopySourceVersion] = native.FileId;
        return metadata;
    }

    private async Task<TransferReceipt> CopyTransferFileAsync(string bucketId, string key, string operationId, string sourceId,
        ITransferSourceFile source, NativeCopySource native, TransferCheckpoint? saved,
        Func<TransferCheckpoint, CancellationToken, Task> save, IProgress<TransferProgress>? progress, CancellationToken token)
    {
        // Recovery already looked for the tagged destination. An unresolved POST must never create a second version.
        if (saved?.Data?.GetValueOrDefault("pending") == "true") throw UnknownOutcome("server-side copy");
        var data = TransferData(key, operationId, sourceId, "copy");
        var metadata = TransferMetadata(source.Entry, operationId, sourceId, native);
        using var admission = await _requestBudget.EnterUploadAsync(token).ConfigureAwait(false);
        data["pending"] = "true";
        await save(new("b2", operationId, 0, new Dictionary<string, string>(data)), token).ConfigureAwait(false);
        JsonDocument result;
        try
        {
            result = await ApiAsync("b2_copy_file", new { sourceFileId = native.FileId, destinationBucketId = bucketId,
                fileName = key, metadataDirective = "REPLACE", contentType = native.ContentType, fileInfo = metadata },
                token, retryNetwork: false, retryTransient: false).ConfigureAwait(false);
        }
        catch (B2RequestException error) when (IsDefiniteTransferUploadRejection(error.StatusCode))
        {
            data["pending"] = "false";
            await save(new("b2", operationId, 0, data), CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception error) when (error is not OperationCanceledException && IsAmbiguousOutcome(error))
        {
            var recovered = await FindTransferReceiptAsync(bucketId, key, operationId, source, token).ConfigureAwait(false);
            if (recovered is null) throw UnknownOutcome("server-side copy", error);
            return recovered;
        }
        using (result)
        {
            var raw = result.RootElement;
            var file = ParseObject(raw);
            var contentHash = OptionalString(raw, "contentSha1");
            if (RequiredString(raw, "bucketId") != bucketId || RequiredString(raw, "accountId") != TransferAccountId ||
                file.Action != "upload" || file.FileId == native.FileId || file.Key != key || file.Size != source.Entry.Size ||
                file.ModifiedUtc != source.Entry.ModifiedUtc || (!IsSha1(contentHash) && contentHash != "none") ||
                !raw.TryGetProperty("fileInfo", out var info) || OptionalString(info, CopySourceVersion) != native.FileId ||
                OptionalString(info, "cloudbay_upload_id") != operationId || OptionalString(info, "cloudbay_source_id") != sourceId ||
                source.Entry.Sha1 is { } hash && !hash.Equals(file.Sha1, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Backblaze acknowledged a different destination version or content.");
            progress?.Report(new(file.Size, file.Size));
            return NativeCopyReceipt(file, operationId, sourceId, native.FileId);
        }
    }

    private async Task<string> CopyTransferPartAsync(NativeCopySource native, string fileId, int number, long offset, long length, CancellationToken token)
    {
        using var admission = await _requestBudget.EnterUploadAsync(token).ConfigureAwait(false);
        using var result = await ApiAsync("b2_copy_part", new { sourceFileId = native.FileId, largeFileId = fileId,
            partNumber = number, range = FormattableString.Invariant($"bytes={offset}-{offset + length - 1}") }, token).ConfigureAwait(false);
        var part = result.RootElement;
        var hash = RequiredString(part, "contentSha1");
        if (RequiredString(part, "fileId") != fileId || LongValue(part, "partNumber") != number ||
            LongValue(part, "contentLength") != length || !IsSha1(hash))
            throw new InvalidDataException("Backblaze acknowledged a different copy part or byte range.");
        return hash;
    }

    private static TransferReceipt NativeCopyReceipt(CloudObject file, string operation, string sourceId, string nativeVersion)
    {
        var receipt = TransferReceiptFor(file, operation, sourceId);
        return receipt with { Data = new Dictionary<string, string>(receipt.Data!) { [CopySourceVersion] = nativeVersion } };
    }
}
