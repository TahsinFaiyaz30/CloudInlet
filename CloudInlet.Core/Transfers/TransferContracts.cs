namespace CloudInlet.Core.Transfers;

public sealed record TransferJobPlan(string Id, TransferLocation Source, TransferLocation Destination,
    TransferOperation Operation, TransferConflictPolicy ConflictPolicy, IReadOnlyList<string> Exclusions,
    DateTimeOffset CreatedUtc)
{
    public bool IsFolderBackup { get; init; }
    public bool IncludeDestinationContents { get; init; }
}

/// <summary>Cloud account sessions opened for this run stay alive until all workers finish.</summary>
public sealed class TransferEndpoints(ITransferEndpoint source, ITransferEndpoint destination,
    IDisposable? sourceOwner = null, IDisposable? destinationOwner = null) : IDisposable
{
    public ITransferEndpoint Source { get; } = source;
    public ITransferEndpoint Destination { get; } = destination;
    public bool DiscoverBeforeWriting { get; init; }
    public string? NestedDestination { get; init; }
    public bool CaseSensitive { get; init; }
    public void Dispose()
    {
        try { destinationOwner?.Dispose(); }
        finally { if (!ReferenceEquals(sourceOwner, destinationOwner)) sourceOwner?.Dispose(); }
    }
}
public sealed record TransferItemSnapshot(string Id, string RelativePath, TransferItemState State,
    long Bytes, long TotalBytes, double BytesPerSecond, string? Error);
public sealed record TransferJobSnapshot(TransferJobPlan Plan, TransferJobState State, bool DiscoveryComplete,
    long FileCount, long CompletedFiles, long SkippedFiles, long TotalBytes, long TransferredBytes,
    long RemainingBytes, long QueuedFiles, double BytesPerSecond,
    IReadOnlyList<TransferItemSnapshot> Items, string? Error = null);

/// <summary>Encrypt/decrypt checkpoint secrets using the user's OS credential protection.</summary>
public interface ITransferCheckpointProtector
{
    byte[] Protect(byte[] plaintext);
    byte[] Unprotect(byte[] ciphertext);
}
