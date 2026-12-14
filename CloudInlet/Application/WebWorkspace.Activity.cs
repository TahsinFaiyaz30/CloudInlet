using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using CloudInlet.Core;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Application;

internal sealed partial class WebWorkspace
{
    internal ActivityPublisher ActivityFor(TransferLocation location, string prefix,
        Func<TransferLocation, bool>? sameAccount = null) => new(this, location, prefix, sameAccount);
    private sealed record Presence(bool Watching);
    private sealed record Step(string Phase, string? Message, long? Bytes, long? TotalBytes, int? Versions, int? TotalVersions);
    private sealed record Report(string Id, string Path, string State, string Operation, Step Step);

    // The desktop credential never leaves the workspace API. Independent gateways
    // expose their own owner-ticket feed instead of receiving the desktop proof.
    internal sealed class ActivityPublisher(WebWorkspace workspace, TransferLocation root, string prefix, Func<TransferLocation, bool>? sameAccount)
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, Report> _batch = new(StringComparer.Ordinal);
        private Task? _sending;
        private long _nextProgress;
        private readonly string _session = Guid.NewGuid().ToString("N");

        internal Action<SyncSnapshot> Status(Action<SyncSnapshot> forward) => value =>
        {
            forward(value);
            Observe(value);
        };
        internal Action<ActivityEvent> Events(Action<ActivityEvent> forward) => value =>
        {
            Finish(value);
            forward(value);
        };
        internal void Observe(SyncSnapshot snapshot)
        {
            if (snapshot.DeletionItem is { } deletion) Publish(deletion);
            if (snapshot.State is ClientState.UpToDate or ClientState.NotConnected)
            {
                // Forget cancelled or superseded work without inventing completion.
                lock (_gate) _operations.Clear();
            }
            foreach (var item in snapshot.Transfers)
                if (item.Phase is not (TransferPhase.Queued or TransferPhase.Retrying)) Publish(item);
        }

        internal void Finish(ActivityEvent item)
        {
            if (item.Kind is not (ActivityKind.Upload or ActivityKind.Download or ActivityKind.Delete or
                ActivityKind.Restore or ActivityKind.Error or ActivityKind.Waiting) || item.Path.Length == 0) return;
            var state = item.Kind is ActivityKind.Error or ActivityKind.Waiting ? "failed" : "completed";
            Queue(item.Path.TrimEnd('/'), state, item.Kind.ToString().ToLowerInvariant(), new("finished", null, null, null, null, null));
        }

        internal void Publish(TransferSnapshot item)
        {
            var del = item.Deletion;
            var phase = del?.Stage switch
            {
                CloudDeletionStage.CopyingToTrash => "copying",
                CloudDeletionStage.AwaitingConfirmation => "waiting",
                CloudDeletionStage.DeletingVersions => "deleting",
                CloudDeletionStage.RemovingOriginal => "removing",
                CloudDeletionStage.VerifyingTrash => "verifying",
                CloudDeletionStage.Checking => "checking",
                _ => item.Phase.ToString().ToLowerInvariant()
            };
            var copying = del?.Stage == CloudDeletionStage.CopyingToTrash;
            var transfer = del is null && item.Phase is TransferPhase.Downloading or TransferPhase.Uploading;
            Queue(item.RelativePath, item.Phase == TransferPhase.Paused ? "paused" : "running",
                del?.Stage == CloudDeletionStage.DeletingVersions ? "purge" : item.Kind.ToString().ToLowerInvariant(),
                new(phase, item.OperationLabel,
                    copying && del!.BytesCopied > 0 ? del.BytesCopied : transfer ? item.Bytes : null,
                    copying ? del!.TotalBytes : transfer ? item.TotalBytes : null,
                    del?.TotalVersions > 0 ? del.VersionsDeleted : null, del?.TotalVersions));
        }

        private readonly Dictionary<string, (string Name, string Phase)> _operations = new(StringComparer.Ordinal);
        private void Queue(string relative, string state, string operation, Step step)
        {
            if (relative.Length is 0 or > 1024 || relative.Contains('\\') || relative.StartsWith('/') ||
                relative.Split('/').Any(p => p is "." or "..") || relative.Any(char.IsControl)) return;
            lock (_gate)
            {
                var terminal = state is "completed" or "failed";
                var known = _operations.TryGetValue(relative, out var previous);
                if (terminal)
                {
                    if (!known) return;
                    _operations.Remove(relative);
                    operation = previous.Name;
                }
                else
                {
                    if (!known && step.Phase == "verifying" && operation is "upload" or "download") return;
                    if (known && previous == (operation, step.Phase) && Environment.TickCount64 < _nextProgress) return;
                    if (!known && _operations.Count >= 128) return;
                    _operations[relative] = (operation, step.Phase);
                }
                if (_batch.Count >= 128 && !_batch.ContainsKey(relative)) _batch.Remove(_batch.Keys.First());
                var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_session + relative)));
                _batch[relative] = new(id, relative, state, operation, step);
                _sending ??= Task.Run(SendAsync);
            }
        }
        internal Task DrainAsync() { lock (_gate) return _sending ?? Task.CompletedTask; }

        private async Task SendAsync()
        {
            while (true)
            {
                Report[] batch;
                lock (_gate)
                {
                    if (_batch.Count == 0) { _sending = null; return; }
                    batch = _batch.Values.Take(64).ToArray();
                    foreach (var item in batch) _batch.Remove(item.Path);
                }
                var watching = false;
                try
                {
                    if (workspace.IsConfigured && workspace.Load() is { WorkspaceId: not null, SetupComplete: true } profile)
                    {
                        foreach (var folder in profile.Folders)
                        {
                            if (!folder.Live || folder.Protocol == "gateway-v1" || folder.ConnectionId is not { } id ||
                                !ValidId(id) || folder.Until <= DateTimeOffset.UtcNow ||
                                folder.Location.Provider != root.Provider || folder.Location.ContainerId != root.ContainerId ||
                                (folder.Location.AccountId != root.AccountId && sameAccount?.Invoke(folder.Location) != true)) continue;
                            var scope = folder.Location.Path.Trim('/');
                            if (scope.Length > 0) scope += "/";
                            var items = new List<Report>();
                            foreach (var row in batch)
                            {
                                var name = row.Path.StartsWith(".cloudinlet/", StringComparison.Ordinal)
                                    ? row.Path[".cloudinlet/".Length..] : row.Path;
                                var key = string.Join('/', new[] { prefix.Trim('/'), name }.Where(s => s.Length > 0));
                                if (!key.StartsWith(scope, StringComparison.Ordinal) || key.Length <= scope.Length ||
                                    key.Length - scope.Length > 1024) continue;
                                items.Add(row with { Path = key[scope.Length..] });
                            }
                            if (items.Count == 0) continue;
                            watching |= await workspace.SendActivityAsync(profile, id, items).ConfigureAwait(false);
                        }
                    }
                }
                catch (Exception) { /* Activity is best effort. It cannot fail or block a file operation. */ }
                lock (_gate) _nextProgress = Environment.TickCount64 + (watching ? 800 : 15000);
                await Task.Delay(300).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> SendActivityAsync(WebProfile profile, string connection, List<Report> items)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var request = Authorized(profile, HttpMethod.Post, "/api/changes/" + connection + "/activity?workspaceId=" + profile.WorkspaceId);
        request.Content = JsonContent.Create(new { items }, options: Json);
        using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        return response.IsSuccessStatusCode &&
            (await response.Content.ReadFromJsonAsync<Presence>(cancellationToken: timeout.Token).ConfigureAwait(false))?.Watching == true;
    }
}
