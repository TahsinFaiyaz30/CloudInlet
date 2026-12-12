using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using static CloudInlet.Windows.CloudFiles.CloudFilesNative;

namespace CloudInlet.Windows.CloudFiles;

public sealed partial class WindowsPlaceholderService
{
    private const string TrashFolder = ".cloudinlet";
    private static bool IsTrashFolder(string path) =>
        Path.GetFileName(path).Equals(TrashFolder, StringComparison.OrdinalIgnoreCase);

    // Populate only CFAPI metadata. Never call Open/CfOpenFileWithOplock on
    // an existing Trash file: that can recall the object just to compare IDs.
    public async Task RefreshTrashAsync(IAsyncEnumerable<(string Path, CloudObject File)> items, CancellationToken token)
    {
        var root = ValidateFilePath(Path.Combine(_root!, TrashFolder));
        await using var source = items.GetAsyncEnumerator(token);
        var any = await source.MoveNextAsync().ConfigureAwait(false);
        if (!FolderAppearance.EnsureTrashFolder(root, any)) return;
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (any)
        {
            token.ThrowIfCancellationRequested();
            var (name, file) = source.Current;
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
                            if (TrashIdentity(path)?.FileId == file.FileId) break;
                        }
                        path = Path.Combine(parent, ConnectorPaths.ConflictFileName(basename, $" (deleted {i})"));
                    }
                    keep.Add(path);
                    if (!File.Exists(path))
                        await CreateOrUpdateAsync(path, file with { IsTrashPlaceholder = true }, true, token).ConfigureAwait(false);
                }
            }
            any = await source.MoveNextAsync().ConfigureAwait(false);
        }

        // An interrupted or malformed page never reaches this point. Retire
        // only our own exact, clean identities, never arbitrary local files.
        foreach (var path in EnumerateFiles(root))
        {
            token.ThrowIfCancellationRequested();
            if (!keep.Contains(path) && TrashIdentity(path) is { } old)
                await RemoveVerifiedPlaceholderAsync(path, old, true, token).ConfigureAwait(false);
        }
        foreach (var directory in EnumerateDirectories(root).OrderByDescending(p => p.Length))
        {
            token.ThrowIfCancellationRequested();
            if (directories.Contains(directory)) await MarkDirectoryInSyncAsync(directory, token);
            else if (IsPlaceholder(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(ValidateFilePath(directory), recursive: false);
        }
        await MarkDirectoryInSyncAsync(root, token);
    }

    private CloudObject? TrashIdentity(string path)
    {
        ValidateFilePath(path);
        if (!IsPlaceholder(path)) return null;
        using var handle = CreateFileW(path, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var buffer = Marshal.AllocHGlobal(4160);
        try
        {
            Check(CfGetPlaceholderInfo(handle, 1, buffer, 4160, out var returned));
            var info = Marshal.PtrToStructure<StandardInfo>(buffer);
            if (info.FileIdentityLength is 0 or > 4096 || returned < 60 + info.FileIdentityLength) return null;
            var bytes = new byte[info.FileIdentityLength];
            Marshal.Copy(IntPtr.Add(buffer, 60), bytes, 0, bytes.Length);
            var identity = JsonSerializer.Deserialize<CloudObject>(bytes);
            return identity is { IsTrashPlaceholder: true } ? identity : null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
