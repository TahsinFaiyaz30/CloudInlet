#nullable enable
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using CloudInlet.Connectors;
using CloudInlet.Core;
using CloudInlet.Core.Transfers;

namespace Fixture.Storage;

public sealed class FixtureWindowsConnector : IProviderConnector, IConnectorSession, IWindowsSyncConnector, ICloudStore
{
    private static readonly ConcurrentDictionary<string, (CloudObject Version, byte[] Bytes)> Files = new();
    public string Id => "fixture.windows";
    public ConnectorCapabilities Capabilities => ConnectorCapabilities.Browse | ConnectorCapabilities.WindowsSync;
    public IConnectorSession Open(ConnectorContext context) => this;
    public Task<IReadOnlyList<TransferLocation>> GetRootsAsync(string accountId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TransferLocation>>([new(Id, accountId, "library", "", "", "Test library")]);
    public ITransferEndpoint OpenEndpoint(TransferLocation location) => throw new NotSupportedException();
    public Task<WindowsSyncBinding> OpenWindowsSyncAsync(TransferLocation location, CancellationToken ct) =>
        Task.FromResult(new WindowsSyncBinding("fixture-library", location.ContainerId, location.Path, this));
    public async IAsyncEnumerable<CloudObject> ListAsync(string container, string prefix, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        foreach (var entry in Files.Values.Where(v => v.Version.Key.StartsWith(prefix, StringComparison.Ordinal))) yield return entry.Version;
    }
    public async Task<CloudObject> UploadAsync(string container, string key, Stream source, long length, string sha1, DateTimeOffset modified,
        IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        using var bytes = new MemoryStream();
        await source.CopyToAsync(bytes, cancellationToken);
        var version = new CloudObject(Guid.NewGuid().ToString("N"), key, length, sha1, modified);
        Files[key] = (version, bytes.ToArray());
        return version;
    }
    public async Task DownloadAsync(CloudObject file, Stream output, long offset = 0, long? length = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var current = Files[file.Key];
        if (current.Version.FileId != file.FileId) throw new IOException("The test version changed.");
        await output.WriteAsync(current.Bytes.AsMemory((int)offset, (int)(length ?? file.Size - offset)), cancellationToken);
    }
    public Task HideAsync(string bucket, string key, CancellationToken ct = default) { Files.TryRemove(key, out _); return Task.CompletedTask; }
    public Task<IReadOnlyList<CloudObject>> VersionsAsync(string bucket, string key, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<CloudObject> RestoreAsync(string bucket, CloudObject version, CancellationToken ct = default) => throw new NotSupportedException();
    public void Dispose() { }
}
