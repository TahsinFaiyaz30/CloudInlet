using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using static CloudInlet.Windows.CloudFiles.CloudFilesNative;

namespace CloudInlet.Windows.CloudFiles;

public sealed partial class WindowsPlaceholderService : IMovePlaceholderService
{
    private const string TrashFolder = ".cloudinlet";
    private static bool IsTrashFolder(string path) =>
        Path.GetFileName(path).Equals(TrashFolder, StringComparison.OrdinalIgnoreCase);

    private sealed record Projection(long NativeId, CloudObject File);
    private readonly ConcurrentDictionary<string, Projection> _trashItems = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Projection> _trashMarkers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _retiring = new(StringComparer.OrdinalIgnoreCase);
    private Func<string, CloudObject, CancellationToken, Task>? _deleteTrash;
    public void SetTrashDeleteHandler(Func<string, CloudObject, CancellationToken, Task>? handler) =>
        Volatile.Write(ref _deleteTrash, handler);

    private static string CallbackPath(in CallbackInfo info)
    {
        var name = Marshal.PtrToStringUni(info.NormalizedPath) ?? "";
        var path = Path.IsPathFullyQualified(name) ? name : (Marshal.PtrToStringUni(info.VolumeDosName) ?? "") + name;
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    // CF_CALLBACK_TYPE_NOTIFY_DELETE. Windows retains the actual placeholder until
    // ACK_DELETE. Do not infer a permanent operation from a watcher or a lost file.
    private void OnDeleteRequest(in CallbackInfo info, in CallbackParameters parameters)
    {
        var op = new OperationInfo { StructSize = (uint)Marshal.SizeOf<OperationInfo>(), Type = 6,
            ConnectionKey = info.ConnectionKey, TransferKey = info.TransferKey, RequestKey = info.RequestKey };
        void Ack(int status) => CfExecute(op, new TransferParameters { ParamSize = 16, CompletionStatus = status });
        try
        {
            if ((parameters.Flags & 2) != 0 || info.FileIdentityLength is 0 or > 4096 ||
                info.FileIdentity == IntPtr.Zero || _root is not { } root)
            { Ack(0); return; }
            var path = CallbackPath(info);
            var trash = Path.Combine(root, TrashFolder) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(trash, StringComparison.OrdinalIgnoreCase) || _retiring.ContainsKey(path))
            { Ack(0); return; }
            var directory = (parameters.Flags & 1) != 0;
            var table = directory ? _trashMarkers : _trashItems;
            table.TryGetValue(path, out var projection);
            if (directory && projection is null) { Ack(0); return; } // virtual parent
            var bytes = new byte[info.FileIdentityLength];
            Marshal.Copy(info.FileIdentity, bytes, 0, bytes.Length);
            var file = directory ? projection!.File : JsonSerializer.Deserialize<CloudObject>(bytes);
            if (file is not { IsTrashPlaceholder: true }) { Ack(0); return; }
            var handler = Volatile.Read(ref _deleteTrash);
            if (!_connected || handler is null || projection is null ||
                projection.NativeId != info.FileId || projection.File != file)
            { Ack(CloudUnsuccessful); return; }
            var relative = path[trash.Length..].Replace('\\', '/');
            var token = _lifetime.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await handler(relative, file, token).ConfigureAwait(false);
                    table.TryRemove(new KeyValuePair<string, Projection>(path, projection));
                    Ack(0);
                }
                catch (Exception) { Ack(CloudUnsuccessful); }
            });
        }
        catch (Exception) { Ack(CloudUnsuccessful); }
    }

    // Populate only CFAPI metadata. Never call Open/CfOpenFileWithOplock on
    // an existing Trash file: that can recall the object just to compare IDs.
    public async Task RefreshTrashAsync(IAsyncEnumerable<(string Path, CloudObject File)> items, CancellationToken token)
    {
        var root = ValidateFilePath(Path.Combine(_root!, TrashFolder));
        // Never publish a partial page, or infer a removal from a failed cursor.
        var receipts = new Dictionary<(string Key, string Version), (string Path, CloudObject File)>();
        await foreach (var entry in items.WithCancellation(token))
        {
            var key = (entry.File.Key, entry.File.FileId);
            if (!receipts.TryAdd(key, entry) && receipts[key] != entry)
                throw new InvalidDataException("Inconsistent cloud Trash listing.");
        }
        if (!FolderAppearance.EnsureTrashFolder(root, receipts.Count != 0))
        {
            _trashItems.Clear();
            _trashMarkers.Clear();
            return;
        }
        // Old clients left a read-only flag on the placeholder. Restore
        // Explorer delete access for clean, exact projections without a recall.
        // Retire obsolete versions first so a replacement can take its own name.
        foreach (var path in EnumerateFiles(root))
        {
            token.ThrowIfCancellationRequested();
            if (TrashIdentity(path) is not { } old) continue;
            if (!receipts.ContainsKey((old.File.Key, old.File.FileId)))
                await RetireAsync(path, old, token).ConfigureAwait(false);
            else if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
                EnableTrashDelete(path, old);
        }
        var markers = new Dictionary<string,CloudObject>(StringComparer.OrdinalIgnoreCase);
        var groups = new Dictionary<(string, string), string>();
        var groupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextAlias = new Dictionary<(string, bool), int>();
        string AllocateName(string leaf, bool directory)
        {
            if (groupNames.Add(leaf)) return leaf;
            var key = (leaf.ToUpperInvariant(), directory);
            var n = nextAlias.GetValueOrDefault(key, 1);
            string alias;
            do
            {
                var suffix = $" (deleted {n++})";
                alias = directory ? leaf + suffix : ConnectorPaths.ConflictFileName(leaf, suffix);
            } while (!groupNames.Add(alias));
            nextAlias[key] = n;
            return alias;
        }
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in receipts.Values)
        {
            token.ThrowIfCancellationRequested();
            var (name, file) = row;
            if (file.TrashOrigin is { } origin)
            {
                var original = name.TrimEnd('/');
                if (origin.Folder is { } rootFolder && origin.Group is { } group &&
                    (original == rootFolder || original.StartsWith(rootFolder + "/", StringComparison.Ordinal)))
                {
                    if (!groups.TryGetValue((rootFolder, group), out var alias))
                    {
                        alias = AllocateName(Path.GetFileName(rootFolder), true);
                        groups.Add((rootFolder, group), alias);
                    }
                    name = alias + name[rootFolder.Length..];
                }
                else
                {
                    var alias = AllocateName(Path.GetFileName(original), name.EndsWith('/'));
                    name = alias + (name.EndsWith('/') ? "/" : "");
                }
                file = file with { TrashOrigin = null };
            }
            var folder = name.EndsWith('/');
            if (folder) name = name[..^1];
            var path = PathRules.FullPath(root, name);
            if (!PathRules.IsExcluded(name, Array.Empty<string>()) && !name.Split('/').Any(p => p.Length > 255))
            {
                var parent = folder ? path : Path.GetDirectoryName(path)!;
                if (!directories.Contains(parent))
                {
                    ValidateFilePath(parent);
                    Directory.CreateDirectory(parent);
                    for (var p = parent; p != root && directories.Add(p); p = Path.GetDirectoryName(p)!) { }
                }
                if (folder) markers[path] = file with { IsTrashPlaceholder = true };
                if (!folder)
                {
                    // Never activate a deleted shell customization or overwrite an
                    // unrelated resident file. Repeated deletions have unique identities.
                    var basename = Path.GetFileName(path);
                    for (var i = 1; ; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!keep.Contains(path) && !Directory.Exists(path) &&
                            !Path.GetFileName(path).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!File.Exists(path)) break;
                            if (TrashIdentity(path) is { } match && match.File.FileId == file.FileId && match.File.Key == file.Key) break;
                        }
                        path = Path.Combine(parent, ConnectorPaths.ConflictFileName(basename, $" (deleted {i})"));
                    }
                    keep.Add(path);
                    if (!File.Exists(path))
                        await CreateOrUpdateAsync(path, file with { IsTrashPlaceholder = true }, true, token).ConfigureAwait(false);
                    if (TrashIdentity(path) is { } projection && projection.File.FileId == file.FileId && projection.File.Key == file.Key)
                        _trashItems[path] = projection;
                }
            }
        }

        // An interrupted or malformed page never reaches this point. Retire
        // only our own exact, clean identities, never arbitrary local files.
        foreach (var path in _trashItems.Keys)
            if (!keep.Contains(path)) _trashItems.TryRemove(path, out _);
        foreach (var path in EnumerateFiles(root))
        {
            token.ThrowIfCancellationRequested();
            if (!keep.Contains(path) && TrashIdentity(path) is { } old)
                await RetireAsync(path, old, token).ConfigureAwait(false);
        }
        foreach (var path in _trashMarkers.Keys)
            if (!markers.ContainsKey(path)) _trashMarkers.TryRemove(path, out _);
        foreach (var directory in EnumerateDirectories(root).OrderByDescending(p => p.Length))
        {
            token.ThrowIfCancellationRequested();
            if (directories.Contains(directory))
            {
                await MarkDirectoryInSyncAsync(directory, token);
                if (markers.TryGetValue(directory, out var file))
                {
                    using var handle = CreateFileW(directory, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                    if (handle.IsInvalid || !GetFileInformationByHandle(handle.DangerousGetHandle(), out var info))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    _trashMarkers[directory] = new(((long)info.IndexHigh << 32) | info.IndexLow, file);
                }
            }
            else if (IsPlaceholder(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(ValidateFilePath(directory), recursive: false);
        }
        await MarkDirectoryInSyncAsync(root, token);
    }

    private async Task RetireAsync(string path, Projection old, CancellationToken token)
    {
        _retiring[path] = 0;
        try { await RemoveVerifiedPlaceholderAsync(path, old.File, true, token).ConfigureAwait(false); }
        finally { _retiring.TryRemove(path, out _); }
    }

    private static void EnableTrashDelete(string path, Projection old)
    {
        using var handle = CreateFileW(path, 0x180, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid || ReadProjection(handle, null) != old ||
            !GetFileInformationByHandle(handle.DangerousGetHandle(), out var info)) return;
        var attrs = new BasicInfo { FileAttributes = (uint)(FileAttributes.Archive | FileAttributes.NotContentIndexed) |
            (info.Attributes & (uint)(FileAttributes.Hidden | FileAttributes.System)) };
        if (!SetMovedAttributes(handle, 0, in attrs, (uint)Marshal.SizeOf<BasicInfo>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private Projection? TrashIdentity(string path) => ReadProjection(path, true);
    public CloudObject? ReadMoveIdentity(string path) => ReadProjection(path, null)?.File;

    private Projection? ReadProjection(string path, bool? trash)
    {
        ValidateFilePath(path);
        if (!IsPlaceholder(path)) return null;
        using var handle = CreateFileW(path, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        return ReadProjection(handle, trash);
    }

    private static Projection? ReadProjection(Microsoft.Win32.SafeHandles.SafeFileHandle handle, bool? trash)
    {
        var buffer = Marshal.AllocHGlobal(4160);
        try
        {
            Check(CfGetPlaceholderInfo(handle, 1, buffer, 4160, out var returned));
            var info = Marshal.PtrToStructure<StandardInfo>(buffer);
            if (info.FileIdentityLength is 0 or > 4096 || returned < 60 + info.FileIdentityLength) return null;
            var bytes = new byte[info.FileIdentityLength];
            Marshal.Copy(IntPtr.Add(buffer, 60), bytes, 0, bytes.Length);
            var identity = JsonSerializer.Deserialize<CloudObject>(bytes);
            // A same-root rename retains the original identity, including a cut out
            // of the projected Trash. Never treat edited bytes as a provider move.
            return identity is not null && (trash is null || identity.IsTrashPlaceholder == trash) &&
                (trash == true || info.ModifiedDataSize == 0) ? new(info.FileId, identity) : null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
