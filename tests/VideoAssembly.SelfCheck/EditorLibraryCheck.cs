using System.IO;
using System.Reflection;
using Aura.Core.Library;
using Aura.Core.Storage;

internal static partial class EditorIntegrityCheck
{
    private static async Task CheckLibrary(string root, string source, CancellationToken ct)
    {
        string shots = Path.Combine(root, "Photos");
        string videos = Directory.CreateDirectory(Path.Combine(shots, "Videos")).FullName;
        string outside = Directory.CreateDirectory(Path.Combine(root, "Elsewhere")).FullName;
        string part = Path.Combine(outside, "unidentified.mp4.part");
        File.Copy(source, part);
        Require(ClipRecovery.Find(outside).Count == 0, "A foreign .part was included in automatic detection");
        var item = ClipRecovery.Inspect(part) ?? throw new Exception("No explicit .part candidate");
        using (var locked = File.Open(part, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            try { ClipRecovery.Restore(item); throw new Exception("Copied an active recording"); }
            catch (IOException) { }
        }
        string copy = ClipRecovery.Restore(item) ?? throw new Exception("No recovery copy");
        Require(File.ReadAllBytes(part).SequenceEqual(File.ReadAllBytes(source)) &&
            File.ReadAllBytes(copy).SequenceEqual(File.ReadAllBytes(part)), "Unknown .part was modified");
        Console.WriteLine("PASS E-10: explicit copy, original intact, active file rejected");

        for (int i = 0; i < 21; i++) File.Copy(source, Path.Combine(videos, $"sample-{i}.mp4"));
        foreach (var (a, b) in new[] { (videos, shots), (shots, videos), (videos, videos + Path.DirectorySeparatorChar),
            (videos, outside) })
        {
            var clips = ClipLibrary.ScanAll(a, b, out bool complete);
            Require(complete && clips.Count == (b == outside ? 22 : 21) &&
                clips.Sum(c => c.SizeBytes) == clips.Count * new FileInfo(source).Length &&
                clips.DistinctBy(c => c.FullPath, StringComparer.OrdinalIgnoreCase).Count() == clips.Count,
                "Overlapping roots duplicated the clips");
        }
        // Only exercise path matching. The runner needs no second disk.
        Require(ClipLibrary.RootFor(@"D:\Clips\one.png", @"C:\Clips", @"D:\Clips") == @"D:\Clips" &&
            ClipLibrary.RootFor(@"D:\Clips\one.png", @"C:\Clips", @"C:\Clips\Pics") is null,
            "Drive letters were ignored");
        Console.WriteLine("PASS E-13: equal, disjoint, nested roots in both orders, totals and drive matching");

        var index = new ClipIndex();
        index.Rebuild(videos);
        var initial = index.SnapshotFor(videos).Select(f => new ClipItem(f, videos)).ToArray();
        var scanned = ClipLibrary.ScanAll(videos, shots);
        var card = initial[0];
        var warmed = scanned.Single(c => c.FullPath == card.FullPath);
        warmed.Duration = TimeSpan.FromSeconds(4);
        warmed.Resolution = "320×180";
        string added = Path.Combine(videos, "new.mp4");
        File.Copy(source, added);
        var newest = new ClipItem(added, videos);
        var merged = ClipLibrary.Merge(initial, scanned, [newest, newest]);
        Require(merged.Count == 22 && merged.Contains(card) && card.Duration == warmed.Duration &&
            card.Resolution == warmed.Resolution && merged.Contains(newest), "Lost an addition or cached metadata");
        Console.WriteLine("PASS E-14: event received during scan, duplicate suppressed, card retained");

        int batches = 0;
        var filter = new ClipFilter(Query: "180p", Duration: ClipDurationFilter.UpTo30s);
        await ClipLibrary.FillFilterMetadataAsync(merged, filter, () => batches++, ct);
        var result = ClipQuery.Apply(merged, filter, i => new ClipQueryFields(i.Title, i.Game, i.FileName,
            i.Created, i.SizeBytes, i.IsScreenshot, false, i.Duration, i.Resolution, i.IsGif));
        Require(result.Count == 22 && batches >= 2 && result.All(c => c.Duration.HasValue &&
            c.Resolution == "320×180" && c.Thumbnail is null && !c.ThumbRequested), "Offscreen filter did not settle");
        Console.WriteLine($"PASS E-15: {result.Count} results from metadata, {batches} refreshes, no thumbnails");
        await CheckThumbnailWriteAsync(root);
    }

    private static async Task CheckThumbnailWriteAsync(string root)
    {
        var write = typeof(ClipThumbnails).GetMethod("WriteAtomicAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        Task Store(string path, byte data) => (Task)write.Invoke(null, [path, new byte[] { data }])!;
        string cache = Path.Combine(root, "thumbnail-cache");
        string item = Path.Combine(cache, "sample.meta");
        await Store(item, 1);
        Require(File.ReadAllBytes(item).SequenceEqual(new byte[] { 1 }), "Cannot create thumbnail cache");
        using (File.Open(item, FileMode.Open, FileAccess.Read, FileShare.None))
            await Store(item, 2);
        await Store(Path.Combine(item, "nested.meta"), 3); // A file in place of a directory.
        Require(File.ReadAllBytes(item).SequenceEqual(new byte[] { 1 }) &&
            Directory.GetFiles(cache).Length == 1, "Failed thumbnail write changed the previous cache or leaked a temp");
        await Store(item, 4);
        Require(File.ReadAllBytes(item).SequenceEqual(new byte[] { 4 }), "Cache did not recover after unlocking the item");
        Console.WriteLine("PASS Q-09: unavailable thumbnail directory, occupied item, no temp left, retry works");
    }
}
