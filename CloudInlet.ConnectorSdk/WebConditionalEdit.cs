using CloudInlet.Core.Transfers;

namespace CloudInlet.Connectors;

/// <summary>A selected ancestor inside the approved endpoint. A null folder ID is valid only for a fixed literal key-prefix namespace.</summary>
public sealed record WebEditFolder(string RelativePath, string? FolderId);

/// <summary>Optional commit-time conditional replacement of an existing file inside a reviewed location.</summary>
public interface IConditionalWebEditEndpoint
{
    /// <summary>At commit, atomically verify the endpoint root, optional selected ancestor, exact relative path, item identity and
    /// reviewed version. Replace only that file and return its committed entry with a fresh version validator. A concurrent edit,
    /// move, or deletion must produce TransferSourceChangedException without a write. Never create a missing file, follow a rename,
    /// or emulate the operation with a read followed by an unconditional write. Contents are limited to one mebibyte.</summary>
    Task<TransferEntry> ReplaceIfCurrentAsync(TransferEntry reviewed, WebEditFolder? selectedAncestor,
        ReadOnlyMemory<byte> contents, CancellationToken cancellationToken);
}
