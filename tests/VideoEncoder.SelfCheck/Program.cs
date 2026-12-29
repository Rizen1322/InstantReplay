using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Aura.Core.Encoding;
using Aura.Core.Settings;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

static void Require(bool ok, string message) { if (!ok) throw new Exception(message); }
static long Ticks() => (long)(Stopwatch.GetTimestamp() * (10_000_000.0 / Stopwatch.Frequency));
static unsafe void Upload(ID3D11DeviceContext context, ID3D11Texture2D texture, byte[] bytes, int pitch)
{
    fixed (byte* data = bytes) context.UpdateSubresource(texture, 0, null, (IntPtr)data, (uint)pitch, 0);
}

// Без захвата рабочего стола и без аппаратного кодировщика.
if (args.Contains("--synthetic"))
{
    var temp = System.IO.Directory.CreateTempSubdirectory("Aura-Encoder-");
    try
    {
        Environment.SetEnvironmentVariable("AURA_DATA_DIR", temp.FullName);
        Environment.SetEnvironmentVariable("AURA_PULL_PACING", "1");
        if (!string.Equals(SettingsManager.Dir, temp.FullName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Synthetic tests require their own private data directory");
        CodecApiCheck.Run();
        MediaSetupCheck.Run(temp.FullName);
        RecoveryCheck.Run();
        PullFrameCheck.Run();
    }
    finally { temp.Delete(recursive: true); }
    return;
}

const int width = 640, height = 360, fps = 60;
var prepareProperty = typeof(VideoEncoder).GetProperty("PreparePullFrame", BindingFlags.Instance | BindingFlags.NonPublic)!;
string? previousBFrames = Environment.GetEnvironmentVariable("AURA_NVENC_BFRAMES");
MediaFactory.MFStartup();
try
{
    var supported = HardwareEncoders.ProbeSupport().Codecs;
    foreach (var (mft, bFrames) in new[] { (false, 0), (false, 1), (false, 2), (true, 0) })
    foreach (var codec in new[] { VideoCodec.H264, VideoCodec.HEVC, VideoCodec.AV1 })
    {
        Environment.SetEnvironmentVariable("AURA_NVENC_BFRAMES", bFrames.ToString());
        D3D11.D3D11CreateDevice(null, Vortice.Direct3D.DriverType.Hardware,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            [Vortice.Direct3D.FeatureLevel.Level_11_0],
            out ID3D11Device? device, out _, out ID3D11DeviceContext? context).CheckError();
        using (device)
        using (context)
        {
            using var multithread = device!.QueryInterface<ID3D11Multithread>();
            multithread.SetMultithreadProtected(true);
            VideoEncoder.DirectNvencDisabled = mft;
            var encoder = new VideoEncoder();
            ID3D11Texture2D? texture = null;
            var packets = new ConcurrentQueue<(long Pts, long Dts, int Length, bool Key)>();
            var failures = new ConcurrentQueue<string>();
            int prepared = 0;
            long origin = 0, lastPrepared = 0, waitMs = 0;
            string backend = "";
            bool tenBit = false;
            try
            {
                encoder.FrameEncoded += frame => packets.Enqueue((frame.PtsTicks, frame.Dts, frame.Length, frame.IsKeyframe));
                encoder.Failed += message => failures.Enqueue(message);
                try { encoder.Initialize(device, width, height, fps, 2_000_000, codec, preferTenBit: codec != VideoCodec.H264); }
                catch (NotSupportedException) when (codec == VideoCodec.AV1 && !supported.Contains(codec))
                {
                    Console.WriteLine($"SKIP: AV1, request={(mft ? "MFT" : "native")}: no available backend on this machine");
                    continue;
                }
                backend = encoder.EncoderName + $" remote={encoder.RemoteNvenc}";
                if (mft) Require(!encoder.DirectNvenc, "Request for MFT unexpectedly selected direct NVENC");
                else if (args.Contains("--require-nvenc"))
                {
                    bool host = Environment.GetEnvironmentVariable("AURA_NVENC_HOST") == "1";
                    Require(encoder.DirectNvenc && encoder.RemoteNvenc == host,
                        $"Requested NVENC (remote={host}), got {backend}");
                }
                tenBit = encoder.TenBit;
                int bpp = tenBit ? 2 : 1;
                texture = device.CreateTexture2D(new Texture2DDescription
                {
                    Width = width, Height = height, MipLevels = 1, ArraySize = 1,
                    Format = tenBit ? Format.P010 : Format.NV12,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource
                });
                var pixels = new byte[width * height * bpp * 3 / 2];
                if (tenBit) MemoryMarshal.Cast<byte, ushort>(pixels.AsSpan()).Fill(512 << 6);
                else pixels.AsSpan().Fill(128);
                origin = Ticks();
                prepareProperty.SetValue(encoder, (Action)(() =>
                {
                    int sequence = Interlocked.Increment(ref prepared);
                    if (tenBit) MemoryMarshal.Cast<byte, ushort>(pixels.AsSpan(0, width * height * 2)).Fill((ushort)((64 + sequence % 800) << 6));
                    else pixels.AsSpan(0, width * height).Fill((byte)(16 + sequence % 200));
                    Upload(context!, texture, pixels, width * bpp);
                    Interlocked.Exchange(ref lastPrepared, Ticks());
                    long distance = Interlocked.Read(ref lastPrepared) - origin;
                    long capture = origin + (distance * 144 / 10_000_000) * 10_000_000 / 144;
                    encoder.SubmitFrame(texture, capture, context!);
                }));
                await Task.Delay(3000);
                long stopTicks = Ticks();
                typeof(VideoEncoder).GetMethod("WaitForOutputThrough", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(encoder, [stopTicks]);
                waitMs = (Ticks() - stopTicks) / TimeSpan.TicksPerMillisecond;
                Require(packets.Any(p => p.Dts >= stopTicks), "Recording stop detached before delayed output reached its cutoff");
            }
            finally
            {
                prepareProperty.SetValue(encoder, null);
                encoder.Dispose();
                texture?.Dispose();
            }
            var result = packets.ToArray();
            Require((int)typeof(VideoEncoder).GetField("_inFlight", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(encoder)! == 0, "Encoder discarded output during drain");
            Require(failures.IsEmpty, "Encoder failed: " + string.Join("; ", failures));
            Require(result.Length >= 140, $"Too few frames: {result.Length}, {backend}");
            // Во время ожидания задержанных B-кадров пейсер продолжает выдавать слоты.
            // Проверяем частоту за реальное время работы, а также число фактически выданных
            // кадров. При Dispose допускается один уже начатый callback.
            long availableSlots = 1 + (Interlocked.Read(ref lastPrepared) - origin) * fps / TimeSpan.TicksPerSecond;
            Require(prepared <= availableSlots && prepared <= result.Length + 1,
                $"More conversions than output slots: {prepared}, slots={availableSlots}, encoded={result.Length}, " +
                $"waiting for delayed frames={waitMs} ms, backend={backend}");
            Require(result.All(p => p.Length > 0) && result.Any(p => p.Key), "Invalid or keyframe-free bitstream");
            Require(result.Zip(result.Skip(1), (a, b) => b.Dts > a.Dts).All(x => x), "Non-monotonic DTS");
            long[] presentation = result.Select(p => p.Pts).Order().ToArray();
            var gaps = presentation.Zip(presentation.Skip(1), (a, b) => (At: a, Gap: b - a))
                .Where(p => p.Gap is < 166666 or > 166667).ToArray();
            Require(gaps.Length == 0,
                $"Output is not a contiguous 60fps grid: {backend}, encoded={result.Length}, prepared={prepared}; " +
                $"submitted={encoder.FramesSubmitted}, duplicated={encoder.FramesDuplicated}, " +
                $"droppedReal={encoder.FramesDroppedRealQueue}, droppedQueue={encoder.FramesDroppedQueue}, " +
                $"discardedDuplicates={encoder.FramesDiscardedDuplicates}, skippedSlots={encoder.PullSkippedWindow}; " +
                string.Join(", ", gaps.Take(8).Select(p => $"{(p.At - presentation[0]) / 10_000_000.0:F3}s: {p.Gap}")));
            Console.WriteLine($"PASS: {codec} {(tenBit ? 10 : 8)}bit, request={(mft ? "MFT" : "native")}, B={bFrames}, backend={backend}, encoded={result.Length}, prepared={prepared}, cutoff wait={waitMs} ms, monotonic DTS, contiguous 60fps PTS including drain");
        }
    }
}
finally
{
    Environment.SetEnvironmentVariable("AURA_NVENC_BFRAMES", previousBFrames);
    MediaFactory.MFShutdown();
}
