namespace CloudInlet.Core;

/// <summary>Optional on the progress sink supplied by the host. Await before each
/// provider request and before committing a destructive step. A paused host
/// resumes the wait or cancels it through the operation token.</summary>
public interface ICloudOperationCheckpoint
{
    ValueTask WaitAsync(CancellationToken token);
}

public static class CloudOperationCheckpoint
{
    public static ValueTask CheckpointAsync<T>(this IProgress<T>? sink, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return sink is ICloudOperationCheckpoint control ? control.WaitAsync(token) : ValueTask.CompletedTask;
    }
}
