namespace CloudInlet.Core;

/// <summary>One live operation. Identity is carried with the row and never stored in history.</summary>
public sealed class CloudOperationControl : IDisposable, ICloudOperationCheckpoint
{
    private readonly CancellationTokenSource _stop;
    private readonly object _gate = new();
    private TaskCompletionSource? _paused;
    private bool _closed;
    public CancellationToken Token { get; }
    public bool IsClosed { get { lock (_gate) return _closed; } }
    public bool IsPaused { get { lock (_gate) return _paused is not null; } }
    public bool IsStopping => Token.IsCancellationRequested;
    public bool CanPause { get; }
    public bool CancelledByUser { get; private set; }
    public event Action? Changed;

    public CloudOperationControl(CancellationToken parent, bool canPause = true)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(parent);
        Token = _stop.Token;
        CanPause = canPause;
    }

    public void TogglePause() => SetPaused(!IsPaused);

    public void SetPaused(bool pause)
    {
        lock (_gate)
        {
            if (_closed || IsStopping || !CanPause || (_paused is not null) == pause) return;
            if (_paused is null) _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
            else { _paused.TrySetResult(); _paused = null; }
        }
        Changed?.Invoke();
    }

    public void Cancel()
    {
        lock (_gate)
        {
            if (_closed || IsStopping) return;
            CancelledByUser = true;
            _ = _stop.CancelAsync();
        }
        Changed?.Invoke();
    }

    public async ValueTask WaitAsync(CancellationToken token)
    {
        while (true)
        {
            Token.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            Task? resume;
            lock (_gate) resume = _paused?.Task;
            if (resume is null) return;
            if (token == Token) await resume.WaitAsync(Token).ConfigureAwait(false);
            else
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(Token, token);
                await resume.WaitAsync(linked.Token).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            _paused?.TrySetResult();
            _paused = null;
            Changed = null;
            _stop.Dispose();
        }
    }
}

public sealed class ControlledProgress<T>(CloudOperationControl control, Action<T> report)
    : IProgress<T>, ICloudOperationCheckpoint
{
    public void Report(T value) => report(value);
    public ValueTask WaitAsync(CancellationToken token) => control.WaitAsync(token);
}
