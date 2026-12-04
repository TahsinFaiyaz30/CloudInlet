using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace CloudInlet.Core.Transfers;

/// <summary>One durable, bounded pipeline for local/cloud and cloud/cloud jobs.</summary>
public sealed class TransferJobEngine : IAsyncDisposable
{
    private readonly TransferJobJournal _journal;
    private readonly Func<TransferJobPlan, CancellationToken, Task<TransferEndpoints>> _openEndpoints;
    private const int PipelineWorkers = 16;
    private readonly ConcurrencyGate _transferAdmission = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _discardGate = new(1, 1);
    public Func<TransferLocation, CancellationToken, Task<(ITransferEndpoint Endpoint, IDisposable? Owner)>>? OpenDiscardDestination { get; set; }
    public Action<string>? ForgetActivity { get; set; }

    public async Task ClearCancelledAsync()
    {
        foreach (var id in _journal.CancelledJobIds()) await CancelAsync(id).ConfigureAwait(false);
    }
    private readonly Dictionary<string, RunningJob> _running = new(StringComparer.Ordinal);
    private bool _disposed;
    public event Action<TransferJobSnapshot>? Changed;
    public event Action<ActivityEvent>? Activity;

    public TransferJobEngine(TransferJobJournal journal, Func<TransferLocation, ITransferEndpoint> endpointFactory, int workers = 4)
        : this(journal, (plan, _) =>
        {
            var sameContainer = plan.Source.Provider != "local" && plan.Source.Provider == plan.Destination.Provider &&
                plan.Source.ContainerId == plan.Destination.ContainerId;
            var nested = sameContainer && plan.Source.AccountId == plan.Destination.AccountId
                ? TransferValidation.NestedDestination(plan.Source.Path, plan.Destination.Path, caseSensitive: false) : null;
            return Task.FromResult(new TransferEndpoints(endpointFactory(plan.Source), endpointFactory(plan.Destination))
                { DiscoverBeforeWriting = sameContainer, NestedDestination = nested });
        }, workers) { }

    public TransferJobEngine(TransferJobJournal journal, Func<TransferJobPlan, CancellationToken, Task<TransferEndpoints>> openEndpoints, int workers = 4)
    {
        if (workers is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(workers));
        _journal = journal; _openEndpoints = openEndpoints;
        _transferAdmission.Configure(workers);
    }

    /// <summary>Apply transfer preferences to running jobs without discarding their queues or checkpoints.</summary>
    public void ConfigureWorkers(int workers)
    {
        if (workers is < 1 or > PipelineWorkers) throw new ArgumentOutOfRangeException(nameof(workers));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _transferAdmission.Configure(workers);
        }
    }

    public Task CreateAsync(TransferJobPlan plan, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) { ObjectDisposedException.ThrowIf(_disposed, this); _journal.Create(plan); }
        Publish(plan.Id);
        return Task.CompletedTask;
    }

    public Task RunAsync(string jobId, CancellationToken cancellationToken = default) => Start(jobId, false, cancellationToken);
    public Task ResumeAsync(string jobId, CancellationToken cancellationToken = default) => Start(jobId, true, cancellationToken);

    private Task Start(string jobId, bool retryFailures, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running.TryGetValue(jobId, out var existing)) return existing.Task;
            var job = _journal.FindJob(jobId);
            if (job is null || job.State is TransferJobState.Completed or TransferJobState.Cancelled) return Task.CompletedTask;
            var runtime = new RunningJob(CancellationTokenSource.CreateLinkedTokenSource(cancellationToken));
            _running.Add(jobId, runtime);
            runtime.Task = Task.Run(() => ExecuteAsync(jobId, runtime, retryFailures), CancellationToken.None);
            return runtime.Task;
        }
    }

    public bool BeginBackupPass(string jobId, IReadOnlyList<string>? reviewedPaths = null)
    {
        lock (_gate) return !_running.ContainsKey(jobId) && _journal.BeginBackupPass(jobId, reviewedPaths);
    }

    public void WaitForConnectors(string jobId)
    {
        lock (_gate)
        {
            if (_running.ContainsKey(jobId) || _journal.FindJob(jobId) is not { State: not (TransferJobState.Completed or TransferJobState.Cancelled) }) return;
            _journal.SetState(jobId, TransferJobState.Paused, TransferJobJournal.WaitingForConnectors);
        }
        Publish(jobId);
    }

    public Task PauseAsync(string jobId) => StopAsync(jobId, TransferJobState.Paused);
    public Task CancelAsync(string jobId) => StopAsync(jobId, TransferJobState.Cancelled);
    private async Task StopAsync(string jobId, TransferJobState state)
    {
        Task? work;
        lock (_gate)
        {
            var job = _journal.FindJob(jobId);
            if (job is null || (job.State == TransferJobState.Completed && !(job.Plan.IsFolderBackup && state == TransferJobState.Cancelled)) || (job.State == TransferJobState.Cancelled && state != TransferJobState.Cancelled)) return;
            _journal.SetState(jobId, state);
            work = null;
            if (_running.TryGetValue(jobId, out var runtime))
            {
                runtime.StopState = state;
                runtime.Cancellation.Cancel();
                work = runtime.Task;
            }
        }
        Publish(jobId);
        if (work is not null) await work.ConfigureAwait(false);
        if (state != TransferJobState.Cancelled) return;
        await _discardGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_journal.FindJob(jobId) is not { } job) return;
            try
            {
                var pending = _journal.UnfinishedUploads(jobId);
                if (pending.Count > 0)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    ITransferEndpoint destination;
                    IDisposable? owner;
                    if (OpenDiscardDestination is { } open) (destination, owner) = await open(job.Plan.Destination, timeout.Token).ConfigureAwait(false);
                    else if (job.Plan.Destination.Provider == "local") (destination, owner) = (new LocalTransferEndpoint(job.Plan.Destination), null);
                    else
                    {
                        var endpoints = await _openEndpoints(job.Plan, timeout.Token).ConfigureAwait(false);
                        (destination, owner) = (endpoints.Destination, endpoints);
                    }
                    using var lifetime = owner;
                    if (destination.Location != job.Plan.Destination) throw new IOException("The saved upload belongs to a different destination.");
                    Exception? firstFailure = null;
                    foreach (var upload in pending)
                    {
                        timeout.Token.ThrowIfCancellationRequested();
                        try { await destination.DiscardUploadAsync(Request(job.Plan, upload.Entry), upload.Entry, upload.Checkpoint!, timeout.Token).ConfigureAwait(false); }
                        catch (Exception error) when (error is not OperationCanceledException) { firstFailure ??= error; }
                    }
                    if (firstFailure is not null) throw new IOException("A provider could not confirm removal of every unfinished upload.", firstFailure);
                }
            }
            catch (Exception error)
            {
                Activity?.Invoke(new(DateTimeOffset.UtcNow, ActivityKind.Error, job.Plan.Destination.DisplayName,
                    "Transfer cancelled. Cleanup of an unfinished upload could not be confirmed: " + error.Message, Completed: false));
            }
            ForgetActivity?.Invoke(jobId);
            lock (_gate) _journal.RemoveCancelled(jobId);
        }
        finally { _discardGate.Release(); }
    }

    public IReadOnlyList<TransferJobSnapshot> Snapshots() => _journal.Snapshots().Select(ApplyLive).ToArray();

    private async Task ExecuteAsync(string jobId, RunningJob runtime, bool retryFailures)
    {
        var token = runtime.Cancellation.Token;
        try
        {
            var job = _journal.GetJob(jobId);
            using var endpoints = await _openEndpoints(job.Plan, token).ConfigureAwait(false);
            var ordered = endpoints.NestedDestination is not null && job.Plan.Operation == TransferOperation.Copy && job.Plan.IncludeDestinationContents;
            if (ordered) _journal.IndexNestedTransfer();
            var source = endpoints.Source;
            var destination = endpoints.Destination;
            if (source.Location != job.Plan.Source || destination.Location != job.Plan.Destination)
                throw new InvalidDataException("A saved transfer resolved to a different account or folder.");
            _journal.ResetUnfinished(jobId, retryFailures);
            _journal.SetState(jobId, job.DiscoveryComplete ? TransferJobState.Running : TransferJobState.Discovering);
            Publish(jobId);
            var wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(PipelineWorkers)
            { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = false, SingleWriter = true });
            var verification = Channel.CreateBounded<VerificationWork>(new BoundedChannelOptions(PipelineWorkers * 2)
            { FullMode = BoundedChannelFullMode.Wait, SingleReader = false, SingleWriter = false });
            var discoveryDone = job.DiscoveryComplete ? 1 : 0;

            async Task DiscoverAsync()
            {
                try
                {
                    var saved = job;
                    while (!saved.DiscoveryComplete)
                    {
                        token.ThrowIfCancellationRequested();
                        var page = await source.DiscoverAsync(saved.Cursor, job.Plan.Exclusions, ordered ? null : endpoints.NestedDestination, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        _journal.SaveDiscovery(jobId, page, endpoints.NestedDestination, endpoints.CaseSensitive);
                        saved = _journal.GetJob(jobId);
                        for (var i = 0; i < PipelineWorkers; i++) wake.Writer.TryWrite(true);
                        Publish(jobId);
                    }
                    _journal.SetState(jobId, TransferJobState.Running);
                }
                finally
                {
                    Volatile.Write(ref discoveryDone, 1);
                    wake.Writer.TryComplete();
                }
            }

            async Task TransferAsync()
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var item = _journal.Claim(jobId, ordered);
                    if (item is null)
                    {
                        if (Volatile.Read(ref discoveryDone) != 0) return;
                        if (!await wake.Reader.WaitToReadAsync(token).ConfigureAwait(false)) continue;
                        wake.Reader.TryRead(out _);
                        continue;
                    }
                    var live = new LiveItem(item.Entry, item.Bytes);
                    runtime.Items[item.Entry.Id] = live;
                    try
                    {
                        var file = new ReadAheadSource(source.OpenSource(item.Entry));
                        var request = Request(job.Plan, item.Entry);
                        if (item.Receipt is not null)
                        {
                            TransferValidation.ValidateReceipt(item.Entry, item.Receipt, request.OperationId);
                            if (!TransferConflictNames.IsAllowedTarget(request, item.Receipt.RelativePath, job.Plan.Destination.Provider))
                                throw new InvalidDataException("The saved receipt points to a different destination path.");
                            live.State = TransferItemState.Verifying;
                            await SubmitVerificationAsync(new(item, file)).ConfigureAwait(false);
                            continue;
                        }
                        TransferReceipt? receipt;
                        await TransferResources.RelayReconciliation.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            receipt = await destination.ReconcileAsync(request, file, item.Checkpoint, token).ConfigureAwait(false);
                        }
                        finally { TransferResources.RelayReconciliation.Release(); }
                        if (receipt is null)
                        {
                            await _transferAdmission.EnterAsync(token).ConfigureAwait(false);
                            try
                            {
                                // The destination validates the source before mutation. A
                                // second engine check here repeats mutable-provider metadata
                                // requests without strengthening the adapter's later check.
                                await TransferResources.RelayTransfers.WaitAsync(token).ConfigureAwait(false);
                                try
                                {
                                    token.ThrowIfCancellationRequested();
                                    live.State = TransferItemState.Transferring;
                                    receipt = await destination.UploadAsync(request, file, item.Checkpoint, (checkpoint, ct) =>
                                    {
                                        ct.ThrowIfCancellationRequested();
                                        if (checkpoint.Provider != job.Plan.Destination.Provider) throw new InvalidDataException("A checkpoint belongs to a different provider.");
                                        _journal.SaveCheckpoint(jobId, item.Entry, checkpoint);
                                        live.AcknowledgedBytes = checkpoint.AcknowledgedBytes;
                                        return Task.CompletedTask;
                                    }, new InlineProgress(value => Progress(runtime, live, value)), token).ConfigureAwait(false);
                                }
                                finally { TransferResources.RelayTransfers.Release(); }
                            }
                            finally { _transferAdmission.Exit(); }
                        }
                        if (!TransferConflictNames.IsAllowedTarget(request, receipt.RelativePath, job.Plan.Destination.Provider))
                            throw new InvalidDataException("The destination created an unexpected file name.");
                        // An acknowledged receipt is durable before source revalidation or expensive verification.
                        _journal.SaveReceipt(jobId, item.Entry, receipt, request.OperationId);
                        live.Bytes = live.AcknowledgedBytes = item.Entry.Size;
                        live.State = TransferItemState.Verifying;
                        await SubmitVerificationAsync(new(item with { Receipt = receipt, Bytes = item.Entry.Size }, file)).ConfigureAwait(false);
                    }
                    catch (TransferSkippedException)
                    {
                        _journal.Finish(jobId, item.Entry, skipped: true);
                        runtime.Items.TryRemove(item.Entry.Id, out _);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        if (await SkipChangedBackupItemAsync(item, error).ConfigureAwait(false)) continue;
                        Fail(jobId, item.Entry, error, runtime);
                        if (ordered) throw;
                    }
                }
            }

            async Task SubmitVerificationAsync(VerificationWork work)
            {
                // A nested source may be the next item's destination. Verify the original copy before
                // another write can replace its source.
                if (ordered) await VerifyItemAsync(work).ConfigureAwait(false);
                else await verification.Writer.WriteAsync(work, token).ConfigureAwait(false);
            }

            async Task VerifyAsync()
            {
                await foreach (var work in verification.Reader.ReadAllAsync(token).ConfigureAwait(false))
                    await VerifyItemAsync(work).ConfigureAwait(false);
            }

            async Task VerifyItemAsync(VerificationWork work)
            {
                var item = work.Item;
                try
                {
                    var file = work.Source;
                    if (item.Receipt is null) throw new InvalidDataException("Verification requires a durable destination receipt.");
                    if (item.DeleteStarted && item.Verified && await source.IsSourceDeletedAsync(item.Entry, token).ConfigureAwait(false))
                    {
                        _journal.Finish(jobId, item.Entry);
                        runtime.Items.TryRemove(item.Entry.Id, out _);
                        return;
                    }
                    await file.ValidateAsync(token).ConfigureAwait(false);
                    await TransferResources.Verification.WaitAsync(token).ConfigureAwait(false);
                    TransferReceipt verifiedReceipt;
                    try { verifiedReceipt = await destination.VerifyReceiptAsync(item.Receipt, file, token).ConfigureAwait(false); }
                    finally { TransferResources.Verification.Release(); }
                    await file.ValidateAsync(token).ConfigureAwait(false);
                    if (verifiedReceipt != item.Receipt)
                        _journal.SaveReceipt(jobId, item.Entry, verifiedReceipt, Request(job.Plan,item.Entry).OperationId);
                    if (job.Plan.Operation == TransferOperation.Move && !item.Entry.IsFolder)
                    {
                        _journal.SetItemState(jobId, item.Entry.Id, TransferItemState.DeletingSource);
                        if (runtime.Items.TryGetValue(item.Entry.Id, out var live)) live.State = TransferItemState.DeletingSource;
                        token.ThrowIfCancellationRequested();
                        await source.DeleteSourceAsync(item.Entry with { Sha1 = item.Entry.Sha1 ?? verifiedReceipt.Sha1 }, token).ConfigureAwait(false);
                    }
                    _journal.Finish(jobId, item.Entry);
                    runtime.Items.TryRemove(item.Entry.Id, out _);
                    var message = item.Entry.IsFolder ? "Destination folder verified" : job.Plan.Operation == TransferOperation.Move
                        ? "Cloud transfer verified; unchanged source file moved" : "Transfer completed and verified";
                    if (job.Plan.Destination.Provider == "local" && verifiedReceipt.Data?.GetValueOrDefault("recoveryRelativePath") is { } original)
                        message += ". Previous local copy retained at " + Path.Combine(job.Plan.Destination.Path, original.Replace('/', Path.DirectorySeparatorChar));
                    Activity?.Invoke(new(DateTimeOffset.UtcNow, job.Plan.Destination.Provider == "local" ? ActivityKind.Download : ActivityKind.Upload, item.Entry.RelativePath,
                        message,
                        item.Entry.Size) { TransferJobId = jobId });
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    if (await SkipChangedBackupItemAsync(item, error).ConfigureAwait(false)) return;
                    Fail(jobId, item.Entry, error, runtime);
                    if (ordered) throw;
                }
            }

            async Task<bool> SkipChangedBackupItemAsync(JournalItem item, Exception error)
            {
                if (!job.Plan.IsFolderBackup || error is not IOException) return false;
                // Only the local source can establish that the saved revision has disappeared.
                try { await source.OpenSource(item.Entry).ValidateAsync(token).ConfigureAwait(false); }
                catch (TransferSourceChangedException)
                {
                    var checkpoint = _journal.UnfinishedUpload(jobId, item.Entry.Id);
                    if (checkpoint is not null)
                        await destination.DiscardUploadAsync(Request(job.Plan, item.Entry), item.Entry, checkpoint, token).ConfigureAwait(false);
                    _journal.Finish(jobId, item.Entry, skipped: true);
                    runtime.Items.TryRemove(item.Entry.Id, out _);
                    return true;
                }
                return false;
            }

            async Task ProduceAsync()
            {
                try
                {
                    // Freeze the source inventory before writing into a shared container. The journal keeps it off the managed heap.
                    if (endpoints.DiscoverBeforeWriting) await GuardAsync(DiscoverAsync).ConfigureAwait(false);
                    var transfers = Enumerable.Range(0, ordered ? 1 : PipelineWorkers).Select(_ => GuardAsync(TransferAsync));
                    await Task.WhenAll(endpoints.DiscoverBeforeWriting ? transfers : transfers.Append(GuardAsync(DiscoverAsync))).ConfigureAwait(false);
                }
                catch { runtime.Cancellation.Cancel(); throw; }
                finally { verification.Writer.TryComplete(); }
            }
            async Task RefreshAsync()
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                try { while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false)) Publish(jobId); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
            var refresh = RefreshAsync();
            try
            {
                var consumers = Enumerable.Range(0, 8).Select(_ => GuardAsync(VerifyAsync)).ToArray();
                await Task.WhenAll(consumers.Append(ProduceAsync())).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var unfinished = _journal.HasUnfinished(jobId);
                if (!unfinished && job.Plan.Operation == TransferOperation.Move && source is ITransferFolderCleanup folders)
                {
                    var comparison = endpoints.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                    while (_journal.MovedFolders(jobId) is { Count: > 0 } batch)
                    {
                        foreach (var folder in batch)
                        {
                            token.ThrowIfCancellationRequested();
                            var relative = folder.RelativePath.TrimEnd('/');
                            if (endpoints.NestedDestination?.StartsWith(relative + "/", comparison) != true &&
                                !await folders.RemoveMovedFolderAsync(folder, token).ConfigureAwait(false))
                                Activity?.Invoke(new(DateTimeOffset.UtcNow, ActivityKind.Information, relative,
                                    "Moved the eligible contents. The source folder was retained because its safe removal could not be confirmed.") { TransferJobId = jobId });
                            _journal.FinishFolderCleanup(jobId, folder.Id);
                        }
                    }
                }
                _journal.SetState(jobId, unfinished ? TransferJobState.Attention : TransferJobState.Completed,
                    unfinished ? "Some files need attention. Completed copies and checkpoints are retained." : null);
            }
            finally { runtime.Cancellation.Cancel(); await refresh.ConfigureAwait(false); }
            async Task GuardAsync(Func<Task> work)
            {
                try { await work().ConfigureAwait(false); }
                catch { runtime.Cancellation.Cancel(); throw; }
            }
        }
        catch (OperationCanceledException) when (runtime.Cancellation.IsCancellationRequested)
        {
            _journal.ResetUnfinished(jobId, false);
            _journal.SetState(jobId, runtime.StopState ?? TransferJobState.Paused);
        }
        catch (Exception error)
        {
            _journal.ResetUnfinished(jobId, false);
            _journal.SetState(jobId, TransferJobState.Attention, error.Message);
            Activity?.Invoke(new(DateTimeOffset.UtcNow, ActivityKind.Error, jobId, error.Message, Completed: false) { TransferJobId = jobId });
        }
        finally
        {
            lock (_gate) { _running.Remove(jobId); runtime.Cancellation.Dispose(); }
            Publish(jobId);
        }
    }

    private void Fail(string jobId, TransferEntry entry, Exception error, RunningJob runtime)
    {
        _journal.SetItemState(jobId, entry.Id, TransferItemState.Attention, error.Message);
        runtime.Items.TryRemove(entry.Id, out _);
        Activity?.Invoke(new(DateTimeOffset.UtcNow, ActivityKind.Error, entry.RelativePath, error.Message, Completed: false) { TransferJobId = jobId });
    }

    public static TransferUploadRequest Request(TransferJobPlan plan, TransferEntry entry)
    {
        var identity = plan.Id + "|" + entry.Id + "|" + entry.Version;
        if (plan.IsFolderBackup) identity += "|" + entry.RelativePath;
        var operation = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        var path = entry.RelativePath.TrimEnd('/');
        var policy = plan.ConflictPolicy;
        // Adapters select a stable alternate name only when the original is
        // occupied, and persist that selected target in their checkpoint.
        if (entry.IsFolder && policy == TransferConflictPolicy.Rename) policy = TransferConflictPolicy.Replace;
        return new(operation, path, policy);
    }

    private static void Progress(RunningJob runtime, LiveItem live, TransferProgress value)
    {
        lock (live.Gate)
        {
            if (value.TotalBytes != live.Entry.Size) throw new InvalidDataException("The provider reported a different source length.");
            var bytes = Math.Clamp(value.Bytes, 0, value.TotalBytes);
            if (value.IsBaseline) live.Speed.Reset(bytes);
            else
            {
                live.Speed.Sample(bytes);
                var added = Math.Max(0, bytes - live.Bytes);
                lock (runtime.SpeedGate)
                {
                    runtime.PayloadBytes += added;
                    runtime.Speed.Sample(runtime.PayloadBytes);
                }
            }
            live.Bytes = bytes;
        }
    }

    private TransferJobSnapshot ApplyLive(TransferJobSnapshot snapshot)
    {
        RunningJob? runtime;
        lock (_gate) _running.TryGetValue(snapshot.Plan.Id, out runtime);
        if (runtime is null) return snapshot;
        long additional = 0;
        var liveItems = runtime.Items.Values.ToArray();
        foreach (var live in liveItems) additional += Math.Max(0, live.Bytes - live.AcknowledgedBytes);
        var window = snapshot.Items.ToDictionary(item => item.Id, StringComparer.Ordinal);
        foreach (var live in liveItems)
            window[live.Entry.Id] = new(live.Entry.Id, live.Entry.RelativePath, live.State, live.Bytes, live.Entry.Size,
                live.State == TransferItemState.Transferring ? live.Speed.BytesPerSecond : 0, null);
        var transferred = Math.Min(snapshot.TotalBytes, snapshot.TransferredBytes + additional);
        return snapshot with { TransferredBytes = transferred, RemainingBytes = Math.Max(0, snapshot.RemainingBytes - additional),
            QueuedFiles = snapshot.QueuedFiles + liveItems.Count(item => item.State == TransferItemState.Queued),
            BytesPerSecond = liveItems.Any(item => item.State == TransferItemState.Transferring) ? runtime.Speed.BytesPerSecond : 0,
            Items = window.Values.OrderBy(item => item.State == TransferItemState.Queued ? 1 : 0).Take(256).ToArray() };
    }
    private void Publish(string jobId)
    {
        lock (_gate)
        {
            if (Changed is not null && _journal.FindJob(jobId) is not null)
                Changed(ApplyLive(_journal.Snapshot(jobId)));
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] work;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            work = _running.Values.Select(runtime => runtime.Task).ToArray();
            foreach (var runtime in _running.Values)
            {
                // A graceful app shutdown is an interruption, not the user's Pause choice.
                // Keep its durable running intent so the next startup continues it automatically.
                runtime.StopState ??= TransferJobState.Running;
                runtime.Cancellation.Cancel();
            }
        }
        await Task.WhenAll(work).ConfigureAwait(false);
        await _discardGate.WaitAsync().ConfigureAwait(false);
        try { _journal.Dispose(); } finally { _discardGate.Release(); }
        // Provider connection pools remain owned by the account controller.
    }

    private sealed class RunningJob(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task Task { get; set; } = Task.CompletedTask;
        public TransferJobState? StopState { get; set; }
        public ConcurrentDictionary<string, LiveItem> Items { get; } = new(StringComparer.Ordinal);
        public object SpeedGate { get; } = new();
        public TransferSpeedMeter Speed { get; } = new();
        public long PayloadBytes;
    }
    private sealed record VerificationWork(JournalItem Item, ITransferSourceFile Source);
    private sealed class LiveItem(TransferEntry entry, long baseline)
    {
        public object Gate { get; } = new();
        public TransferEntry Entry { get; } = entry;
        public TransferItemState State = TransferItemState.Queued;
        public long Bytes = baseline;
        public long AcknowledgedBytes = baseline;
        public TransferSpeedMeter Speed { get; } = new();
    }
    private sealed class InlineProgress(Action<TransferProgress> action) : IProgress<TransferProgress>
    { public void Report(TransferProgress value) => action(value); }
    private sealed class ReadAheadSource(ITransferSourceFile source) : ITransferSourceFile
    {
        public TransferEntry Entry => source.Entry;
        public ITransferSourceFile ProviderSource => source.ProviderSource;
        public bool HasContentBoundVersion => source.HasContentBoundVersion;
        public Task ValidateAsync(CancellationToken cancellationToken = default) => source.ValidateAsync(cancellationToken);
        public async Task<Stream> OpenReadAsync(long offset, long length, CancellationToken cancellationToken = default)
        {
            var stream = await source.OpenReadAsync(offset, length, cancellationToken).ConfigureAwait(false);
            return length > 256 * 1024 ? new BoundedReadAheadStream(stream, cancellationToken) : stream;
        }
    }
}
