using CloudInlet.Core.Transfers;

namespace CloudInlet.Core;

/// <summary>Optional provider-side move for an immutable sync object. A retry must
/// recover only its own receipt. Never fetch payload or overwrite a different target.</summary>
public interface ICloudMoveStore
{
    Task<CloudObject> CopyForMoveAsync(string bucket, CloudObject source, string destination,
        string operationId, IProgress<CloudDeletionProgress>? progress, CancellationToken token);
    /// <summary>Recheck both ends and retire only the reviewed source, retaining history.</summary>
    Task FinishMoveAsync(string bucket, CloudObject source, CloudObject destination,
        string operationId, CancellationToken token);
}

/// <summary>Move an existing provider item within one connected drive and verify its new parent and name.</summary>
public interface IConnectorDriveMove
{
    Task MoveWithinDriveAsync(TransferEntry source, TransferEntry? parent, string targetPath,
        ICloudOperationCheckpoint? control, CancellationToken token);
}
