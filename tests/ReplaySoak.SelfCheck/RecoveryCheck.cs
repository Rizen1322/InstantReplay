using System.Reflection;
using Aura.Core.Saving.Mp4;

internal static class RecoveryCheck
{
    // Только для синтетического входа verify.py, 60 с при 30 Гц без B-кадров.
    internal static void Run(string source)
    {
        var packets = File.ReadAllLines(source + ".csv").Select(row => row.Split(','))
            .Select(p => (Size: int.Parse(p[0]), Key: p[1].Contains('K'))).ToArray();
        var data = File.ReadAllBytes(source);
        if (packets.Length != 1800 || !packets[0].Key || packets.Sum(p => p.Size) != data.Length)
            throw new InvalidDataException("Expected 1800 H.264 packets.");
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 320, 180, [],
            data.AsSpan(0, packets[0].Size)) with { FrameRate = 30 };
        using var output = new FileStream(source + ".mp4", FileMode.CreateNew, FileAccess.ReadWrite);
        using var writer = new FragmentedMp4Writer(output, format, []);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        object pending = typeof(FragmentedMp4Writer).GetField("_videoPending", flags)!.GetValue(writer)!;
        var payload = (MemoryStream)pending.GetType().GetField("Data", flags)!.GetValue(pending)!;
        int offset = 0;
        long peak = 0;
        static long Ticks(int i) => i * TimeSpan.TicksPerSecond / 30;
        for (int i = 0; i < packets.Length; i++)
        {
            var packet = packets[i];
            writer.WriteVideo(data.AsSpan(offset, packet.Size), Ticks(i), Ticks(i), packet.Key);
            offset += packet.Size;
            peak = Math.Max(peak, payload.Length);
        }

        // Забираем только те байты, которые уже попали в поток перед Finish.
        string prefix = source + ".prefix.mp4";
        output.Position = 0;
        using (var copy = new FileStream(prefix, FileMode.CreateNew, FileAccess.Write)) output.CopyTo(copy);
        Console.WriteLine($"{Path.GetFileName(source)}: peak pending {peak} B, prefix {output.Position} B");
        writer.Finish(Ticks(packets.Length) - Ticks(packets.Length - 1));
        string part = source + ".interrupted.mp4.part";
        File.Copy(prefix, part);
        var recovered = Mp4Defragment.RecoverPart(part) ?? throw new Exception("No recoverable fragment.");
        File.Move(recovered, source + ".recovered.mp4");
    }
}
