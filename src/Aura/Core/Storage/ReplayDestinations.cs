namespace Aura.Core.Storage;

/// <summary>Переходим к следующему пути только при ошибке ввода-вывода.</summary>
internal static class ReplayDestinations
{
    internal static string Publish(string desired, Func<string, string> publish,
        IEnumerable<string> alternatives, Action<Exception, string> failed,
        Func<string, string>? volume = null)
    {
        volume ??= DiskSpace.VolumeId;
        var exhausted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<Exception>();
        string filename = Path.GetFileName(desired);
        foreach (string dir in alternatives.Prepend(Path.GetDirectoryName(desired) ?? "."))
        {
            try
            {
                if (!directories.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)))) continue;
                if (exhausted.Count > 0 && exhausted.Contains(volume(dir))) continue;
                string path = errors.Count == 0 ? desired : FileNaming.NextAvailablePath(Path.Combine(dir, filename));
                return publish(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed(ex, dir);
                errors.Add(ex);
                if (ex is InsufficientDiskSpaceException || ex is IOException io && (io.HResult & 0xFFFF) is 0x70 or 0x27)
                    exhausted.Add(volume(dir));
            }
        }
        throw new IOException(errors[0].Message, new AggregateException(errors));
    }
}
