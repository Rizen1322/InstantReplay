using System.IO;
using System.Reflection;
using Aura.Core.Engine;
using Aura.Core.Saving;
using Aura.Core.Settings;
using Aura.Core.Storage;

internal static class RecordingStopCheck
{
    public static void Check()
    {
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        var root = Directory.CreateDirectory(Path.Combine("artifacts", "tests", "recording-lifecycle-" + Guid.NewGuid().ToString("N")));
        try
        {
            var settings = new SettingsManager();
            settings.Current.SaveRootPath = root.FullName;
            using var storage = new StorageManager(settings);
            using var engine = new ReplayEngine(settings, storage);
            var engineType = typeof(ReplayEngine);
            void Set(string name, object value) => engineType.GetField(name, Private)!.SetValue(engine, value);
            var audio = engineType.GetField("_audio", Private)!.GetValue(engine)!;
            var audioRunning = audio.GetType().GetField("_running", Private)!;
            var lifecycle = engineType.GetField("_lifecycle", Private)!.GetValue(engine)!;
            var block = engineType.GetMethod("EnterTerminalCaptureBlockedLocked", Private)!;
            var fault = engineType.GetMethod("OnRecorderFaulted", Private)!;

            using (var recorder = new ManualRecorder(Path.Combine(root.FullName, "fault.mp4"),
                       _ => throw new InvalidOperationException("No frames expected"), [], 1))
            {
                Set("_state", EngineState.Running);
                Set("_recorder", recorder);
                Set("_recordingOnly", true);
                Set("_continuousRecordingRequested", true);
                audioRunning.SetValue(audio, true);
                fault.Invoke(engine, [recorder]);
                Require(engine.State == EngineState.Stopped && !engine.IsRecordingToFile && !engine.ReplayActive &&
                        !(bool)audioRunning.GetValue(audio)!, "Recorder fault left the recording-only pipeline running");
            }

            using (var recorder = new ManualRecorder(Path.Combine(root.FullName, "blocked.mp4"),
                       _ => throw new InvalidOperationException("No frames expected"), [], 1))
            using (var recovery = new CancellationTokenSource())
            {
                Set("_state", EngineState.Recovering);
                Set("_recorder", recorder);
                Set("_recorderDetached", true);
                Set("_continuousRecordingRequested", true);
                audioRunning.SetValue(audio, true);
                lock (lifecycle) block.Invoke(engine, [recovery, "simulated recovery failure"]);
                Require(engine.CaptureBlocked && engine.ReplayBufferAvailable && !engine.IsRecordingToFile &&
                        !(bool)audioRunning.GetValue(audio)!, "Terminal recovery did not close the detached recording and audio");
            }

            // A pipeline may rebuild without yielding a ready encoder for a new file.
            Set("_state", EngineState.Running);
            Set("_recordingOnly", true);
            Set("_continuousRecordingRequested", true);
            audioRunning.SetValue(audio, true);
            int stoppedEvents = 0;
            engine.RecordingChanged += active => { if (!active) stoppedEvents++; };
            lock (lifecycle) engineType.GetMethod("ResumeRecordingLocked", Private)!.Invoke(engine, null);
            Require(stoppedEvents == 1 && engine.State == EngineState.Stopped && !engine.IsRecordingToFile &&
                    !(bool)audioRunning.GetValue(audio)!, "Failed recording resume left capture running or missed its stop event");

            engine.Stop();
            using var stale = new CancellationTokenSource();
            stale.Cancel();
            lock (lifecycle) block.Invoke(engine, [stale, "stale failure"]);
            Require(engine.State == EngineState.Stopped && engine.CaptureBlockedReason is null,
                "A stale recovery failure overwrote a completed Stop");
            Console.WriteLine("PASS: recorder fault stops recording-only capture; terminal recovery closes audio/file and respects Stop");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void Require(bool ok, string message) { if (!ok) throw new Exception(message); }
}
