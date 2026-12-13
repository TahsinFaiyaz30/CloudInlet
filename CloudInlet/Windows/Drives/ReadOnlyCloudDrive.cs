using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;
using Fsp;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace CloudInlet.Windows.Drives;

/// <summary>One immutable connector selection per mount. No transfer destination,
/// sync root or local staging folder participates in drive reads.</summary>
internal sealed class ReadOnlyCloudDrive : FileSystemBase
{
    private readonly ITransferEndpoint _source;
    private readonly CancellationToken _lifetime;
    private readonly byte[] _security;
    private readonly string _label;
    private readonly TransferEntry _root = new("", "", "", 0, DateTimeOffset.UtcNow, IsFolder: true);
    private readonly SemaphoreSlim _reads = new(4);
    private readonly SemaphoreSlim _listing = new(1);
    private readonly Dictionary<string, (long Expires, DirectoryListing Entries)> _directories = new();
    private sealed class DirectoryListing(SortedDictionary<string, TransferEntry> items)
    {
        private readonly string[] _names = items.Keys.ToArray();
        internal int Count => items.Count;
        internal bool TryGetValue(string name, out TransferEntry entry) => items.TryGetValue(name, out entry!);
        internal IEnumerable<KeyValuePair<string, TransferEntry>> After(string? marker)
        {
            // Explorer can request thousands of small buffers for one directory.
            // Seek directly to the continuation name instead of replaying each earlier row.
            var start = 0;
            if (!string.IsNullOrEmpty(marker))
            {
                var index = Array.BinarySearch(_names, marker, StringComparer.OrdinalIgnoreCase);
                start = index < 0 ? ~index : index + 1;
            }
            for (var i = start; i < _names.Length; i++) yield return new(_names[i], items[_names[i]]);
        }
    }
    private const int DirectoryBudget = 32768;
    private int _cachedCount;
    private const int WriteProtected = STATUS_MEDIA_WRITE_PROTECTED;

    internal ReadOnlyCloudDrive(ITransferEndpoint source, string label, CancellationToken lifetime)
    {
        _source = source;
        _lifetime = lifetime;
        _label = label;
        using var user = WindowsIdentity.GetCurrent();
        var sid = user.User?.Value ?? throw new IOException("Windows could not identify the current user.");
        var acl = new RawSecurityDescriptor($"O:{sid}G:{sid}D:P(A;;FRFX;;;{sid})");
        _security = new byte[acl.BinaryLength];
        acl.GetBinaryForm(_security, 0);
    }

    public override int Init(object host)
    {
        var volume = (FileSystemHost)host;
        volume.FileSystemName = "CloudInlet";
        volume.SectorSize = 512;
        volume.SectorsPerAllocationUnit = 8;
        volume.MaxComponentLength = 255;
        volume.UnicodeOnDisk = true;
        volume.CasePreservedNames = true;
        volume.PersistentAcls = true;
        volume.PassQueryDirectoryFileName = true;
        volume.FileInfoTimeout = 2000;
        volume.FlushAndPurgeOnCleanup = true;
        return STATUS_SUCCESS;
    }

    public override int GetVolumeInfo(out VolumeInfo info)
    {
        // Storage providers do not necessarily publish a quota. Never advertise writable space.
        info = new VolumeInfo { FreeSize = 0, TotalSize = 0 };
        info.SetVolumeLabel(_label);
        return STATUS_SUCCESS;
    }

    private static FileInfo Describe(TransferEntry item)
    {
        var size = item.IsFolder ? 0UL : checked((ulong)item.Size);
        ulong time = (ulong)Math.Max(0, item.ModifiedUtc.UtcTicks - DateTimeOffset.FromFileTime(0).UtcTicks);
        return new FileInfo
        {
            FileAttributes = (uint)(FileAttributes.ReadOnly | FileAttributes.NotContentIndexed |
                (item.IsFolder ? FileAttributes.Directory : 0)),
            FileSize = size, AllocationSize = (size + 4095UL) & ~4095UL, CreationTime = time,
            LastAccessTime = time, LastWriteTime = time, ChangeTime = time,
        };
    }

    private static bool Visible(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains('\\') ||
            relative.Split('/').Any(part => part.Length > 255 ||
                part.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("autorun.inf", StringComparison.OrdinalIgnoreCase))) return false;
        try { ConnectorPaths.ValidateRelative(relative); }
        catch (InvalidDataException) { return false; }
        return !ConnectorPaths.IsExcluded(relative, Array.Empty<string>());
    }

    private async Task<DirectoryListing> ChildrenAsync(TransferEntry folder, CancellationToken ct)
    {
        var path = folder.RelativePath;
        var prefix = path.Length == 0 ? "" : path + "/";
        var key = path + "\n" + folder.Id;
        await _listing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_directories.TryGetValue(key, out var saved) && saved.Expires > Environment.TickCount64)
                return saved.Entries;
            var result = new SortedDictionary<string, TransferEntry>(StringComparer.OrdinalIgnoreCase);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                ct.ThrowIfCancellationRequested();
                var page = await _source.ListDirectoryAsync(path.Length == 0 ? null : folder, cursor, ct).ConfigureAwait(false);
                foreach (var entry in page.Entries)
                {
                    var relative = entry.IsFolder ? entry.RelativePath.TrimEnd('/') : entry.RelativePath;
                    if (!relative.StartsWith(prefix, StringComparison.Ordinal) || !Visible(relative)) continue;
                    var name = relative[prefix.Length..];
                    var separator = name.IndexOf('/');
                    // Older recursive connectors can return descendants without folder markers.
                    var child = relative == entry.RelativePath ? entry : entry with { RelativePath = relative };
                    if (separator >= 0)
                    {
                        name = name[..separator];
                        child = new("", prefix + name, "", 0, DateTimeOffset.UnixEpoch, IsFolder: true);
                    }
                    if (!child.IsFolder && (child.Size < 0 || string.IsNullOrEmpty(child.Version) || string.IsNullOrEmpty(child.Id)))
                        throw new InvalidDataException("The connector returned an invalid file identity.");
                    if (result.TryGetValue(name, out var existing))
                    {
                        if (existing == child || (existing.IsFolder && child.IsFolder && child.Id.Length == 0 &&
                            existing.RelativePath == child.RelativePath)) continue;
                        if (!existing.IsFolder || !child.IsFolder || existing.Id.Length != 0 || existing.RelativePath != child.RelativePath)
                            throw new InvalidDataException("Two cloud names collide in Windows. Choose a narrower folder.");
                    }
                    result[name] = child;
                }
                cursor = page.NextCursor;
                if (cursor is not null && (cursor.Length == 0 || !cursors.Add(cursor)))
                    throw new InvalidDataException("The connector repeated a directory page.");
            } while (cursor is not null);
            // Cache only metadata for adjacent Explorer requests, never cloud contents.
            if (_directories.Remove(key, out saved)) _cachedCount -= saved.Entries.Count;
            while (_directories.Count > 0 && (_directories.Count >= 64 || _cachedCount + result.Count > DirectoryBudget))
            {
                var oldest = _directories.MinBy(pair => pair.Value.Expires);
                _cachedCount -= oldest.Value.Entries.Count;
                _directories.Remove(oldest.Key);
            }
            var listing = new DirectoryListing(result);
            _directories.Add(key, (Environment.TickCount64 + 5000, listing));
            _cachedCount += result.Count;
            return listing;
        }
        finally { _listing.Release(); }
    }

    internal Task CheckRootAsync(CancellationToken ct) => ChildrenAsync(_root, ct);

    private CancellationTokenSource Deadline()
    {
        var ct = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        ct.CancelAfter(TimeSpan.FromSeconds(45));
        return ct;
    }

    private TransferEntry? Resolve(string path)
    {
        _lifetime.ThrowIfCancellationRequested();
        if (path == @"\") return _root;
        if (!path.StartsWith('\\') || path.Contains('/') || !Visible(path[1..].Replace('\\','/'))) return null;
        using var deadline = Deadline();
        var item = _root;
        foreach (var name in path[1..].Split('\\'))
        {
            if (!item.IsFolder || !ChildrenAsync(item, deadline.Token).GetAwaiter().GetResult().TryGetValue(name, out item))
                return null;
        }
        return item;
    }

    public override int GetSecurityByName(string path, out uint attributes, ref byte[] descriptor)
    {
        attributes = 0;
        var entry = Resolve(path);
        if (entry is null) return STATUS_OBJECT_NAME_NOT_FOUND;
        attributes = Describe(entry).FileAttributes;
        if (descriptor is not null) descriptor = _security;
        return STATUS_SUCCESS;
    }

    public override int GetSecurity(object node, object desc, ref byte[] descriptor)
    {
        descriptor = _security;
        return STATUS_SUCCESS;
    }

    public override int Open(string path, uint options, uint access, out object node, out object desc, out FileInfo info, out string normalized)
    {
        node = desc = null!;
        info = default;
        normalized = null!;
        // Write/append/EA/delete-child/attributes, DELETE, WRITE_DAC, WRITE_OWNER,
        // generic write/all, and FILE_DELETE_ON_CLOSE are never permitted.
        if ((access & 0x500d0156u) != 0 || (options & 0x1000u) != 0) return WriteProtected;
        var entry = Resolve(path);
        if (entry is null) return STATUS_OBJECT_NAME_NOT_FOUND;
        if ((options & 1) != 0 && !entry.IsFolder) return STATUS_NOT_A_DIRECTORY;
        if ((options & 64) != 0 && entry.IsFolder) return STATUS_FILE_IS_A_DIRECTORY;
        node = entry;
        normalized = @"\" + entry.RelativePath.Replace('/', '\\');
        info = Describe(entry);
        return STATUS_SUCCESS;
    }

    public override int GetFileInfo(object node, object desc, out FileInfo info)
    {
        info = Describe((TransferEntry)node);
        return STATUS_SUCCESS;
    }

    public override int Flush(object node, object desc, out FileInfo info)
    {
        info = node is TransferEntry item ? Describe(item) : default;
        return STATUS_SUCCESS;
    }

    public override int GetDirInfoByName(object node, object desc, string name, out string normalized, out FileInfo info)
    {
        normalized = "";
        info = default;
        if (node is not TransferEntry { IsFolder: true } folder) return STATUS_NOT_A_DIRECTORY;
        if (name.Contains('/') || !Visible(name)) return STATUS_OBJECT_NAME_NOT_FOUND;
        using var deadline = Deadline();
        var entries = ChildrenAsync(folder, deadline.Token).GetAwaiter().GetResult();
        if (!entries.TryGetValue(name, out var item)) return STATUS_OBJECT_NAME_NOT_FOUND;
        normalized = item.RelativePath[(item.RelativePath.LastIndexOf('/') + 1)..];
        info = Describe(item);
        return STATUS_SUCCESS;
    }

    public override bool ReadDirectoryEntry(object node, object desc, string pattern, string marker,
        ref object context, out string name, out FileInfo info)
    {
        if (context is null)
        {
            using var deadline = Deadline();
            var entries = ChildrenAsync((TransferEntry)node, deadline.Token).GetAwaiter().GetResult();
            context = entries.After(marker).GetEnumerator();
        }
        var iterator = (IEnumerator<KeyValuePair<string, TransferEntry>>)context;
        if (!iterator.MoveNext()) { name = null!; info = default; return false; }
        name = iterator.Current.Key;
        info = Describe(iterator.Current.Value);
        return true;
    }

    public override int Read(object node, object desc, IntPtr buffer, ulong offset, uint length, out uint transferred)
    {
        transferred = 0;
        var item = (TransferEntry)node;
        if (item.IsFolder) return STATUS_FILE_IS_A_DIRECTORY;
        if (length == 0) return STATUS_SUCCESS;
        if (offset >= (ulong)item.Size) return STATUS_END_OF_FILE;
        var count = (int)Math.Min(checked((int)length), item.Size - (long)offset);
        using var deadline = Deadline();
        ReadAsync(item, buffer, (long)offset, count, deadline.Token).GetAwaiter().GetResult();
        transferred = (uint)count;
        return STATUS_SUCCESS;
    }

    private async Task ReadAsync(TransferEntry entry, IntPtr target, long offset, int count, CancellationToken ct)
    {
        await _reads.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var source = _source.OpenSource(entry);
            if (source.Entry != entry) throw new IOException("The cloud file changed.");
            if (!source.HasContentBoundVersion) await source.ValidateAsync(ct).ConfigureAwait(false);
            await using var stream = await source.OpenReadAsync(offset, count, ct).ConfigureAwait(false);
            var bytes = ArrayPool<byte>.Shared.Rent(Math.Min(count, 65536));
            try
            {
                var copied = 0;
                while (copied < count)
                {
                    var n = await stream.ReadAsync(bytes.AsMemory(0, Math.Min(bytes.Length, count - copied)), ct).ConfigureAwait(false);
                    if (n == 0) throw new EndOfStreamException();
                    Marshal.Copy(bytes, 0, IntPtr.Add(target, copied), n);
                    copied += n;
                }
                if (!source.HasContentBoundVersion) await source.ValidateAsync(ct).ConfigureAwait(false);
            }
            finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
        }
        finally { _reads.Release(); }
    }

    public override int ExceptionHandler(Exception error) => error switch
    {
        FileNotFoundException => STATUS_OBJECT_NAME_NOT_FOUND,
        DirectoryNotFoundException => STATUS_OBJECT_PATH_NOT_FOUND,
        UnauthorizedAccessException => STATUS_ACCESS_DENIED,
        OperationCanceledException => STATUS_CANCELLED,
        _ => STATUS_IO_DEVICE_ERROR
    };

    public override int Create(string name, uint options, uint access, uint attrs, byte[] security,
        ulong size, out object node, out object desc, out FileInfo info, out string normalized)
    { node = desc = null!; info = default; normalized = null!; return WriteProtected; }
    public override int Overwrite(object node, object desc, uint attrs, bool replace, ulong size, out FileInfo info)
    { info = default; return WriteProtected; }
    public override int Write(object node, object desc, IntPtr buffer, ulong offset, uint length, bool end, bool constrained, out uint count, out FileInfo info)
    { count = 0; info = default; return WriteProtected; }
    public override int Rename(object node, object desc, string oldName, string newName, bool replace) => WriteProtected;
    public override int CanDelete(object node, object desc, string name) => WriteProtected;
    public override int SetDelete(object node, object desc, string name, bool delete) => WriteProtected;
    public override int SetFileSize(object node, object desc, ulong size, bool allocation, out FileInfo info)
    { info = default; return WriteProtected; }
    public override int SetBasicInfo(object node, object desc, uint attrs, ulong created, ulong accessed, ulong written, ulong changed, out FileInfo info)
    { info = default; return WriteProtected; }
    public override int SetSecurity(object node, object desc, AccessControlSections sections, byte[] descriptor) => WriteProtected;
    public override int SetVolumeLabel(string label, out VolumeInfo info) { info = default; return WriteProtected; }
}
