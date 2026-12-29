using System.IO;
using System.Reflection;
using Aura.Core.Buffering;
using Aura.Core.Engine;
using Aura.Core.Settings;
using Aura.Core.Storage;

// Задаём свободное место через расчёт бюджета. Не заполняем том и не запускаем
// захват: проверяем настройки, которые получил бы восстанавливаемый конвейер.
internal static class ReplaySpaceCheck
{
    internal static void Check()
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var folder = Directory.CreateTempSubdirectory("Aura-ReplaySpace-");
        try
        {
            using var settings = new SettingsManager(folder.FullName);
            var s = settings.Current;
            s.SaveRootPath = folder.FullName;
            s.Codec = VideoCodec.H264;
            s.BitrateMode = BitrateMode.Economy;
            s.BitrateMbps = 30;
            s.ReplayBufferOnDisk = true;
            s.ReplayLengthSeconds = 180;
            s.CaptureGameAudio = true;
            s.CaptureMicrophone = false;
            s.TrackMode = AudioTrackMode.GameOnly;
            s.RenderDeviceId = "active-renderer";

            using var storage = new StorageManager(settings);
            using var engine = new ReplayEngine(settings, storage);
            var type = typeof(ReplayEngine);
            FieldInfo Field(string name) => type.GetField(name, hidden)!;
            T Value<T>(string name) => (T)type.GetProperty(name, hidden)!.GetValue(engine)!;
            var applied = Field("_appliedConfig");
            object Profile(AppSettings source) => applied.FieldType.GetMethod("From")!.Invoke(null, [source])!;
            var original = Profile(s);
            applied.SetValue(engine, original);
            Field("_state").SetValue(engine, EngineState.Recovering);
            Field("_trackModeAtRestart").SetValue(engine, AudioTrackMode.Separate);
            ((ReplayVideoBuffer)Field("_videoBuffer").GetValue(engine)!).MaxDurationTicks = 180 * TimeSpan.TicksPerSecond;

            bool Accept(bool resize, long free)
            {
                Func<string, long?> quota = _ => free;
                try
                {
                    type.GetMethod("CheckReplayProfileSpace", hidden)!.Invoke(engine, [resize, quota]);
                    return true;
                }
                catch (TargetInvocationException ex) when (ex.InnerException is InsufficientDiskSpaceException)
                {
                    return false;
                }
            }

            s.BitrateMode = BitrateMode.Quality;
            s.CaptureGameAudio = false;
            s.CaptureMicrophone = true;
            s.TrackMode = AudioTrackMode.MicOnly;
            s.RenderDeviceId = null;
            s.CaptureDeviceId = "next-mic";
            s.GameVolumePercent = 43;
            s.SaveRootPath = Path.Combine(folder.FullName, "next");

            CheckRejected(resize: false, free: 1100L << 20);
            s.ReplayLengthSeconds = 10;
            s.ReplayBufferOnDisk = false;
            s.BitrateMbps = 48;
            CheckRejected(resize: true, free: 0);

            if (!Accept(resize: true, long.MaxValue) ||
                !Equals(Profile(Value<AppSettings>("ActivePipelineSettings")), Profile(s)) ||
                Value<int>("ActiveReplaySeconds") != 10 || Value<AudioTrackMode>("ActiveTrackMode") != AudioTrackMode.MicOnly ||
                !Equals(Field("_trackModeAtRestart").GetValue(engine), AudioTrackMode.Separate))
                throw new Exception("The accepted retry used a rejected profile or changed the previous segment's audio");
            Console.WriteLine("PASS: rejected replay settings stay pending across recovery, live path and volume survive, retry keeps previous track selection");

            void CheckRejected(bool resize, long free)
            {
                var requested = Profile(s);
                if (Accept(resize, free)) throw new Exception("Low quota accepted a more expensive replay");
                var active = Value<AppSettings>("ActivePipelineSettings");
                if (!Equals(Profile(active), original) || !Equals(Profile(s), requested) ||
                    active.GameVolumePercent != 43 || active.SaveRootPath != s.SaveRootPath ||
                    Value<int>("ActiveReplaySeconds") != 180 || Value<AudioTrackMode>("ActiveTrackMode") != AudioTrackMode.GameOnly ||
                    !Equals(Field("_trackModeAtRestart").GetValue(engine), AudioTrackMode.Separate))
                    throw new Exception("Recovery adopted rejected capture settings or lost live settings");
            }
        }
        finally { folder.Delete(); }
    }
}
