namespace CloudInlet.Core;

/// <summary>One live operation. Identity is carried with the row and never stored in history.</summary>
public sealed class CloudOperationControl : IDisposable, ICloudRequestGate
{
    private readonly CancellationTokenSource _stop;
    private readonly object _gate = new();
    private TaskCompletionSource? _paused;
    private bool _closed;
    private int _requests;
    public CancellationToken Token { get; }
    public bool IsClosed { get { lock (_gate) return _closed; } }
    public bool IsPaused { get { lock (_gate) return _paused is not null; } }
    public bool IsPausing { get { lock (_gate) return _paused is not null && _requests > 0; } }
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

    private sealed class Lease(CloudOperationControl owner) : IDisposable
    {
        private CloudOperationControl? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.LeaveRequest();
    }

    private void LeaveRequest()
    {
        bool notify;
        lock (_gate) notify = --_requests == 0 && _paused is not null && !_closed && !IsStopping;
        if (notify) Changed?.Invoke();
    }

    public async ValueTask<IDisposable?> EnterRequestAsync(CancellationToken token)
    {
        while (true)
        {
            await WaitAsync(token).ConfigureAwait(false);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                Token.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (_paused is not null) continue;
                _requests++;
                return new Lease(this);
            }
        }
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
    : IProgress<T>, ICloudRequestGate
{
    public ValueTask<IDisposable?> EnterRequestAsync(CancellationToken token) => control.EnterRequestAsync(token);
    public void Report(T value) => report(value);
    public ValueTask WaitAsync(CancellationToken token) => control.WaitAsync(token);
}
