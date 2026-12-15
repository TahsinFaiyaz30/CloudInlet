namespace CloudInlet.Core;

public readonly record struct PlaceholderFileState(bool IsPlaceholder, bool IsHydrated, bool HasLocalChanges);

/// <summary>A projection of provider Trash. These items never enter the live file manifest.</summary>
public interface ICloudTrashView
{
    // Only an explicit native delete of a known projection can authorize a purge.
    // Losing a placeholder or observing a missing file is never a delete request.
    void SetTrashDeleteHandler(Func<string, CloudObject, CancellationToken, Task>? handler) { }
    Task RefreshTrashAsync(IAsyncEnumerable<(string Path, CloudObject File)> items, CancellationToken token);
}

/// <summary>Read the immutable metadata that follows a same-root file rename without opening file data.</summary>
public interface IMovePlaceholderService
{
    CloudObject? ReadMoveIdentity(string path);
    Task RebindMovedFileAsync(string path, CloudObject source, CloudObject verified, CancellationToken token);
}

public interface IPlaceholderService : IAsyncDisposable
{
    Task ConnectAsync(string rootPath, string accountIdentity, HydrationHandler hydrate, CancellationToken cancellationToken = default);
    Task CreateOrUpdateAsync(string fullPath, CloudObject file, bool inSync, CancellationToken cancellationToken = default);
    Task MarkInSyncAsync(string fullPath, CloudObject file, CancellationToken cancellationToken = default);
    Task MarkDirectoryInSyncAsync(string fullPath, CancellationToken cancellationToken) => Task.CompletedTask;
    bool IsPlaceholder(string fullPath);
    bool IsHydrated(string fullPath);
    // Native dirty ranges detect content edits even when an application restores size and timestamps.
    bool HasLocalChanges(string fullPath) => false;
    // Providers can inspect all three metadata facts through one no-recall handle.
    PlaceholderFileState GetFileState(string fullPath)
    {
        var placeholder = IsPlaceholder(fullPath);
        return new(placeholder, !placeholder || IsHydrated(fullPath), HasLocalChanges(fullPath));
    }
    Task SetPinAsync(string fullPath, PinMode mode, CancellationToken cancellationToken = default);
    // Providers can override this to fetch missing ranges without changing the user's pin preference.
    Task HydrateAsync(string fullPath, CancellationToken cancellationToken = default) =>
        SetPinAsync(fullPath, PinMode.Available, cancellationToken);
    Task FreeSpaceAsync(string fullPath, CancellationToken cancellationToken = default);
    Task DisconnectAsync();
}


/// <summary>Windows keeps a per-folder journal cursor across restarts. Each returned batch must be made durable before acknowledgement.</summary>
public interface ILocalChangeJournal
{
    Task<string> OpenJournalAsync(string root, CancellationToken ct);
    Task<(bool Lost, IReadOnlyList<string> Paths)> ReadJournalAsync(CancellationToken ct);
    Task AcknowledgeJournalAsync(bool reset, CancellationToken ct);
}
