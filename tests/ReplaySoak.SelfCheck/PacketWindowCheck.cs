using System.Text.Json;
using Aura.Core.Buffering;
using Aura.Core.Diagnostics;
using Aura.Core.Logging;
using Aura.Core.Settings;

/// <summary>Только для синтетического окна 60–120 с из nvenc_ab.py, без захвата и GPU.</summary>
internal static class PacketWindowCheck
{
    public static void Run(string prefix, string destination)
    {
        string path = Path.GetFullPath(destination);
        if (!path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || File.Exists(path) || File.Exists(path + ".part"))
            throw new InvalidDataException("Expected a fresh MP4 path.");
        string[] lines = File.ReadAllLines(prefix + ".crc");
        var codec = lines.Contains("#codec_id 0: hevc") ? VideoCodec.HEVC :
            lines.Contains("#codec_id 0: h264") ? VideoCodec.H264 : throw new InvalidDataException("Expected AVC or HEVC.");
        if (!lines.Contains("#dimensions 0: 2560x1440") || !lines.Contains("#tb 0: 1/15360") ||
            lines.Count(l => !l.StartsWith('#')) != EncodeFileInput.ExpectedFrames)
            throw new InvalidDataException("Expected a minute of 1440p60, timescale 15360.");

        Log.Init(Path.Combine(Path.GetDirectoryName(path)!, "mux-logs"));
        try
        {
            using var raw = File.OpenRead(prefix + ".annexb");
            const long start = TimeSpan.TicksPerSecond; // leave room for negative DTS at the first B-GOP
            const int fps = EncodeFileInput.Fps;
            static long Ticks(string n) => (long)Math.Round(long.Parse(n) * (TimeSpan.TicksPerSecond / 15360.0));
            var window = new EncodeFileWindow();
            using var recorder = new EncodeFileRecording(path, codec, 2560, 1440, fps, () => null);
            byte[] buffer = new byte[2 << 20];
            foreach (string row in lines.Where(l => !l.StartsWith('#')))
            {
                string[] fields = row.Split(',', StringSplitOptions.TrimEntries);
                int bytes = int.Parse(fields[4]);
                // The framecrc muxer omits F= for AV_PKT_FLAG_KEY alone.
                string? flags = fields.FirstOrDefault(f => f.StartsWith("F="));
                bool key = flags is null || (Convert.ToInt32(flags[2..], 16) & 1) != 0;
                if (bytes <= 0 || bytes > buffer.Length || Ticks(fields[3]) <= 0)
                    throw new InvalidDataException("Unexpected fixture packet.");
                raw.ReadExactly(buffer, 0, bytes);
                var frame = new EncodedFrame(buffer, 0, bytes, start + Ticks(fields[2]), Ticks(fields[3]), key,
                    start + Ticks(fields[1]));
                recorder.OnFrame(frame);
                window.Add(frame, start);
                // The fixture is accelerated. Yield periodically to the asynchronous MP4 writer.
                if (raw.Position % 4_000_000 < bytes) Thread.Sleep(24);
            }
            var output = window.Finish();
            Console.WriteLine($"Packet window {codec} {JsonSerializer.Serialize(output)}");
            if (raw.Position != raw.Length || output.MissingSlots != 0 || output.ExtraPacketsInSlot != 0 ||
                output.NonIncreasingDts != 0 || output.PtsBeforeDts != 0 ||
                (codec == VideoCodec.HEVC && output.ReorderedPts == 0))
                throw new InvalidDataException("Invalid fixture timeline or missing B-frame control.");
            recorder.Complete();
        }
        finally { Log.Shutdown(); }
    }
}
