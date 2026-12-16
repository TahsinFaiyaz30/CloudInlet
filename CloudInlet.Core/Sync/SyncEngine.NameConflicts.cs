namespace CloudInlet.Core.Sync;

public sealed partial class SyncEngine
{
    // A cloud listing can have multiple objects for one Windows path. Never choose
    // a winner by listing order. The hold lasts only for this inventory and does
    // not turn readable local files into missing files in the persisted journal.
    private sealed class NameConflicts
    {
        private readonly Dictionary<string, string> _issues = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _protectedEntries = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyDictionary<string, string> Issues => _issues;
        public bool Any => _issues.Count != 0;
        public IEnumerable<string> AffectedPaths => _issues.Keys.Concat(_movePartners);
        private readonly HashSet<string> _movePartners = new(StringComparer.OrdinalIgnoreCase);

        public void Hold(string path, string message)
        {
            if (_issues.TryAdd(path, message)) _protectedEntries.UnionWith(Ancestors(path));
        }

        public bool Protects(string path)
        {
            if (!Any) return false;
            // Preserve ancestor markers, without hiding their healthy children.
            return _protectedEntries.Contains(path) || _issues.ContainsKey(path) || _movePartners.Contains(path) ||
                Ancestors(path).Any(_issues.ContainsKey);
        }

        public void AddRemote(Dictionary<string, CloudObject> index, string relative, CloudObject item, bool directory, string prefix)
        {
            if (directory && item.Size != 0)
            {
                Hold(relative, $"The cloud object “{relative}/” contains data. Rename it in storage so Windows can save it as a file.");
                return;
            }
            if (index.TryAdd(relative, item)) return;
            var listed = index[relative];
            // A point lookup on a case-insensitive provider can return the listing's exact object.
            if (listed.Key == item.Key && listed.FileId == item.FileId) return;
            var other = listed.Key[prefix.Length..].TrimEnd('/');
            // Stable wording keeps repeated polls from creating identical Activity rows.
            var (a, b) = string.CompareOrdinal(other, relative) < 0 ? (other, relative) : (relative, other);
            Hold(a, $"Windows treats “{a}” and “{b}” as the same name. Both cloud copies were kept. Rename one in storage, then choose Retry.");
        }

        public void CheckHierarchy(LocalSnapshot local, Dictionary<string, CloudObject> files,
            Dictionary<string, CloudObject> directories)
        {
            void TypeConflict(string path) => Hold(path,
                $"A file and a folder both use “{path}”. Rename one on this PC or in storage, then choose Retry. Both were kept.");
            foreach (var path in files.Keys)
                if (local.Directories.Contains(path) || directories.ContainsKey(path)) TypeConflict(path);
            foreach (var path in directories.Keys)
                if (local.Files.ContainsKey(path)) TypeConflict(path);
            foreach (var path in files.Keys.Concat(directories.Keys))
            {
                foreach (var parent in Ancestors(path))
                    if (files.ContainsKey(parent) || local.Files.ContainsKey(parent)) TypeConflict(parent);
            }
        }

        public void ProtectMove(string source, string target)
        {
            // Never interpret a cut as an unrelated source deletion or target upload
            // when one side of the move is waiting for a name to be disambiguated.
            var partner = Protects(target) ? source : Protects(source) ? target : null;
            if (partner is not null && _movePartners.Add(partner)) _protectedEntries.UnionWith(Ancestors(partner));
        }

        public void RemoveProtected(Dictionary<string, CloudObject> files, Dictionary<string, CloudObject> directories)
        {
            // A removed parent must not put a held item into a bulk deletion review.
            foreach (var path in files.Keys.Where(Protects).ToArray()) files.Remove(path);
            foreach (var path in directories.Keys.Where(Protects).ToArray()) directories.Remove(path);
        }
    }
}
