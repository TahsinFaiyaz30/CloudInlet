namespace CloudInlet.Core;

/// <summary>Optional on the progress sink supplied by the host. Await before each
/// provider request and before committing a destructive step. A paused host
/// resumes the wait or cancels it through the operation token.</summary>
public interface ICloudOperationCheckpoint
{
    ValueTask WaitAsync(CancellationToken token);
}

/// <summary>Optional request accounting for operations with concurrent storage requests.
/// Keep the lease through acknowledgement and progress reporting. A pause closes
/// admission and becomes effective after all previously admitted requests settle.</summary>
public interface ICloudRequestGate : ICloudOperationCheckpoint
{
    ValueTask<IDisposable?> EnterRequestAsync(CancellationToken token);
}

/// <summary>Optional grouping for individually reviewed versions of a removed
/// folder. Only a display hint. It never authorizes recursive deletion.</summary>
public interface ICloudTrashGroup
{
    Guid? GroupId { get; }
    int Depth { get; }
}

public static class CloudOperationCheckpoint
{
    public static async ValueTask<IDisposable?> BeginRequestAsync<T>(this IProgress<T>? sink, CancellationToken token)
    {
        if (sink is ICloudRequestGate gate) return await gate.EnterRequestAsync(token).ConfigureAwait(false);
        await sink.CheckpointAsync(token).ConfigureAwait(false);
        return null;
    }

    public static ValueTask CheckpointAsync<T>(this IProgress<T>? sink, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return sink is ICloudOperationCheckpoint control ? control.WaitAsync(token) : ValueTask.CompletedTask;
    }
}
