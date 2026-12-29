using System.Reflection;
using Aura.Core.Encoding;

internal static class ReconfigureCheck
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private sealed class Driver(params int[] results) : INvencSession
    {
        public int Attempts;
        public NvencSession.Applied Settings => new() { Multipass = 2, SpatialAq = 1 };
        public int Reconfigure(int multipass, bool spatialAq)
        {
            if (multipass != 0 || !spatialAq) throw new Exception("Unexpected proposed step");
            return results[Attempts++];
        }
        public bool LastSkipFatal => false;
        public string LastSkipReason => "";
        public bool ReleaseFailed => false;
        public int PendingCount => 0;
        public (ArraySegment<byte> Data, long Pts, int PictureType)? TryGet(uint timeoutMs) => null;
        public byte[]? SequenceHeader() => null;
        public string Trace() => "";
        public string Describe() => "";
        public string RcInfo() => "";
        public void EndOfStream() { }
        public void Dispose() { }
    }

    internal static void Run()
    {
        const long minute = 60 * 1000;
        int failures = VideoEncoder.FailuresAfter(0, 0, 0);
        failures = VideoEncoder.FailuresAfter(failures, 0, 25 * minute);
        if (VideoEncoder.FailuresAfter(failures, 25 * minute, 50 * minute) != 3 ||
            VideoEncoder.FailuresAfter(failures, 25 * minute, 56 * minute) != 1)
            throw new Exception("NVENC host failure series must use adjacent gaps");
        string? previous = Environment.GetEnvironmentVariable("AURA_NVENC_HOST");
        try
        {
            Environment.SetEnvironmentVariable("AURA_NVENC_HOST", null);
            if (!VideoEncoder.RemoteHostDisabled) throw new Exception("Default must be local");
            Environment.SetEnvironmentVariable("AURA_NVENC_HOST", "1");
            if (VideoEncoder.RemoteHostDisabled) throw new Exception("Host opt-in was ignored");
        }
        finally { Environment.SetEnvironmentVariable("AURA_NVENC_HOST", previous); }
        foreach (int[] responses in new int[][] { [0], [-18, -13, 0], [-12], [-18, -18, -18] })
        {
            using var encoder = new VideoEncoder();
            using var driver = new Driver(responses);
            var adapter = new NvencLoadAdapter(60, 2, true);
            FieldInfo Field(string name) => typeof(VideoEncoder).GetField(name, Private)!;
            void Invoke(string name, object value) => typeof(VideoEncoder).GetMethod(name, Private)!.Invoke(encoder, [value]);
            Field("_nvenc").SetValue(encoder, driver);
            Field("_nvencAdapter").SetValue(encoder, adapter);
            try
            {
                for (int i = 0; i < 11; i++) encoder.NoteSaturatedInput(123);
                if (encoder.FramesDeferredBeforeConvert != 1 || encoder.FramesSkippedBeforeConvert != 11)
                    throw new Exception("Repeated sampling of one source was counted as different frames");
                encoder.FramesSubmitted = 300;
                encoder.FramesEncoded = 150;
                Invoke("TickNvencAdapter", 5000L);
                foreach (int status in responses)
                {
                    if (adapter.Level != 0 || !encoder.NvencDescription.Contains("проход вкл"))
                        throw new Exception("Unconfirmed NVENC step became visible");
                    Invoke("ApplyPendingReconfigure", driver);
                }
                Invoke("ApplyPendingReconfigure", driver);
                bool applied = responses[^1] == 0;
                if (driver.Attempts != responses.Length || adapter.Level != (applied ? 1 : 0) ||
                    encoder.NvencDescription.Contains("проход выкл") != applied ||
                    adapter.CanAdapt != (responses[^1] != -12) ||
                    (int)Field("_adapterDowngrades").GetValue(encoder)! != adapter.Level ||
                    (int)Field("_adapterMaxLevel").GetValue(encoder)! != adapter.Level)
                    throw new Exception("NVENC retry, applied description or counters diverged");
            }
            finally
            {
                Field("_nvenc").SetValue(encoder, null);
            }
        }
        Console.WriteLine("PASS: NVENC applies only on driver confirmation, transient retry bound, unsupported path, unique deferrals");
    }
}
