using System.Text.RegularExpressions;
using Aura.Core.Settings;

namespace Aura.Core.Library;

/// <summary>Формат имени задаёт ClipThumbnails.CacheKey. В тех же каталогах могут
/// лежать записи и файлы других программ, в том числе с расширением .meta.</summary>
internal static partial class ThumbnailCacheFiles
{
    [GeneratedRegex(@"\A[0-9A-F]{16}_[0-9a-f]{1,16}_[0-9a-f]{1,16}\.(?:thumb|meta)\z")]
    internal static partial Regex NamePattern();

    internal static bool IsSeparate(string directory, AppSettings settings)
    {
        try
        {
            string cache = Path.GetFullPath(directory);
            return SeparateFrom(settings.SaveRootPath) && SeparateFrom(settings.ScreenshotFolder) &&
                   (!Directory.Exists(cache) || !File.GetAttributes(cache).HasFlag(FileAttributes.ReparsePoint));

            bool SeparateFrom(string path) => Path.IsPathFullyQualified(path) &&
                !Contains(cache, path) && !Contains(path, cache);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool Contains(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static IEnumerable<FileInfo> Enumerate(string directory, AppSettings settings)
    {
        if (!IsSeparate(directory, settings) || !Directory.Exists(directory)) yield break;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            if (NamePattern().IsMatch(file.Name) && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                yield return file;
    }
}
