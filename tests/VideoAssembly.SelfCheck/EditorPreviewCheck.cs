using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Aura.Core.Capture;
using Aura.Core.Notifications;
using Aura.Core.Settings;
using Aura.Notifications;
using Aura.Views;

internal static partial class EditorIntegrityCheck
{
    private static async Task CheckPreviews(string root, Func<string[], Task<byte[]>> run)
    {
        static long Ticks(int seconds) => (long)seconds * TimeSpan.TicksPerSecond;
        var small = PreviewReadback.SizeFor(3840, 2160, PreviewReadback.FilmstripWidth);
        var large = PreviewReadback.SizeFor(3840, 2160, PreviewReadback.OverviewWidth);
        Require(small == (240, 136) && large == (960, 540) &&
            PreviewReadback.SizeFor(2160, 3840, PreviewReadback.FilmstripWidth) == (136, 240), "GPU target size");
        Require(!ReplayFilmstrip.ShouldCapture(false, true, Ticks(30)) &&
            !ReplayFilmstrip.ShouldCapture(true, false, Ticks(30)) && !ReplayFilmstrip.ShouldCapture(true, true, 0) &&
            ReplayFilmstrip.ShouldCapture(true, true, Ticks(30)), "Recording-only replay gate");
        Console.WriteLine($"PASS D-19: 4K readback target {small.Width * small.Height * 4} or {large.Width * large.Height * 4} bytes, manual-only skipped");

        var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr32, null, new byte[4], 4);
        image.Freeze();
        var frames = Enumerable.Range(0, 121).Select(i => new ReplayFilmstrip.Frame(12, Ticks(i * 15), image)).ToArray();
        var slots = ReplayFilmstrip.SelectFrames(frames, (12, Ticks(1800), Ticks(1800)));
        Require(slots.Length == 8 && slots.Select((f, i) =>
            Math.Abs(f!.Dts - Ticks(1800) * (double)i / 7) <= Ticks(15)).All(x => x), "30 min strip skew");
        Require(ReplayFilmstrip.SelectionSeconds(Ticks(1800), 0) == 1800 &&
            ReplayFilmstrip.SelectionSeconds(Ticks(1800), .75) == 450 &&
            ReplayFilmstrip.SelectionSeconds(Ticks(30), .5) == 15, "Timeline selection skew");
        var shorter = ReplayFilmstrip.SelectFrames(frames, (12, Ticks(1800), Ticks(30)));
        Require(shorter.Length == 2 && shorter[0]?.Dts == Ticks(1770) && shorter[1]?.Dts == Ticks(1800),
            "Expired pictures in 30 s selection");
        Require(ReplayFilmstrip.SelectFrames(frames, (13, Ticks(1800), Ticks(30))).All(f => f is null) &&
            ReplayFilmstrip.SelectFrames(frames, (12, long.MinValue, 0)).Length == 0 &&
            ReplayFilmstrip.SelectFrames(frames, (12, Ticks(1800), Ticks(1800))).SequenceEqual(slots),
            "Did not clear a stale generation or unexpectedly consumed a saved interval");
        Console.WriteLine("PASS D-20: 30 s / 30 min selection, save without reset, truncated and restarted timelines");

        async Task<string> Screenshot(string color)
        {
            string path = Path.Combine(root, color + ".png");
            await run(["-f", "lavfi", "-i", $"color=c={color}:s=360x120", "-frames:v", "1", "-threads", "1", path]);
            return path;
        }

        string red = await Screenshot("red"), blue = await Screenshot("blue");
        var sequence = new ToastSequence();
        ToastContent Shot(string? path) => new("Shot", "", null, Brushes.Gray, ThumbnailPath: path);
        var slow = sequence.Show(Shot(red));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool appliedLate = false;
        Task previous = sequence.LoadThumbnailAsync(slow, async path =>
        {
            await release.Task;
            return await NotificationService.ReadThumbnailAsync(path, root);
        }, _ => appliedLate = true);
        Require(!previous.IsCompleted, "Thumbnail blocked the caller");
        var current = sequence.Show(Shot(blue));
        BitmapSource? actual = null;
        await sequence.LoadThumbnailAsync(current, path => NotificationService.ReadThumbnailAsync(path, root),
            loaded => actual = (BitmapSource)loaded);
        release.SetResult();
        await previous;
        Require(!appliedLate && actual is { PixelWidth: 180, PixelHeight: 60, IsFrozen: true },
            "Stale file replaced a newer shot, or aspect ratio changed");
        var converted = new FormatConvertedBitmap(actual!, PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        converted.CopyPixels(new System.Windows.Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        Require(pixel[0] > 230 && pixel[2] < 15, "Expected the selected blue region");
        await sequence.LoadThumbnailAsync(sequence.Show(Shot(null)), _ => throw new Exception("Read clipboard-only shot"),
            _ => throw new Exception("Applied clipboard-only shot"));
        Console.WriteLine("PASS D-21: delayed red image ignored, blue file retained, clipboard-only skipped");

        sequence = new ToastSequence();
        var first = NotificationService.SavingContent(1, "Saving...");
        Require(sequence.Begin(first) == first && first.Title == Loc.Text("Сохранение продолжается", "Still saving"),
            "A timer can report an unconfirmed success");
        sequence.Dismiss(first); // Timeout expired. The completion arrives after the card is hidden.
        var failed = new ToastContent("Failed", "Delayed failure", null, Brushes.Gray, SaveId: 1);
        Require(sequence.Complete(failed) == failed, "A late failure disappeared");
        var busy2 = NotificationService.SavingContent(2, "Second");
        var busy3 = NotificationService.SavingContent(3, "Third");
        sequence.Begin(busy2);
        sequence.Begin(busy3);
        var done2 = new ToastContent("Saved", "Second", null, Brushes.Gray, SaveId: 2);
        Require(sequence.Complete(done2) is null && sequence.Current == busy3, "Wrong save completed");
        var screenshot = sequence.Show(Shot(blue));
        var done3 = new ToastContent("Saved", "Third", null, Brushes.Gray, SaveId: 3);
        Require(sequence.Complete(done3) is null && sequence.Current == screenshot, "Replaced a screenshot with a save");
        Require(sequence.Dismiss(busy3) is null && sequence.Current == screenshot, "Stale timer affected the active toast");
        Require(sequence.Dismiss(screenshot) == done2 && sequence.Dismiss(done2) == done3, "Lost queued results");
        sequence.Dismiss(done3);
        var done4 = done3 with { SaveId = 4 };
        Require(sequence.Complete(done4) == done4 && sequence.Begin(NotificationService.SavingContent(4, "Late")) is null &&
            sequence.Current == done4, "Late start overwrote confirmed result");
        Console.WriteLine("PASS D-22: timeout and failure, reordered events, two saves with an intervening screenshot");
    }
}
