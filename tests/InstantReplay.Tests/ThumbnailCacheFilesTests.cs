using Aura.Core.Library;
using Aura.Core.Settings;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ThumbnailCacheFilesTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("Aura-cache-");
    private const string Key = "FEDCBA9876543210_8dd06f055819840_10d";

    [Fact]
    public void CleanupSelectsOnlyCacheKeysAtTopLevel()
    {
        string cache = _root.CreateSubdirectory("thumbs").FullName;
        var settings = new AppSettings
        {
            SaveRootPath = Path.Combine(_root.FullName, "thumbs-backup"),
            ScreenshotFolder = Path.Combine(_root.FullName, "pictures")
        };
        Directory.CreateDirectory(Path.Combine(cache, "game"));
        string[] names = [Key + ".meta", Key + ".thumb", "protected.mp4", "x.mp4.part", "notes.txt",
            "user.thumb", "notes.meta", Key + ".meta.tmp", Key + ".png", "game/" + Key + ".thumb"];
        foreach (var name in names) File.WriteAllText(Path.Combine(cache, name), "fixture");
        Assert.Equal(names[..2], ThumbnailCacheFiles.Enumerate(cache, settings).Select(f => f.Name).Order());

        foreach (var root in new[] { _root.FullName, cache, Path.Combine(cache, "game"), cache + @"\.\", "" })
        {
            var before = settings.SaveRootPath;
            settings.SaveRootPath = root;
            Assert.Empty(ThumbnailCacheFiles.Enumerate(cache, settings));
            settings.SaveRootPath = before;
            settings.ScreenshotFolder = root;
            Assert.Empty(ThumbnailCacheFiles.Enumerate(cache, settings));
            settings.ScreenshotFolder = Path.Combine(_root.FullName, "pictures");
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
