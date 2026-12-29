using System.IO;
using System.Reflection;
using Aura.Core.Buffering;
using Aura.Core.Encoding;
using Aura.Core.Engine;
using Aura.Core.Saving;
using Aura.Core.Saving.Mp4;
using Aura.Core.Settings;
using Aura.Core.Storage;

// Model a slow encoder and a slow disk independently. No capture, input or driver is started.
internal static class RecordingShutdownCheck
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
    private const long Step = TimeSpan.TicksPerSecond / 10;

    public static async Task Run()
    {
        var root = Directory.CreateTempSubdirectory("Aura-shutdown-");
        try
        {
            using var settings = new SettingsManager(root.FullName);
            settings.Current.SaveRootPath = root.FullName;
            using var storage = new StorageManager(settings);
            await CheckFormatChange(settings, storage);
            await CheckQueuedFrames(settings, storage);
        }
        finally { root.Delete(true); }
    }

    private static void Put(object owner, string field, object value) =>
        owner.GetType().GetField(field, Fields)!.SetValue(owner, value);

    private static async Task CheckFormatChange(SettingsManager settings, StorageManager storage)
    {
        using var engine = new ReplayEngine(settings, storage, () => []);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Put(engine, "_saveTask", blocked.Task);
        Put(engine, "_state", EngineState.Saving);
        var rebuild = Task.Run(() => typeof(ReplayEngine).GetMethod("StopForRebuildLocked", Fields)!.Invoke(engine, [false]));
        try
        {
            await rebuild.WaitAsync(TimeSpan.FromSeconds(3));
            if (engine.State != EngineState.Stopped || !engine.HasPendingWrites)
                throw new Exception("Format change lost the pending save or kept the obsolete format");
        }
        finally
        {
            blocked.SetResult();
            await rebuild;
        }
        Console.WriteLine("PASS: format change releases the old session while the previous file is still writing");
    }

    private static async Task CheckQueuedFrames(SettingsManager settings, StorageManager storage)
    {
        string path = Path.Combine(settings.Current.SaveRootPath, "drain.mp4");
        using var engine = new ReplayEngine(settings, storage, () => []);
        var pipeline = (PipelineSession)typeof(ReplayEngine).GetField("_pipeline", Fields)!.GetValue(engine)!;
        var encoder = pipeline.Encoder = new VideoEncoder();
        Put(engine, "_state", EngineState.Running);
        Put(encoder, "_running", true);
        Put(encoder, "_lastQueuedPts", 5 * Step);
        using var recorder = new ManualRecorder(path, first =>
            Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1280, 720, [], first) with { FrameRate = 10 }, [], Step);
        Put(engine, "_recorder", recorder);
        Put(engine, "_continuousRecordingRequested", true);
        void Deliver(int frame)
        {
            byte[] data = Convert.FromHexString("000000016764001facb201405ff2e022000003000200000300f01e3064900000000168ebc3cb22c0000000016580");
            data[^1] += (byte)frame;
            recorder.OnFrame(new EncodedFrame(data, 0, data.Length, frame * Step, Step, true));
            Put(encoder, "_lastDeliveredDts", frame * Step);
        }
        Deliver(0);
        engine.RequestRecordingStop();
        var exiting = Task.Run(engine.Dispose);
        var stopping = typeof(ReplayEngine).GetField("_stopRequested", Fields)!;
        if (!SpinWait.SpinUntil(() => (bool)stopping.GetValue(engine)!, 3000)) throw new TimeoutException("Stop not requested");
        var running = typeof(VideoEncoder).GetField("_running", Fields)!;
        if (!SpinWait.SpinUntil(() => !(bool)running.GetValue(encoder)!, 120))
            for (int i = 1; i <= 6; i++) Deliver(i);
        await exiting.WaitAsync(TimeSpan.FromSeconds(6));
        var actual = Mp4Recording.Inspect(path);
        if (actual.Frames != 6 || Math.Abs(actual.Video.End - 0.6) > 0.001)
            throw new Exception($"Shutdown wrote {actual.Frames} frames through {actual.Video.End}s, expected 6 through 0.6s");
        Console.WriteLine("PASS: shutdown waits for five queued frames, excludes the seventh and publishes six");
    }
}
