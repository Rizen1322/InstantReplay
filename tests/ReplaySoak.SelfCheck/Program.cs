using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Aura.Core.Buffering;
using Aura.Core.Logging;
using Aura.Core.Saving;
using Aura.Core.Saving.Mp4;

// На входе только синтетические файлы. Ни окна, ни микрофона, ни сетевого доступа.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is ["--recovery", var input])
{
    RecoveryCheck.Run(input);
    return;
}
bool accelerated = args.Skip(2).Contains("--accelerated");
bool disk = args.Skip(2).Contains("--disk");
if (args.Length != 2 + (accelerated ? 1 : 0) + (disk ? 1 : 0) ||
    !int.TryParse(args[1], out int seconds) || seconds is < 12 or > 86400 ||
    seconds % 60 is > 0 and < 12)
    throw new ArgumentException("ReplaySoak.SelfCheck <fixture-directory> <seconds: 12..86400, stop at a minute boundary or after the 12 s cycle> [--accelerated] [--disk]");
if (disk && !OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Disk replay requires Windows.");
const long Second = TimeSpan.TicksPerSecond;
const int Fps = 60, Length = 20;
var root = Path.GetFullPath(args[0]);
var output = Directory.CreateDirectory(Path.Combine(root, $"soak-{Guid.NewGuid():N}")).FullName;
Console.WriteLine(output);
if (accelerated) Console.WriteLine("Accelerated media time. Full GC every ten simulated minutes, no pacing.");
var packets = File.ReadAllLines(Path.Combine(root, "source.csv")).Select(line => line.Split(',')).ToArray();
var source = File.ReadAllBytes(Path.Combine(root, "source.h264"));
int offset = 0;
var frames = packets.Select(p =>
{
    int size = int.Parse(p[0]);
    offset += size;
    return (Start: offset - size, Size: size, Key: p[1].Contains('K'));
}).ToArray();
if (offset != source.Length || frames.Length != 8 * Fps || frames.Where((f, i) => f.Key != (i % Fps == 0)).Any())
    throw new InvalidDataException("Expected 8 seconds of H.264 with 1-second GOPs.");
var game = ReadAac(Path.Combine(root, "game.aac"));
var mic = ReadAac(Path.Combine(root, "mic.aac"));
var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 640, 360, [],
    source.AsSpan(0, frames[0].Size)) with { FrameRate = Fps };
(AudioTrackKind Kind, Mp4AudioFormat Format)[] tracks =
[
    (AudioTrackKind.Game, new(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 128000, "Game")),
    (AudioTrackKind.Mic, new(48000, 1, Mp4AudioFormat.AacLcConfig(48000, 1), 96000, "Mic"))
];

Log.Init(Path.Combine(output, "logs"));
using var self = Process.GetCurrentProcess();
using var csv = new StreamWriter(Path.Combine(output, "metrics.csv")) { AutoFlush = true };
csv.WriteLine("frames,elapsed_s,cpu_s,rss_bytes,handles,managed_bytes,allocated_bytes,ring_bytes,audio_bytes,drops,max_add_us,max_late_ms,finish_ms,save_ms,after_gc_bytes,committed_bytes,gen2," +
              "disk,arena_resident_bytes,arena_reserved_bytes,flush_backlog,flush_errors,unlock_errors,max_wake_late_ms");
var video = OperatingSystem.IsWindows() ? new ReplayVideoBuffer() : new ReplayVideoBuffer((size, _) => new TestArena(size));
var audio = new ReplayAudioBuffer();
ManualRecorder? writer = null;
video.MaxDurationTicks = audio.MaxDurationTicks = Length * Second;
var clock = Stopwatch.StartNew();
try
{
    video.Allocate(6_000_000, Length, disk ? output : null);
    if (video.OnDisk != disk) throw new InvalidDataException("Unexpected replay storage.");
    audio.Allocate(Length, game: true, mic: true);
    int audioIndex = 0;
    double addUs = 0, lateMs = 0, wakeLateMs = 0, finishMs = 0, saveMs = 0;
    for (int i = 0; i < seconds * Fps; i++)
    {
        long pts = i * Second / Fps, end = (i + 1L) * Second / Fps;
        if (!accelerated)
        {
            long wait = pts - clock.Elapsed.Ticks;
            if (wait > 0)
            {
                Thread.Sleep(TimeSpan.FromTicks(wait));
                wakeLateMs = Math.Max(wakeLateMs, (clock.Elapsed.Ticks - pts) / 10000.0);
            }
            lateMs = Math.Max(lateMs, (clock.Elapsed.Ticks - pts) / 10000.0);
        }
        int phase = i % (60 * Fps);
        if (phase == 0 || phase == 8 * Fps)
            writer = new ManualRecorder(Path.Combine(output, $"record-{i}.mp4"), _ => format, tracks, Second / Fps);

        var packet = frames[i % frames.Length];
        var frame = new EncodedFrame(source, packet.Start, packet.Size, pts, end - pts, packet.Key);
        long t = Stopwatch.GetTimestamp();
        video.Add(frame);
        addUs = Math.Max(addUs, Stopwatch.GetElapsedTime(t).TotalMicroseconds);
        writer?.OnFrame(frame);
        while (audioIndex * 1024L * Second / 48000 < end)
        {
            long ticks = audioIndex * 1024L * Second / 48000;
            foreach (var (kind, _) in tracks)
            {
                var samples = kind == AudioTrackKind.Game ? game : mic;
                var data = samples[audioIndex % samples.Length];
                audio.Add(kind, data, ticks);
                writer?.OnAudio(kind, data, ticks);
            }
            audioIndex++;
        }

        if (writer is not null && (phase + 1 == 6 * Fps || phase + 1 == 10 * Fps))
        {
            t = Stopwatch.GetTimestamp();
            writer.SealVideo();
            if (phase >= 8 * Fps)
            {
                writer.Discard();
                if (File.Exists(writer.FilePath)) throw new InvalidDataException("Discard published a file.");
            }
            else
            {
                var result = writer.Finish();
                if (!result.Ok || result.Error is not null) throw new InvalidDataException(result.Error ?? "Finish failed.");
                if (!Mp4Defragment.IsCompleteProgressive(result.Files.Single())) throw new InvalidDataException("Bad MP4.");
            }
            writer.Dispose();
            if (writer.QueuedBytes != 0 || File.Exists(writer.FilePath + ".part")) throw new InvalidDataException("Writer did not drain.");
            writer = null;
            finishMs = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
        }

        if (phase + 1 == 12 * Fps)
        {
            t = Stopwatch.GetTimestamp();
            using var snapshot = video.PinReplay(pts - (end - 5 * Second), pts, out long token);
            try
            {
                if (snapshot.Count != 5 * Fps || !snapshot[0].IsKeyframe) throw new InvalidDataException("Bad replay boundary.");
                var sound = audio.SnapshotForClip(snapshot[0].PtsTicks, end, null, tracks.Select(t => t.Kind).ToArray());
                string file = ReplaySaver.Save(Path.Combine(output, $"replay-{i}.mp4"), snapshot, format, sound, tracks);
                if (!Mp4Defragment.IsCompleteProgressive(file)) throw new InvalidDataException("Bad replay.");
                video.CommitReplay(token);
            }
            finally { video.ReleaseSnapshot(token); }
            saveMs = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
        }
        if ((i + 1) % Fps != 0) continue;
        // Только для отдельного ускоренного теста достижимых объектов.
        // В часовом прогоне с реальным темпом сборщиком управляет сама среда .NET.
        long live = accelerated && (i + 1) % (600 * Fps) == 0 ? GC.GetTotalMemory(true) : 0;
        var arena = video.GetMemoryStats();
        self.Refresh();
        csv.WriteLine($"{i+1},{clock.Elapsed.TotalSeconds:F4},{self.TotalProcessorTime.TotalSeconds:F4},{self.WorkingSet64}," +
            $"{self.HandleCount},{GC.GetTotalMemory(false)},{GC.GetTotalAllocatedBytes()},{video.TotalBytes},{audio.TotalBytes},{video.DroppedFrames}," +
            $"{addUs:F2},{lateMs:F2},{finishMs:F3},{saveMs:F3},{live},{GC.GetGCMemoryInfo().TotalCommittedBytes},{GC.CollectionCount(2)}," +
            $"{(arena.OnDisk ? 1 : 0)},{arena.ResidentBytes},{arena.ReservedAddressBytes},{arena.FlushBacklog},{arena.FlushErrors},{arena.UnlockErrors},{wakeLateMs:F2}");
        addUs = lateMs = wakeLateMs = finishMs = saveMs = 0;
        if ((i + 1) % (60 * Fps) == 0) Console.WriteLine($"{i+1} frames, {video.DroppedFrames} drops");
    }
    if (video.DroppedFrames != 0 || Directory.EnumerateFiles(output, "*.part").Any())
        throw new InvalidDataException("Drops or unfinished files.");
    if (disk)
    {
        var stats = video.GetMemoryStats();
        if (stats.FlushErrors > 0 || stats.UnlockErrors > 0)
            throw new IOException($"Disk buffer failed to flush {stats.FlushErrors} or unlock {stats.UnlockErrors} times.");
    }
    Console.WriteLine($"PASS: {seconds * Fps} packets, {seconds} media s, {clock.Elapsed.TotalSeconds:F3} elapsed s, " +
                      $"{(disk ? "Win32 disk" : OperatingSystem.IsWindows() ? "Win32 RAM" : "test arena")}, capacity {video.CapacityBytes}");
}
finally
{
    writer?.Dispose();
    video.Release();
    audio.Release();
    Log.Shutdown();
}
if (disk && !SpinWait.SpinUntil(() => !Directory.EnumerateFiles(output, "*.buffer").Any(), 5000))
    throw new IOException("Replay file left open after release.");

static byte[][] ReadAac(string path)
{
    var data = File.ReadAllBytes(path);
    var result = new List<byte[]>();
    for (int i = 0; i < data.Length;)
    {
        if (i + 7 > data.Length || data[i] != 255 || (data[i+1] & 0xf1) != 0xf1) throw new InvalidDataException("Expected ADTS.");
        int n = (data[i+3] & 3) << 11 | data[i+4] << 3 | data[i+5] >> 5;
        if (n <= 7 || i + n > data.Length) throw new InvalidDataException("Bad AAC frame.");
        result.Add(data[(i+7)..(i+n)]);
        i += n;
    }
    if (result.Count != 376) throw new InvalidDataException("Expected 8 seconds of 48 kHz AAC plus priming.");
    return result.Skip(1).ToArray();
}

// Вне Windows проверяем кольцо, сроки жизни и MP4, без имитации VirtualAlloc/VirtualFree.
// RSS включает все затронутые страницы этой арены до Release.
sealed unsafe class TestArena(long size) : ArenaStorage(size)
{
    public override IntPtr Base { get; } = (IntPtr)NativeMemory.Alloc((nuint)size);
    public override int ResidentChunks => ChunkCount;
    public override void EnsureChunk(int index) { }
    public override void Prepare(int index) { }
    public override void ReleaseChunk(int index) { }
    protected override void Free() => NativeMemory.Free((void*)Base);
}
