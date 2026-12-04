using System.Text;
using System.Text.Json;
using CloudInlet.Core.Sync;

namespace CloudInlet.Core;

public static class ExplorerShareSelection
{
    private const string Prefix = "share:";
    public const int MaxCommandBytes = 64 * 1024;

    public static string Encode(IEnumerable<string> paths)
    {
        var items = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!Valid(items)) throw new ArgumentException("Select up to 128 local files or folders.");
        var command = Prefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(items));
        if (command.Length > MaxCommandBytes) throw new ArgumentException("Share fewer paths at once.");
        return command;
    }

    public static bool TryDecode(string? command, out string[] paths)
    {
        paths = [];
        if (command is null || !command.StartsWith(Prefix, StringComparison.Ordinal) || command.Length > MaxCommandBytes) return false;
        try
        {
            var items = JsonSerializer.Deserialize<string[]>(Convert.FromBase64String(command[Prefix.Length..]));
            if (!Valid(items)) return false;
            paths = items!;
            return true;
        }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentException) { return false; }
    }

    private static bool Valid(string[]? items) => items is { Length: > 0 and <= 128 } && items.All(p =>
        !string.IsNullOrWhiteSpace(p) && p.Length <= 32767 && !p.Any(char.IsControl) && Path.IsPathFullyQualified(p) &&
        !p.StartsWith(@"\\?\", StringComparison.Ordinal) && !p.StartsWith(@"\\.\", StringComparison.Ordinal) &&
        !p[(Path.GetPathRoot(p)?.Length ?? 0)..].Contains(':') && Path.GetFileName(Path.TrimEndingDirectorySeparator(p)).Length > 0);

    public static bool Inside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    public static string[] Normalize(IEnumerable<string> paths)
    {
        var all = paths.Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p.Length).ToArray();
        if (!Valid(all)) throw new IOException("Choose a file or folder in Explorer.");
        var selected = new List<string>();
        foreach (var path in all)
        {
            CheckAncestors(path);
            if (!selected.Any(parent => Inside(parent, path))) selected.Add(path);
        }
        return selected.ToArray();
    }

    private static void CheckAncestors(string path)
    {
        for (var candidate = path; candidate is not null; candidate = Path.GetDirectoryName(candidate))
            if (new FileInfo(candidate).LinkTarget is not null)
                throw new IOException("Choose the original file or folder instead of a linked path.");
    }

    public static async Task<string[]> ImportAsync(AppSettings settings, IReadOnlyList<string> items, IProgress<string>? progress, CancellationToken ct)
    {
        var root = settings.RootPath;
        const string collection = "Shared files";
        var target = PathRules.FullPath(root, collection);
        if (items.Any(p => Inside(p, target))) throw new IOException("Choose a backup outside the folder being shared.");
        var nonce = Guid.NewGuid().ToString("N");
        var staging = PathRules.FullPath(root, ".cloudbay/share-imports/" + nonce);
        var group = Path.Combine(target, nonce);
        CheckAncestors(staging);
        CheckAncestors(target);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Directory.CreateDirectory(staging);
            foreach (var source in items)
            {
                ct.ThrowIfCancellationRequested();
                CheckAncestors(source);
                var folder = Directory.Exists(source);
                var name = Path.GetFileName(source);
                var suffix = 1;
                var extension = folder ? "" : Path.GetExtension(name);
                var stem = name[..(name.Length - extension.Length)];
                while (!names.Add(name)) name = $"{stem} ({++suffix}){extension}";
                if (PathRules.IsExcluded($"{collection}/{nonce}/{name}", settings, folder))
                    throw new IOException($"Your backup excludes {name}. Review your backup exclusions.");
                var destination = Path.Combine(staging, name);
                progress?.Report("Copying " + name + " into the backup…");
                if (folder) await VerifiedTreeCopy.CopyAsync(source, destination, ct).ConfigureAwait(false);
                else
                {
                    await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                    await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                }
            }
            ct.ThrowIfCancellationRequested();
            CheckAncestors(target);
            Directory.CreateDirectory(target);
            Directory.Move(staging, group);
            return names.Select(n => Path.Combine(group, n)).ToArray();
        }
        finally
        {
            // Only remove the private, randomly named staging tree created for this import.
            if (Directory.Exists(staging)) { CheckAncestors(staging); Directory.Delete(staging, true); }
        }
    }
}
