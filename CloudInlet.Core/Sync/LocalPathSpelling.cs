namespace CloudInlet.Core.Sync;

// Watcher, journal and shell paths identify an item on Windows but can carry the
// caller's casing. A storage key is case sensitive. Read the directory entries,
// without opening the payload, before building a new key from a notification.
internal sealed class LocalPathSpelling(string root)
{
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);

    public string Resolve(string relative)
    {
        PathRules.FullPath(root, relative); // Validate the entire path and reject linked parents first.
        if (!OperatingSystem.IsWindows()) return relative;
        var parent = root;
        var parts = relative.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            var path = Path.Combine(parent, parts[i]);
            if (!_names.TryGetValue(path, out var name))
            {
                // An exact search lets Windows filter the directory, even for a very
                // large parent. Never accept an unrelated 8.3 alias as a file name.
                using var entries = Directory.EnumerateFileSystemEntries(parent, parts[i]).GetEnumerator();
                if (!entries.MoveNext())
                {
                    if (File.Exists(path) || Directory.Exists(path))
                        throw new IOException("Windows could not confirm the item's exact name.");
                    break; // Deleted path. Its storage identity comes from the manifest.
                }
                name = Path.GetFileName(entries.Current);
                if (!name.Equals(parts[i], StringComparison.OrdinalIgnoreCase) || entries.MoveNext())
                    throw new IOException("The Windows name needs a directory scan.");
                if (i < parts.Length - 1) _names.Add(path, name);
            }
            parts[i] = name;
            parent = Path.Combine(parent, name);
        }
        return string.Join('/', parts);
    }

    public string ResolveSelection(string absolutePath) =>
        Resolve(Path.GetRelativePath(root, absolutePath).Replace(Path.DirectorySeparatorChar, '/'));

    public string[]? ResolveChanges(string[] changes, CancellationToken ct)
    {
        try
        {
            for (int i = 0; i < changes.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                changes[i] = Resolve(changes[i]);
            }
            return changes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Let the normal scan isolate unavailable items and case-sensitive collisions.
            return null;
        }
    }
}
