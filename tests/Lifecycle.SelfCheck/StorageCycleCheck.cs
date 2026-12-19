using System.IO;
using System.Reflection;
using Aura.Core.Buffering;

// Реальные VirtualAlloc и MapViewOfFile. В кольцо поступают нумерованные
// синтетические пакеты, без вызова кодека и без захвата рабочего стола.
internal static class StorageCycleCheck
{
    internal static void Run()
    {
        const long second = TimeSpan.TicksPerSecond;
        const int bitrate = 8_000_000;
        string folder = Directory.CreateTempSubdirectory("Aura-Ring-").FullName;
        var counter = typeof(NativeArenaStorage).GetProperty("AllBytes", BindingFlags.Static | BindingFlags.NonPublic)!;
        long Committed() => (long)counter.GetValue(null)!;
        long initial = Committed();
        var buffer = new ReplayVideoBuffer { MaxDurationTicks = 2 * second };
        var data = new byte[128 * 1024 + 31]; // Неровный размер проверяет обе стороны стыка блоков.
        int next = 0;
        void Feed(int count)
        {
            for (int i = 0; i < count; i++, next++)
            {
                data.AsSpan().Fill((byte)next);
                BitConverter.TryWriteBytes(data, next);
                buffer.Add(new EncodedFrame(data, 0, data.Length, next * second / 60, second / 60, next % 60 == 0));
            }
        }
        void Verify(bool feedDuringSave)
        {
            int end = next;
            using var clip = buffer.PinReplay(second, long.MaxValue, out long token);
            try
            {
                if (clip.Count != 120 || !clip[0].IsKeyframe) throw new Exception($"Missing GOP: {clip.Count} packets");
                if (feedDuringSave)
                {
                    if (buffer.Resize(bitrate, 2, buffer.OnDisk ? null : folder)) throw new Exception("Resized a pinned arena.");
                    Feed(60);
                }
                for (int i = 0; i < clip.Count; i++)
                {
                    int number = end - clip.Count + i;
                    var frame = clip[i];
                    if (frame.Length != data.Length || frame.DtsTicks != number * second / 60 ||
                        BitConverter.ToInt32(frame.Span) != number || frame.Span[4..].ContainsAnyExcept((byte)number))
                        throw new Exception($"Corrupt snapshot at {number}.");
                }
            }
            finally { buffer.ReleaseSnapshot(token); }
        }
        try
        {
            buffer.Allocate(bitrate, 2);
            for (int pass = 0; pass < 4; pass++)
            {
                if (1200L * data.Length <= buffer.CapacityBytes) throw new Exception("Expected a complete wrap.");
                Feed(1140);
                Verify(true);
                bool disk = !buffer.OnDisk;
                if (!buffer.Resize(bitrate, 2, disk ? folder : null) || buffer.OnDisk != disk)
                    throw new Exception("Failed to migrate the replay.");
                Verify(false);
            }
            if (buffer.DroppedFrames != 0) throw new Exception("Unexpected arena drops.");
        }
        finally { buffer.Release(); }
        if (!SpinWait.SpinUntil(() => Committed() == initial && !Directory.EnumerateFiles(folder).Any(), 15000))
            throw new Exception($"Pending native arenas or mappings, committed delta {Committed() - initial} B");
        Directory.Delete(folder);
        Console.WriteLine($"PASS: {next} packets, 4 RAM/disk migrations, 8 intact snapshots, 0 drops, native allocation delta 0 B, no mapping files");
    }
}
