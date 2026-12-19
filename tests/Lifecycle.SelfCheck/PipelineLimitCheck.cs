using System.IO;
using System.Reflection;
using Aura.Core.Buffering;
using Aura.Core.Encoding;
using Aura.Core.Engine;
using Aura.Core.Saving;
using Aura.Core.Settings;
using Aura.Core.Storage;

// Run in its own process. Deliberately exhaust the process-wide budget, never clear it.
internal static class PipelineLimitCheck
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Check()
    {
        var root = Directory.CreateTempSubdirectory("Aura-PipelineLimit-");
        Environment.SetEnvironmentVariable("AURA_DATA_DIR", root.FullName);
        try
        {
            var settings = new SettingsManager();
            settings.Current.SaveRootPath = root.FullName;
            settings.Current.CaptureGameAudio = settings.Current.CaptureMicrophone = false;
            using var storage = new StorageManager(settings);
            using var engine = new ReplayEngine(settings, storage);
            var type = typeof(ReplayEngine);
            var pipeline = type.GetField("_pipeline", Private)!;
            var budget = type.Assembly.GetType("Aura.Core.Engine.AbandonedPipelines")!;
            var intent = Enum.Parse(type.Assembly.GetType("Aura.Core.Engine.PipelineStopIntent")!, "CaptureRestart");
            int limit = (int)budget.GetField("Limit")!.GetRawConstantValue()!;
            int Count() => (int)budget.GetProperty("Count")!.GetValue(null)!;
            object Get(string field) => type.GetField(field, Private)!.GetValue(engine)!;
            void Set(string field, object? value) => type.GetField(field, Private)!.SetValue(engine, value);
            var video = (ReplayVideoBuffer)Get("_videoBuffer");
            video.MaxDurationTicks = 10 * TimeSpan.TicksPerSecond;
            video.Allocate(4_000_000, 10);
            video.Add(new EncodedFrame([42], 0, 1, 0, 100, true));
            video.Add(new EncodedFrame([43], 0, 1, 100, 100, false));
            int notices = 0;
            engine.Warning += _ => notices++;
            Require(Count() == 0 && limit == 3, "Run the limit check in a clean process");
            using var recorder = new ManualRecorder(Path.Combine(root.FullName, "in-progress.mp4"),
                _ => throw new Exception("No encoder frames expected"), [], 100);
            Set("_recorder", recorder);
            Set("_continuousRecordingRequested", true);
            for (int i = 1; i <= limit; i++)
            {
                var session = Activator.CreateInstance(pipeline.FieldType, [(long)i])!;
                var encoder = new VideoEncoder();
                // Simulate the outcome of a timed-out shutdown. The separate stall test
                // exercises the actual timeout. This test never creates a D3D device.
                typeof(VideoEncoder).GetProperty("ResourcesAbandoned", Private)!.SetValue(encoder, true);
                pipeline.FieldType.GetField("Encoder")!.SetValue(session, encoder);
                Set("_pipeline", session);
                Set("_state", EngineState.Running);
                lock (Get("_lifecycle")) type.GetMethod("StopLocked", Private)!.Invoke(engine, [intent]);
                Require(Count() == i && ReferenceEquals(encoder, pipeline.FieldType.GetField("Encoder")!.GetValue(session)),
                    "Unsafe disposal or missing retained session");
                budget.GetMethod("Add")!.Invoke(null, [session]);
                Require(Count() == i, "A retained pipeline was counted twice");
                if (i < limit) Require(engine.State == EngineState.Recovering && notices == 0,
                    "Recovery blocked before the last available attempt");
            }

            Require(engine.CaptureBlocked && notices == 1 && !engine.ReplayActive && engine.ReplayBufferAvailable &&
                    !engine.IsRecordingToFile && !(bool)Get("_continuousRecordingRequested"),
                    "The third failed teardown must block recovery synchronously and close the detached file");
            using (var clip = video.PinReplay(TimeSpan.TicksPerSecond, long.MaxValue, out long token))
            {
                try { Require(clip.Count == 2 && clip[0].Span[0] == 42 && clip[1].Span[0] == 43, "Lost buffered video"); }
                finally { video.ReleaseSnapshot(token); }
            }
            Require(!Directory.EnumerateFiles(root.FullName, "*.mp4*").Any(), "Unexpected file on terminal block");

            void Reject(Action action)
            {
                try { action(); }
                catch (Exception ex) when (ex.GetBaseException() is InvalidOperationException error &&
                                            error.Message.Contains("Перезапустите Aura")) { return; }
                throw new Exception("A new start was allowed after the limit");
            }

            // Disable the settings dependency during attempted starts, so a broken
            // check fails before any media device could be opened even on a real GPU.
            foreach (bool stopped in new[] { false, true })
            {
                if (stopped) engine.Stop();
                Set("_settings", null);
                try
                {
                    long generation = (long)Get("_captureGeneration");
                    Reject(engine.Start);
                    Reject(engine.Toggle);
                    Reject(() => engine.StartFromAutostart());
                    Reject(engine.StartRecordingToFile);
                    if (stopped)
                        Reject(() => type.GetMethod("StartLocked", Private)!.Invoke(engine, [false, Get("_captureBackend"), null]));
                    Require(generation == (long)Get("_captureGeneration") && Count() == limit,
                            "A new capture generation was created");
                }
                finally { Set("_settings", settings); }
            }
            Console.WriteLine("PASS: three abandoned pipelines block recovery, start, toggle, autostart and recording. Buffered packets intact.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }
}
