namespace Aura.Core.Storage;

// Храним отметки вне медиапапок: не меняем атрибуты или содержимое видео.
internal sealed class ClipProtection(string file)
{
    private readonly object _gate = new();
    private HashSet<string>? _paths;
    private HashSet<string> Paths => _paths ??= new(File.Exists(file) ? File.ReadAllLines(file) : [],
        StringComparer.OrdinalIgnoreCase);

    public bool Contains(string path) { lock (_gate) return Paths.Contains(path); }

    public void Set(string path, bool protect, string? rename = null)
    {
        lock (_gate)
        {
            var next = new HashSet<string>(Paths, Paths.Comparer);
            if (protect) next.Add(path);
            else if (!next.Remove(path)) return;
            if (rename != null) next.Add(rename);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            string tmp = file + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllLines(tmp, next);
                File.Move(tmp, file, overwrite: true);
                _paths = next;
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
    }
}
