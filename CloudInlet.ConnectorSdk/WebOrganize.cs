using CloudInlet.Core.Transfers;

namespace CloudInlet.Connectors;

/// <summary>Owner-only same-location operations. All input paths were resolved from a checked connector inventory.</summary>
public sealed record WebOrganizeItem(string OperationId, TransferOperation Operation, TransferEntry Source,
    WebEditFolder? Destination, string TargetPath);

public interface IWebOrganizeEndpoint
{
    bool CanWebCopy { get; }
    bool CanWebMove { get; }
    /// <summary>Perform one checked copy or move without replacing an existing destination. Verify the destination before
    /// removing the exact source, or use an atomic identity-preserving move. Persist a small provider checkpoint before
    /// any additional mutation. A resumed operation may reconcile an existing receipt, but must never adopt an unrelated
    /// destination or repeat a write with an uncertain result. Provider exceptions may be retried with the same operation ID.</summary>
    Task OrganizeAsync(WebOrganizeItem item, bool resumed, string? checkpoint, Func<string, Task> saveCheckpoint, CancellationToken token);
}
