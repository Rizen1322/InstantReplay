using System.Diagnostics;
using System.IO;
using System.Reflection;
using Aura.Core.Buffering;
using Aura.Core.Engine;
using Aura.Core.Settings;
using Aura.Core.Storage;

// Только синтетические пакеты. Не запускаем ни захват, ни аудиоустройства,
// ни запись файла. Чтения и завершение проходят через настоящую очередь.
internal static class ReplayAudioWindowCheck
{
    private enum Change { Shrink, ReplaceSources, ReEnable, RecordingOnly, Format, LastWindow, Grow, Stop }
    private const int Frames = 120 * 48_000 / 1024;
    private const long Second = TimeSpan.TicksPerSecond;
    private const int TimeoutMs = 10_000;
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static void Check()
    {
        string folder = Directory.CreateTempSubdirectory("Aura-ReplayAudio-").FullName;
        try
        {
            foreach (var change in Enum.GetValues<Change>()) CheckChange(folder, change);
            Console.WriteLine("PASS: pending AAC snapshots survive resize, source replacement, replay toggles, format change and Stop");
        }
        finally { Directory.Delete(folder); }
    }

    private delegate void Invoke(string name, params object?[] args);

    private static void ApplyChange(Change change, AppSettings settings, Invoke call)
    {
        settings.ReplayLengthSeconds = 10;
        switch (change)
        {
            case Change.ReplaceSources:
                settings.CaptureGameAudio = false; // оба выключены, RestartAudioLocked не открывает устройства
                call("ApplyBufferSize", false);
                call("RestartAudioLocked");
                break;
            case Change.ReEnable:
            case Change.RecordingOnly:
                call("DisableReplayDuringRecording");
                if (change == Change.RecordingOnly) break;
                settings.CaptureMicrophone = true;
                settings.TrackMode = AudioTrackMode.Mixed;
                call("EnableReplayDuringRecording");
                break;
            case Change.Format:
                call("ClearReplayForFormatChange", 0L);
                break;
            default:
                call("ApplyBufferSize", true);
                if (change is Change.LastWindow or Change.Grow)
                {
                    settings.ReplayLengthSeconds = change == Change.Grow ? 140 : 20;
                    call("ApplyBufferSize", true);
                }
                break;
        }
    }

    private static void CheckChange(string folder, Change change)
    {
        using var settings = new SettingsManager(folder);
        var s = settings.Current;
        s.SaveRootPath = folder;
        s.BitrateMbps = 1;
        s.ReplayLengthSeconds = 120;
        s.ReplayBufferOnDisk = false;
        s.CaptureGameAudio = true;
        s.CaptureMicrophone = false;
        s.TrackMode = AudioTrackMode.GameOnly;
        using var storage = new StorageManager(settings);
        using var engine = new ReplayEngine(settings, storage);
        T Get<T>(string name) => (T)typeof(ReplayEngine).GetField(name, Hidden)!.GetValue(engine)!;
        void Call(string name, params object?[] args) => typeof(ReplayEngine).GetMethod(name, Hidden)!.Invoke(engine, args);
        void Require(bool ok, string detail)
        {
            if (!ok) throw new InvalidOperationException($"{change}: {detail}");
        }

        Call("InitializeReplayBuffers", s, false);
        var audio = Get<ReplayAudioBuffer>("_audioBuffer");
        var lifecycle = Get<object>("_lifecycle");
        long oldCapacity = audio.CapacityBytes;
        long start = (long)(Stopwatch.GetTimestamp() * (Second / (double)Stopwatch.Frequency)) - 120 * Second;
        long Pts(int i) => start + i * 1024L * Second / 48_000;
        audio.NoteSourceChange(start);
        var packet = new byte[512];
        for (int i = 0; i < Frames; ++i) audio.Add(AudioTrackKind.Game, packet, Pts(i));

        using var first = new ManualResetEventSlim();
        using var last = new ManualResetEventSlim();
        using var entered = new CountdownEvent(2);
        var reads = new AudioTrackSnapshot?[2];
        bool stopped = false;
        if (change == Change.Stop)
            engine.ReplaySaved += (_, _) => { engine.Stop(); stopped = true; };

        Task Enqueue(int index, ManualResetEventSlim ready)
        {
            Func<(string Path, int Seconds)> Read(Action<long> account)
            {
                entered.Signal();
                if (!ready.Wait(TimeoutMs)) throw new TimeoutException("Timed out waiting for the synthetic AAC tail");
                var clip = audio.SnapshotForClip(start, Pts(Frames), null, [AudioTrackKind.Game]);
                account(clip.PayloadBytes);
                reads[index] = clip[AudioTrackKind.Game];
                // Вызов Stop из события сохранения не ждёт свой же поток.
                return index == 0 && change == Change.Stop ? () => ("synthetic.mp4", 120) : null!;
            }
            Call("QueueSave", 120, (Func<Action<long>, Func<(string Path, int Seconds)>>)Read, null, null, null);
            return Get<Task>("_saveTask");
        }

        Task one = Enqueue(0, first), two = Enqueue(1, last);
        try
        {
            Require(entered.Wait(TimeoutMs), "the two readers did not enter the queue");
            lock (lifecycle)
            {
                ApplyChange(change, s, Call);
                for (int i = Frames; i < Frames + 47; ++i) audio.Add(AudioTrackKind.Game, packet, Pts(i));
            }

            first.Set();
            Require(one.Wait(TimeoutMs), "first reader did not finish");
            Require(change != Change.Stop || stopped, "Stop failed or waited for its own save worker");
            Require(audio.MaxDurationTicks >= 120 * Second && audio.CapacityBytes >= oldCapacity,
                $"shrunk before the last read: {audio.MaxDurationTicks / Second} s, {audio.CapacityBytes} bytes");
            lock (lifecycle)
            {
                last.Set();
                Require(two.Wait(TimeoutMs), "the save worker waited for the lifecycle lock");
            }
        }
        finally
        {
            first.Set();
            last.Set();
            two.Wait(TimeoutMs);
        }

        foreach (var read in reads)
            Require(read is { Frames.Count: Frames } && read.FirstPtsTicks == start && read.ExpectedStartTicks == start,
                $"lost historical packets: {read?.Frames.Count}/{Frames}, first={read?.FirstPtsTicks}, expected={start}");
        if (change is Change.RecordingOnly or Change.Stop)
        {
            Require(audio.CapacityBytes == 0, "inactive audio rings not released after the last read");
            return;
        }

        var expected = new ReplayAudioBuffer();
        expected.Allocate(s.ReplayLengthSeconds, true, s.CaptureMicrophone, s.TrackMode == AudioTrackMode.Mixed);
        Require(audio.MaxDurationTicks == s.ReplayLengthSeconds * Second && audio.CapacityBytes == expected.CapacityBytes,
            $"wrong final window: {audio.MaxDurationTicks / Second} s, {audio.CapacityBytes}/{expected.CapacityBytes} bytes");
        if (s.ReplayLengthSeconds < 120)
            Require(audio.Snapshot(start, start + Second)[AudioTrackKind.Game]?.Frames.Count == 0,
                "old packets remained after shrinking the window");
    }
}
