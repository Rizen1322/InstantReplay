using Aura.Core.Capture;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ScreenshotFilesTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("aura-screenshots-");

    [Fact]
    public async Task Twenty_overlapping_encoders_publish_only_complete_files_and_keep_their_own_bytes()
    {
        string folder = _folder.FullName;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writers = Enumerable.Range(1, 20).Select(number => ScreenshotFiles.SaveAsync(folder, async stream =>
        {
            stream.WriteByte((byte)number);
            await release.Task;
            if (number % 2 == 0) await stream.WriteAsync(new byte[] { (byte)number });
            else stream.WriteByte((byte)number);
        })).ToArray();

        Assert.Empty(Directory.GetFiles(folder, "*.png"));
        string existing = Path.Combine(folder, "Screenshot_7.png");
        File.WriteAllBytes(existing, [99]);
        release.SetResult();
        string[] paths = await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(20, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(21, Directory.GetFiles(folder).Length);
        Assert.Equal(new byte[] { 99 }, File.ReadAllBytes(existing));
        for (byte i = 1; i <= writers.Length; i++)
        {
            Assert.Equal(new byte[] { i, i }, File.ReadAllBytes(paths[i - 1]));
            Assert.Contains(Path.Combine(folder, $"Screenshot_{7 + i}.png"), paths);
        }
    }

    [Fact]
    public async Task Occupied_destination_is_skipped_without_a_second_encode()
    {
        string folder = _folder.FullName;
        Directory.CreateDirectory(Path.Combine(folder, "Screenshot_1.png"));
        int encoded = 0;
        string saved = await ScreenshotFiles.SaveAsync(folder, stream =>
        {
            encoded++;
            stream.WriteByte(42);
            return Task.CompletedTask;
        });
        Assert.Equal(1, encoded);
        Assert.Equal("Screenshot_2.png", Path.GetFileName(saved));
        Assert.True(Directory.Exists(Path.Combine(folder, "Screenshot_1.png")));
    }

    [Fact]
    public async Task Failed_and_empty_encoders_leave_neither_partial_output_nor_temp_files()
    {
        string folder = _folder.FullName;
        await Assert.ThrowsAsync<IOException>(() => ScreenshotFiles.SaveAsync(folder, stream =>
        {
            stream.WriteByte(7);
            throw new IOException("out of space");
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ScreenshotFiles.SaveAsync(folder, _ => Task.CompletedTask));
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    public void Dispose() => _folder.Delete(recursive: true);
}
