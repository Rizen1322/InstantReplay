using Aura.Core.Settings;

namespace Aura.Core.Diagnostics;

internal sealed record EncodeFileInput(string Path, int Warmup, int Mbps, BitrateMode Mode, int Height)
{
    internal const string Switch = "--selftest-encode-file";
    internal const int Fps = 60;
    internal const int ExpectedFrames = 60 * Fps;

    internal static EncodeFileInput Parse(string[] args)
    {
        int i = Array.IndexOf(args, Switch);
        if (!args.Contains("--dev") || i < 0 || i + 4 >= args.Length ||
            !int.TryParse(args[i + 2], out int warmup) || warmup < 0 || warmup > int.MaxValue / Fps ||
            !int.TryParse(args[i + 3], out int mbps) || mbps is < 1 or > 2147 ||
            !Enum.TryParse<BitrateMode>(args[i + 4], true, out var mode) || !Enum.IsDefined(mode))
            throw new ArgumentException("--dev --selftest-encode-file <file> <warmup seconds> <Mbps> <Quality|Economy> [height]");
        int height = 1440;
        if (i + 5 < args.Length && !args[i + 5].StartsWith("--", StringComparison.Ordinal) &&
            (!int.TryParse(args[i + 5], out height) || height is < 2 or > 9216 ||
             height % 2 != 0 || height * 16 / 9 % 2 != 0))
            throw new ArgumentException("Для NV12 и P010 нужны чётные размеры кадра в пределах D3D11.");
        return new EncodeFileInput(System.IO.Path.GetFullPath(args[i + 1]), warmup, mbps, mode, height);
    }

    internal static string[] Arguments(string file, int width, int height, bool tenBit) =>
        ["-nostdin", "-v", "error", "-xerror", "-ss", "60", "-t", "60", "-i", file, "-map", "0:v:0",
         "-an", "-vf", $"fps={Fps}", "-f", "rawvideo", "-pix_fmt", tenBit ? "p010le" : "nv12",
         "-s", $"{width}x{height}", "-"];

    internal static bool ReadFrame(Stream stream, byte[] frame)
    {
        int n = stream.ReadAtLeast(frame, frame.Length, throwOnEndOfStream: false);
        if (n != 0 && n != frame.Length) throw new EndOfStreamException($"Неполный кадр ffmpeg ({n}/{frame.Length}).");
        return n > 0;
    }

    internal static void Validate(int exitCode, int frames, long encodedBytes)
    {
        if (exitCode != 0) throw new InvalidDataException($"ffmpeg завершился с кодом {exitCode}.");
        if (frames != ExpectedFrames)
            throw new InvalidDataException($"ffmpeg выдал {frames}/{ExpectedFrames} кадров. Нужен клип длительностью от 120 с.");
        if (encodedBytes <= 0) throw new InvalidDataException("Кодировщик не вернул данные для кадров из файла.");
    }
}
