using System.Runtime.InteropServices;
using Aura.Core.Interop;

namespace Aura.Core.Storage;

// Идентификатор файловой системы следует за файлом при переименовании
// и переподключении тома. Старые списки содержат только пути.
internal sealed class ClipProtection(string file)
{
    internal enum Status { None, Protected, ConfirmIdentity }
    private sealed record Mark(string Path, string? Identity, string? Stamp);
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private readonly object _gate = new();
    private List<Mark>? _marks;

    private List<Mark> Marks
    {
        get
        {
            if (_marks is not null) return _marks;
            var loaded = new List<Mark>();
            bool migrate = false;
            if (File.Exists(file))
                foreach (string line in File.ReadLines(file))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var fields = line.Split('\t', 4);
                    if (fields is ["v2", var id, var stamp, var path])
                        loaded.Add(new Mark(path, id.Length == 0 ? null : id, stamp.Length == 0 ? null : stamp));
                    else if (fields.Length == 1)
                    {
                        var old = Describe(line);
                        migrate |= old.Stamp != null;
                        loaded.Add(old);
                    }
                    else throw new IOException("Повреждён список защищённых записей");
                }
            if (migrate) Store(loaded);
            return _marks = loaded;
        }
    }

    private static Mark Describe(string path, long? expectedBytes = null, long? expectedWrite = null)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long created = File.GetCreationTimeUtc(handle).Ticks;
            long written = File.GetLastWriteTimeUtc(handle).Ticks;
            long bytes = RandomAccess.GetLength(handle);
            if (expectedBytes.HasValue && bytes != expectedBytes || expectedWrite.HasValue && written != expectedWrite)
                return new(path, null, null);
            string stamp = $"{created:X16}-{written:X16}-{bytes:X16}";
            string? identity = null;
            if (OperatingSystem.IsWindows() &&
                NativeMethods.GetFileInformationByHandleEx(handle.DangerousGetHandle(), NativeMethods.FileIdInfo,
                    out var info, (uint)Marshal.SizeOf<NativeMethods.FILE_ID_INFO>()) &&
                info.FileId.Any(b => b != 0))
                identity = $"{info.VolumeSerialNumber:X16}-{Convert.ToHexString(info.FileId)}-{created:X16}";
            GC.KeepAlive(handle);
            return new(path, identity, stamp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(path, null, null);
        }
    }

    private static Status Match(Mark saved, Mark current)
    {
        if (saved.Identity is { } storedId && current.Identity is { } actualId)
        {
            if (storedId == actualId) return Status.Protected;
            // Последнее поле v2 — время создания. При переименовании Windows
            // может перенести его от прежнего владельца имени. Тот же том и
            // FileId требуют подтверждения, так как возможна и повторная выдача ID.
            int separator = storedId.LastIndexOf('-');
            return separator > 0 && separator == actualId.LastIndexOf('-') &&
                   storedId.AsSpan(0, separator).SequenceEqual(actualId.AsSpan(0, separator))
                ? Status.ConfirmIdentity
                : Status.None;
        }
        if (Paths.Equals(saved.Path, current.Path))
        {
            if (saved.Stamp == null || saved.Stamp == current.Stamp) return Status.Protected;
            return Status.ConfirmIdentity;
        }
        return saved.Stamp != null && saved.Stamp == current.Stamp ? Status.ConfirmIdentity : Status.None;
    }

    private (Status Status, Mark? Mark) Find(Mark current)
    {
        Mark? possible = null;
        foreach (var mark in Marks)
        {
            var match = Match(mark, current);
            if (match == Status.Protected) return (match, mark);
            if (match == Status.ConfirmIdentity) possible = mark;
        }
        return possible == null ? (Status.None, null) : (Status.ConfirmIdentity, possible);
    }

    internal Status GetStatus(string path)
    {
        lock (_gate)
        {
            if (Marks.Count == 0) return Status.None;
            var current = Describe(path);
            var (status, match) = Find(current);
            if (status == Status.Protected && match != null && current.Identity != null &&
                (match.Identity == null || !Paths.Equals(match.Path, path) && !File.Exists(match.Path)))
            {
                var next = new List<Mark>(Marks);
                next[next.IndexOf(match)] = current;
                Store(next);
            }
            return status;
        }
    }

    public bool Contains(string path) => GetStatus(path) != Status.None;

    // User consent applies to the selected version of the recording. A different
    // file can take its name while the dialog is open or the batch is in progress.
    internal sealed record DeletionTarget(string Path, string? Identity, string Stamp);

    internal DeletionTarget? SelectForDeletion(string path, long size, DateTime lastWriteUtc)
    {
        lock (_gate)
        {
            var current = Describe(path, size, lastWriteUtc.Ticks);
            if (current.Stamp is null || Find(current).Status != Status.None) return null;
            return new(path, current.Identity, current.Stamp);
        }
    }

    internal bool CanDelete(DeletionTarget target)
    {
        lock (_gate)
        {
            var current = Describe(target.Path);
            return current.Identity == target.Identity && current.Stamp == target.Stamp &&
                Find(current).Status == Status.None;
        }
    }

    public void Set(string path, bool protect)
    {
        lock (_gate)
        {
            var current = Describe(path);
            var (status, match) = Find(current);
            if (match == null && !protect) return;
            if (status == Status.ConfirmIdentity && (!protect || current.Stamp == null))
                throw new IOException("Не удалось подтвердить, что это исходная запись");
            var next = new List<Mark>(Marks);
            if (match != null) next.Remove(match);
            if (protect) next.Add(current);
            Store(next);
        }
    }

    public void Rename(string source, string target)
    {
        string extension = Path.GetExtension(source);
        if (!extension.Equals(Path.GetExtension(target), StringComparison.OrdinalIgnoreCase) ||
            !FileNaming.IsValidStem(Path.GetFileNameWithoutExtension(target), extension))
            throw new IOException("Недопустимое имя записи");
        lock (_gate)
        {
            if (FileNaming.IsTaken(target)) throw new IOException("Имя уже занято");
            var original = Describe(source);
            var (status, mark) = Find(original);
            if (status == Status.ConfirmIdentity)
                throw new IOException("Подтвердите защиту исходной записи перед переименованием");
            File.Move(source, target);
            if (mark == null) return;
            try
            {
                var next = new List<Mark>(Marks);
                next[next.IndexOf(mark)] = original with { Path = target };
                Store(next);
            }
            catch (Exception writeError)
            {
                try { File.Move(target, source); }
                catch (Exception rollbackError)
                {
                    throw new IOException($"Не удалось обновить защиту и вернуть прежнее имя. Проверьте файл {target}",
                        new AggregateException(writeError, rollbackError));
                }
                throw;
            }
        }
    }

    private void Store(List<Mark> next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        string tmp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllLines(tmp, next.Select(m => $"v2\t{m.Identity}\t{m.Stamp}\t{m.Path}"));
            File.Move(tmp, file, overwrite: true);
            _marks = next;
        }
        catch (Exception writeError)
        {
            try { File.Delete(tmp); }
            catch (Exception cleanupError)
            {
                throw new IOException("Не удалось обновить список защиты и удалить временный файл",
                    new AggregateException(writeError, cleanupError));
            }
            throw;
        }
    }
}
