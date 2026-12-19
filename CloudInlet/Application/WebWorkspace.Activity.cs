using System.Net.Http.Json;
using System.Security.Cryptography;
using CloudInlet.Core;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Application;

internal sealed partial class WebWorkspace
{
    internal ActivityPublisher ActivityFor(TransferLocation location, string prefix,
        Func<TransferLocation, bool>? sameAccount = null) => new(this, location, prefix, sameAccount);
    private sealed record Command(string Id)
    {
        [System.Text.Json.Serialization.JsonPropertyName("command")]
        public string? Action { get; init; }
    }
    private sealed record Presence(bool Watching, Command[]? Commands = null, bool ActiveFiles = false);
    private sealed record ActiveFile(string Path, string Phase, long? Bytes, long? TotalBytes);
    private sealed record Step(string Phase, string? Message, long? Bytes, long? TotalBytes, int? Versions, int? TotalVersions);
    private sealed record Report(string Id, string Path, string State, string Operation, Step Step, bool Controllable)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public string? SelectionName { get; init; }
        [System.Text.Json.Serialization.JsonIgnore]
        public Core.Sync.CloudBatchDetails? Details { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ActiveFile[]? Files { get; init; }
    }

    // The desktop credential never leaves the workspace API. Independent gateways
    // expose their own owner-ticket feed instead of receiving the desktop proof.
    internal sealed class ActivityPublisher(WebWorkspace workspace, TransferLocation root, string prefix, Func<TransferLocation, bool>? sameAccount)
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, Report> _batch = new(StringComparer.Ordinal);
        private Task? _sending;
        private readonly Dictionary<string, (Report Last, CloudOperationControl Control)> _active = new(StringComparer.Ordinal);
        private bool _pulsing;
        private volatile bool _watching;
        // Only send additional fields to an owner feed that negotiated them.
        private readonly HashSet<string> _detailViewers = new(StringComparer.Ordinal);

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
            foreach (var other in snapshot.AdditionalDeletions) Publish(other);
            if (snapshot.State is ClientState.UpToDate or ClientState.NotConnected)
            {
                // Forget cancelled or superseded work without inventing completion.
                lock (_gate) { _operations.Clear(); _active.Clear(); }
            }
            foreach (var item in snapshot.Transfers)
                if (item.Phase is not (TransferPhase.Queued or TransferPhase.Retrying)) Publish(item);
        }

        internal void Finish(ActivityEvent item)
        {
            if (item.Kind is not (ActivityKind.Upload or ActivityKind.Download or ActivityKind.Delete or
                ActivityKind.Restore or ActivityKind.Move or ActivityKind.Copy or ActivityKind.Cancelled or ActivityKind.Error or ActivityKind.Waiting) || item.Path.Length == 0) return;
            var state = item.Kind switch
            {
                ActivityKind.Cancelled => "cancelled",
                ActivityKind.Error or ActivityKind.Waiting => "failed",
                _ => "completed"
            };
            Queue(item.Path.TrimEnd('/'), state, item.Kind.ToString().ToLowerInvariant(), new("finished", null, null, null, null, null), selectionName: item.SelectionName);
        }

        internal void Cancelled(string relative) =>
            Queue(relative, "cancelled", "download", new("stopped", null, null, null, null, null));

        internal void Publish(TransferSnapshot item)
        {
            var del = item.Deletion;
            var phase = del?.Stage switch
            {
                CloudDeletionStage.CopyingInStorage or CloudDeletionStage.CopyingToTrash => "copying",
                CloudDeletionStage.AwaitingConfirmation => "waiting",
                CloudDeletionStage.DeletingVersions => "deleting",
                CloudDeletionStage.RemovingOriginal => "removing",
                CloudDeletionStage.VerifyingCopy or CloudDeletionStage.VerifyingTrash => "verifying",
                CloudDeletionStage.Checking => "checking",
                _ => item.Phase.ToString().ToLowerInvariant()
            };
            var copying = del?.Stage is CloudDeletionStage.CopyingToTrash or CloudDeletionStage.CopyingInStorage;
            var transfer = del is null && item.Phase is TransferPhase.Downloading or TransferPhase.Uploading;
            if (del is null && item.Kind is ActivityKind.Move or ActivityKind.Copy)
                phase = item.Phase == TransferPhase.Verifying ? "verifying" : "copying";
            if (item.Control?.IsStopping == true) phase = "cancelling";
            else if (item.Control?.IsPausing == true) phase = "pausing";
            else if (item.Control?.IsPaused == true) phase = "paused";
            Queue(item.RelativePath, item.Control?.IsStopping == true ? "cancelling" : phase == "paused" ? "paused" : "running",
                del?.Stage == CloudDeletionStage.DeletingVersions ? "purge" : item.Kind.ToString().ToLowerInvariant(),
                new(phase, phase == "pausing" ? "Pausing…" : item.OperationLabel,
                    copying || del?.BytesCopied > 0 ? del!.BytesCopied : transfer ? item.Bytes : null,
                    copying || del?.BytesCopied > 0 ? del!.TotalBytes : transfer ? item.TotalBytes : null,
                    del?.TotalVersions > 0 ? del.VersionsDeleted : null, del?.TotalVersions), item.Control, item.SelectionName, item.Details);
        }

        private readonly Dictionary<string, (string Name, string Phase, string Id)> _operations = new(StringComparer.Ordinal);
        private void Queue(string relative, string state, string operation, Step step, CloudOperationControl? control = null, string? selectionName = null,
            Core.Sync.CloudBatchDetails? details = null)
        {
            if (relative.Length is 0 or > 1024 || relative.Contains('\\') || relative.StartsWith('/') ||
                relative.Split('/').Any(p => p is "." or "..") || relative.Any(char.IsControl)) return;
            lock (_gate)
            {
                var terminal = state is "completed" or "failed" or "cancelled";
                var known = _operations.TryGetValue(relative, out var previous);
                var id = previous.Id;
                var controlled = control is { CanPause: true, IsStopping: false, IsClosed: false };
                _active.TryGetValue(relative, out var active);
                if (terminal)
                {
                    if (!known) return;
                    _operations.Remove(relative);
                    _active.Remove(relative);
                    if (state == "failed" && (active.Control?.IsStopping == true || previous.Phase == "cancelling")) state = "cancelled";
                    operation = previous.Name;
                }
                else
                {
                    if (!known && step.Phase == "verifying" && operation is "upload" or "download") return;
                    if (!known || controlled && !ReferenceEquals(active.Control, control))
                        id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                    else if (controlled && (details is null || !_watching) && active.Last?.Step == step && previous.Name == operation && active.Last.State == state)
                        return;
                    if (!known && _operations.Count >= 128) return;
                    _operations[relative] = (operation, step.Phase, id);
                }
                // Always save the latest sample for the heartbeat. Suppressing
                // it before updating _active could replay 0 bytes for 15 seconds.
                var coalesce = controlled && active.Last is { } last && last.Id == id &&
                    last.State == state && last.Step.Phase == step.Phase && !_watching &&
                    (last.Step.Bytes is > 0 && step.Bytes < step.TotalBytes ||
                     last.Step.Versions is > 0 && step.Versions < step.TotalVersions);
                if (_batch.Count >= 128 && !_batch.ContainsKey(relative)) _batch.Remove(_batch.Keys.First());
                var report = new Report(id, relative, state, operation, step, controlled) { SelectionName = selectionName, Details = details };
                if (!coalesce || _batch.ContainsKey(relative)) _batch[relative] = report;
                if (controlled)
                {
                    _active[relative] = (report, control!);
                    if (!_pulsing && workspace.IsConfigured)
                    {
                        _pulsing = true;
                        _ = Task.Run(HeartbeatAsync);
                    }
                }
                else _active.Remove(relative);
                if (_batch.Count > 0) _sending ??= Task.Run(SendAsync);
            }
        }
        // A paused operation has no byte callbacks. Keep the same scoped ID alive
        // while it exists so the owner can resume it, even after reloading Web.
        private async Task HeartbeatAsync()
        {
            var first = true;
            while (true)
            {
                await Task.Delay(first || _watching ? 1000 : 4000).ConfigureAwait(false);
                first = false;
                lock (_gate)
                {
                    foreach (var (path, active) in _active.ToArray())
                    {
                        if (active.Control.IsClosed || active.Control.IsStopping)
                        {
                            _active.Remove(path);
                            continue;
                        }
                        _batch.TryAdd(path, active.Last);
                    }
                    if (_active.Count == 0) { _pulsing = false; return; }
                    _sending ??= Task.Run(SendAsync);
                }
            }
        }

        private void Apply(Command command, List<Report> sent)
        {
            if (!sent.Any(r => r.Id == command.Id && r.Controllable)) return;
            (Report Last, CloudOperationControl Control) active;
            lock (_gate) active = _active.Values.FirstOrDefault(value => value.Last.Id == command.Id);
            if (active.Control is not { IsClosed: false, IsStopping: false } control) return;
            switch (command.Action)
            {
                case "pause": control.SetPaused(true); break;
                case "resume": control.SetPaused(false); break;
                case "cancel": control.Cancel(); break;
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
                                // A loose selection can span the whole backup. Access to just
                                // its first file must never grant control of the entire group.
                                if (row.SelectionName is not null) name = row.SelectionName;
                                var key = string.Join('/', new[] { prefix.Trim('/'), name }.Where(s => s.Length > 0));
                                if (!key.StartsWith(scope, StringComparison.Ordinal) || key.Length <= scope.Length ||
                                    key.Length - scope.Length > 1024) continue;
                                ActiveFile[]? files = null;
                                if (row.Details is { } details && _detailViewers.Contains(id))
                                {
                                    var visible = new List<ActiveFile>();
                                    foreach (var item in details.ActiveItems())
                                    {
                                        var path = item.Path.TrimEnd('/');
                                        if (path.Length == 0 || path.Contains('\\') || path.Any(char.IsControl) ||
                                            path.Split('/').Any(p => p is "" or "." or ".." ||
                                                p.Equals(".cloudinlet", StringComparison.OrdinalIgnoreCase) ||
                                                p.Equals(".cloudbay", StringComparison.OrdinalIgnoreCase))) continue;
                                        var fileKey = string.Join('/', new[] { prefix.Trim('/'), path }.Where(p => p.Length > 0));
                                        if (!fileKey.StartsWith(scope, StringComparison.Ordinal) || fileKey.Length <= scope.Length ||
                                            fileKey.Length - scope.Length > 1024) continue;
                                        visible.Add(new(fileKey[scope.Length..], item.Stage,
                                            item.Progress?.BytesCopied, item.Progress?.TotalBytes));
                                    }
                                    if (visible.Count > 0) files = visible.ToArray();
                                }
                                items.Add(row with { Path = key[scope.Length..], Files = files });
                            }
                            if (items.Count == 0) continue;
                            var presence = await workspace.SendActivityAsync(profile, id, items).ConfigureAwait(false);
                            if (presence is { Watching: true, ActiveFiles: true }) _detailViewers.Add(id);
                            else _detailViewers.Remove(id);
                            watching |= presence?.Watching == true;
                            if (presence?.Commands is { Length: <= 64 } commands)
                                foreach (var command in commands) Apply(command, items);
                        }
                    }
                }
                catch (Exception) { /* Activity is best effort. It cannot fail or block a file operation. */ }
                lock (_gate)
                {
                    _watching = watching;
                }
                await Task.Delay(300).ConfigureAwait(false);
            }
        }
    }

    private async Task<Presence?> SendActivityAsync(WebProfile profile, string connection, List<Report> items)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var request = Authorized(profile, HttpMethod.Post, "/api/changes/" + connection + "/activity?workspaceId=" + profile.WorkspaceId);
        request.Content = JsonContent.Create(new { items }, options: Json);
        using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        return response.IsSuccessStatusCode
            ? await response.Content.ReadFromJsonAsync<Presence>(cancellationToken: timeout.Token).ConfigureAwait(false)
            : null;
    }
}
