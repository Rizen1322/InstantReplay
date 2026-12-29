using System.IO;
using System.Reflection;
using Aura.Core.Buffering;
using Aura.Core.Engine;
using Aura.Core.Settings;
using Aura.Core.Storage;
using Aura.Core.Audio;
using Vortice.MediaFoundation;

internal static class ReplayModeCheck
{
    internal static void Run()
    {
        CheckSilentAac();
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        string folder = Directory.CreateTempSubdirectory("Aura-ReplayMode-").FullName;
        string original = ReplayVideoBuffer.DiskDirectory;
        try
        {
            using var settings = new SettingsManager(folder);
            var s = settings.Current;
            s.SaveRootPath = folder;
            s.BitrateMbps = 100;
            s.ReplayLengthSeconds = 1800;
            s.ReplayBufferOnDisk = true;
            s.CaptureGameAudio = true;
            using var storage = new StorageManager(settings);
            using var engine = new ReplayEngine(settings, storage);
            var type = typeof(ReplayEngine);
            void Invoke(string name, params object[] args) => type.GetMethod(name, hidden)!.Invoke(engine, args);
            var audio = (ReplayAudioBuffer)type.GetField("_audioBuffer", hidden)!.GetValue(engine)!;
            var video = (ReplayVideoBuffer)type.GetField("_videoBuffer", hidden)!.GetValue(engine)!;
            type.GetField("_recordingOnly", hidden)!.SetValue(engine, true);
            ReplayVideoBuffer.DiskDirectory = Path.Combine(folder, "unused");
            Invoke("InitializeReplayBuffers", s, false);
            Check(false);
            if (Directory.Exists(ReplayVideoBuffer.DiskDirectory))
                throw new Exception("Recording-only allocated the 1800s disk replay.");

            s.BitrateMbps = 1;
            s.ReplayLengthSeconds = 5;
            s.ReplayBufferOnDisk = false;
            for (int i = 0; i < 3; i++)
            {
                Invoke("EnableReplayDuringRecording");
                Check(true);
                if (video.LatestDts != null) throw new Exception("Re-enabled replay exposed previous footage");
                video.Add(new EncodedFrame([12], 0, 1, i, 1, true));
                using var pending = video.PinReplay(10, long.MaxValue, out var token);
                Invoke("DisableReplayDuringRecording");
                Check(false);
                if (pending[0].Span[0] != 12) throw new Exception("Switch dropped a pending save");
                video.ReleaseSnapshot(token);
            }
            void Check(bool enabled)
            {
                if ((video.CapacityBytes > 0) != enabled || (audio.CapacityBytes > 0) != enabled)
                    throw new Exception($"Replay mode {enabled}: video={video.CapacityBytes}, audio={audio.CapacityBytes}");
            }
            Console.WriteLine("PASS: file-only mode skips both rings, three replay toggles keep live snapshots");
        }
        finally
        {
            ReplayVideoBuffer.DiskDirectory = original;
            Directory.Delete(folder);
        }
    }

    private static void CheckSilentAac()
    {
        MediaFactory.MFStartup();
        try
        {
            foreach (var kind in new[] { AudioTrackKind.Game, AudioTrackKind.Mic })
            {
                int channels = kind == AudioTrackKind.Mic ? 1 : 2;
                var silence = ReplayAudioBuffer.SilentAccessUnit(kind);
                using var decoder = new AacDecoder(48000, channels, [0x11, (byte)(0x80 | channels << 3)]);
                var samples = new List<float>();
                for (int i = 0; i < 50; i++)
                    decoder.Decode(silence, i * 1024L * TimeSpan.TicksPerSecond / 48000, samples);
                decoder.Complete(samples);
                if (samples.Count < 49 * 1024 * channels || !samples.All(x => Math.Abs(x) < 0.00001f))
                    throw new Exception($"AAC silence check failed for {kind}, {samples.Count} samples");
            }
            Console.WriteLine("PASS: Windows decoded mono and stereo fallback AAC silence");
        }
        finally { MediaFactory.MFShutdown(); }
    }
}
