using System.Globalization;
using CloudInlet.Connectors;
using CloudInlet.Core;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Verification;

/// <summary>In-memory test storage. Its lock is the sole authority for all writers to these files.</summary>
public sealed class EditingFixture : IProviderConnector
{
    public string Id => "fixture.conditional";
    public ConnectorCapabilities Capabilities => ConnectorCapabilities.Browse | ConnectorCapabilities.Read |
        ConnectorCapabilities.Write | ConnectorCapabilities.WebConditionalEdit | ConnectorCapabilities.WebOrganize;
    public IConnectorSession Open(ConnectorContext context) => new FixtureSession(Id, context);

    private sealed class FixtureSession(string provider, ConnectorContext context) : IConnectorSession, IConnectorFolderScope,
        ITransferEndpoint, IConditionalWebEditEndpoint, IWebOrganizeEndpoint
    {
        private sealed record FileState(TransferEntry Entry, byte[] Bytes);
        private readonly object _store = new();
        private readonly Dictionary<string, FileState> _files = new(StringComparer.Ordinal)
        {
            ["records/draft.txt"] = Initial("records/draft.txt"),
            ["records-adjacent/other.txt"] = Initial("records-adjacent/other.txt")
        };
        private int _arrivals;
        private long _revision = 1;
        private readonly TaskCompletionSource _bothWriters = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TransferLocation Location { get; } = new(provider, context.AccountId, "fixtures", "root", "", "Edit fixture");
        private static FileState Initial(string path) => new(new(path, path, "1", 4, DateTimeOffset.UnixEpoch), "test"u8.ToArray());
        public Task<IReadOnlyList<TransferLocation>> GetRootsAsync(string accountId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TransferLocation>>(accountId == Location.AccountId ? [Location] : []);
        public Task<TransferFolderScope> GetFolderScopeAsync(TransferLocation location, CancellationToken ct) =>
            Task.FromResult(location == Location ? new TransferFolderScope(Location.AccountId, "", true) { IsFixedPrefix = true } :
                throw new InvalidDataException("Unexpected location."));
        public ITransferEndpoint OpenEndpoint(TransferLocation location) => location == Location ? this : throw new InvalidDataException("Unexpected location.");
        public Task<TransferFolderPage> BrowseFoldersAsync(string? cursor, CancellationToken ct) => Task.FromResult(new TransferFolderPage([], null));
        public Task<TransferDiscoveryPage> DiscoverAsync(string? cursor, CancellationToken ct)
        {
            lock (_store) return Task.FromResult(new TransferDiscoveryPage(_files.Values.Select(s => s.Entry).ToArray(), null));
        }
        private FileState FindCurrent(TransferEntry entry)
        {
            if (!_files.TryGetValue(entry.RelativePath, out var value) || value.Entry != entry)
                throw new TransferSourceChangedException("The reviewed file changed.");
            return value;
        }
        public ITransferSourceFile OpenSource(TransferEntry entry)
        {
            lock (_store) return new Source(this, FindCurrent(entry).Entry);
        }
        private sealed class Source(FixtureSession owner, TransferEntry entry) : ITransferSourceFile
        {
            public TransferEntry Entry => entry;
            public bool HasContentBoundVersion => true;
            public Task ValidateAsync(CancellationToken ct)
            {
                lock (owner._store) owner.FindCurrent(entry);
                return Task.CompletedTask;
            }
            public Task<Stream> OpenReadAsync(long offset, long length, CancellationToken ct)
            {
                lock (owner._store) return Task.FromResult<Stream>(new MemoryStream(owner.FindCurrent(entry).Bytes, (int)offset, (int)length, false));
            }
        }
        public async Task<TransferEntry> ReplaceIfCurrentAsync(TransferEntry reviewed, WebEditFolder? selectedAncestor,
            ReadOnlyMemory<byte> contents, CancellationToken ct)
        {
            // The fixture can force two clients to reach the provider commit concurrently.
            if (context.Options?.GetValueOrDefault("meetAtCommit") == "true")
            {
                var position = Interlocked.Increment(ref _arrivals);
                if (position == 2) _bothWriters.TrySetResult();
                if (position <= 2) await _bothWriters.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            lock (_store)
            {
                ct.ThrowIfCancellationRequested();
                var current = FindCurrent(reviewed);
                if (selectedAncestor is { } folder && (folder.FolderId is not null ||
                    !current.Entry.RelativePath.StartsWith(folder.RelativePath + "/", StringComparison.Ordinal)))
                    throw new TransferSourceChangedException("The file moved outside the selected folder.");
                var next = current.Entry with { Version = (++_revision).ToString(CultureInfo.InvariantCulture),
                    Size = contents.Length, ModifiedUtc = DateTimeOffset.UtcNow };
                _files[reviewed.RelativePath] = new(next, contents.ToArray());
                return next;
            }
        }
        public bool CanWebCopy => true;
        public bool CanWebMove => true;
        public Task OrganizeAsync(WebOrganizeItem item, bool resumed, string? checkpoint,
            Func<string, Task> saveCheckpoint, CancellationToken ct)
        {
            lock (_store)
            {
                ct.ThrowIfCancellationRequested();
                var file = FindCurrent(item.Source);
                if (_files.ContainsKey(item.TargetPath) || resumed) throw new TransferConflictException("Review this operation.");
                var next = file.Entry with { Id = item.TargetPath, RelativePath = item.TargetPath,
                    Version = (++_revision).ToString(CultureInfo.InvariantCulture) };
                _files.Add(item.TargetPath, new(next, file.Bytes));
                if (item.Operation == TransferOperation.Move) _files.Remove(file.Entry.RelativePath);
                return Task.CompletedTask;
            }
        }
        public Task<TransferReceipt?> ReconcileAsync(TransferUploadRequest request, ITransferSourceFile source, TransferCheckpoint? checkpoint,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<TransferReceipt> UploadAsync(TransferUploadRequest request, ITransferSourceFile source, TransferCheckpoint? checkpoint,
            Func<TransferCheckpoint, CancellationToken, Task> save, IProgress<TransferProgress>? progress, CancellationToken ct) => throw new NotSupportedException();
        public Task VerifyAsync(TransferReceipt receipt, ITransferSourceFile source, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteSourceAsync(TransferEntry entry, CancellationToken ct) => throw new NotSupportedException();
    }
}
