using System.Diagnostics;
using System.IO;
using System.Text;
using Aura.Core.Plugins;
using Aura.Core.Capture;
using Aura.Core.Interop;
using Vortice.Direct3D11;
using Vortice.DXGI;

internal static partial class Program
{
    private static void TestKeyframeInput(byte[] source, bool motion = false)
    {
        // Never poll the desktop. Replace the native declaration itself before loading.
        string code = Encoding.UTF8.GetString(source);
        int start = code.IndexOf("[DllImport(", StringComparison.Ordinal);
        int end = code.IndexOf("private sealed class Part", start, StringComparison.Ordinal);
        const string input = """
            private static int GetAsyncKeyState(int key) =>
                ((Func<int,bool>)AppContext.GetData("Aura.Test.Keyframe")!)(key) ? 0x8000 : 0;
            """;
        code = code[..start] + input + Environment.NewLine + code[end..];
        var package = PluginCompiler.Compile("TestKeyframe.cs", Encoding.UTF8.GetBytes(code), default);
        int pressed = 0;
        AppContext.SetData("Aura.Test.Keyframe", (Func<int,bool>)(key => key == Volatile.Read(ref pressed)));
        try
        {
            if (motion)
            {
                foreach (int fps in new[] { 60, 75, 120 }) TestKeyframeMotion(package, fps);
                return;
            }
            using var session = new PluginSession("TestKeyframe.cs", () => { }) { IsPreviewVisible = true };
            Directory.CreateDirectory(session.DataDirectory);
            File.WriteAllText(Path.Combine(session.DataDirectory, "keyframe.json"), """
                {"Keys":[87,65,83,68],"ShowMouse":false,"Hold":65,"Tilt":0,"Labels":false,
                 "Colors":["FFFFFF","000000","000000","000000","FFFFFF"]}
                """);
            session.Start(package);
            var layer = session.Layer!;
            var snapshot = new OverlaySnapshot([layer], 0);
            long last = snapshot.ChangedAt;
            var points = new[] { (83,29), (29,83), (83,83), (137,83) };
            void Expect(int index)
            {
                Check(SpinWait.SpinUntil(() => snapshot.ChangedAt > last, 2000), "No Keyframe update");
                last = snapshot.ChangedAt;
                using var frame = layer.Buffer.ReadLatest();
                for (int i = 0; i < points.Length; i++)
                {
                    var (x, y) = points[i];
                    bool lit = frame.Pixels[(y * layer.Width + x) * 4] > 128;
                    Check(lit == (i == index), $"Keyframe: key {i}, expected {index}, version {frame.Version}");
                }
            }

            // Block UI dispatch for the entire sequence. Inspect the same pixels as the GPU.
            double maximum = 0;
            for (int i = 0; i < 50; i++)
            {
                long t = Stopwatch.GetTimestamp();
                Volatile.Write(ref pressed, "WASD"[i % 4]);
                Expect(i % 4);
                double latency = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                if (i > 0) maximum = Math.Max(maximum, latency);
                Thread.Sleep(20);
                Volatile.Write(ref pressed, 0);
                Expect(-1);
                Check(Stopwatch.GetElapsedTime(t).TotalMilliseconds >= 60, "Minimum highlight ignored");
            }
            PumpUntil(() => session.Preview is System.Windows.Media.Imaging.WriteableBitmap);
            int[] displayed = new int[layer.Width * layer.Height];
            session.Preview!.CopyPixels(displayed, layer.Width * 4, 0);
            Check(points.All(p => (displayed[p.Item2 * layer.Width + p.Item1] & 255) == 0),
                "Preview replayed stale key presses after UI resumed");
            Console.WriteLine($"PASS: Keyframe 50 presses and releases with blocked UI, max {maximum:F1} ms after warmup");
        }
        finally { AppContext.SetData("Aura.Test.Keyframe", null); }
    }

    private static void TestKeyframeMotion(PluginPackage package, int fps)
    {
        using var session = new PluginSession("Motion.cs", () => { }) { IsPreviewVisible = true };
        Directory.CreateDirectory(session.DataDirectory);
        File.WriteAllText(Path.Combine(session.DataDirectory, "keyframe.json"), """
            {"Keys":[87,65,83,68],"Mouse":[1,2],"Hold":65,"Tilt":0,"Labels":false,
             "Colors":["FFFFFF","000000","000000","000000","FFFFFF"]}
            """);
        int[] codes = ['W','A','S','D',1,2];
        var points = new[] { (83,44), (29,98), (83,98), (137,98), (206,30), (251,30) };
        int[] presses = Enumerable.Range(0, 50).Select(i => 1 << (i % 4))
            .Concat([1|2, 4|8, 16, 32, 1|16, 4|32]).ToArray();
        long origin = long.MaxValue;
        double Elapsed() => Stopwatch.GetElapsedTime(Volatile.Read(ref origin)).TotalMilliseconds;
        AppContext.SetData("Aura.Test.Keyframe", (Func<int,bool>)(key =>
        {
            double ms = Elapsed();
            int i = (int)(ms / 100);
            return ms >= 0 && i < presses.Length && ms % 100 < 20 &&
                (presses[i] & (1 << Array.IndexOf(codes, key))) != 0;
        }));
        session.Start(package);
        var layer = session.Layer!;
        D3D11.D3D11CreateDevice(null, Vortice.Direct3D.DriverType.Warp,
            DeviceCreationFlags.BgraSupport, [Vortice.Direct3D.FeatureLevel.Level_11_0],
            out ID3D11Device device, out _, out ID3D11DeviceContext context).CheckError();
        using (device)
        using (context)
        using (var compositor = new PluginCompositor(device, context))
        using (var frame = device.CreateTexture2D(new Texture2DDescription
        {
            Width = 480, Height = 270, Format = Format.B8G8R8A8_UNorm,
            ArraySize = 1, MipLevels = 1, SampleDescription = new(1, 0), BindFlags = BindFlags.RenderTarget
        }))
        using (var target = device.CreateRenderTargetView(frame))
        using (var timer = new PreciseTimer())
        {
            context.ClearRenderTargetView(target, new Vortice.Mathematics.Color4(0, 0, 0, 1));
            OverlayImage[] layers = [layer with { Placement = new OverlayPlacement(0,0,4) }];
            int Observe()
            {
                var output = compositor.Composite(frame, layers);
                var pixels = ScreenshotService.ReadPixels(device, context, output).Bgra;
                int mask = 0;
                for (int i = 0; i < points.Length; i++)
                {
                    var (x,y) = points[i];
                    if (pixels[(y * 480 + x) * 4] > 128) mask |= 1 << i;
                }
                return mask;
            }
            Check(Observe() == 0, "Not idle at start");
            var sequence = new List<int>();
            Volatile.Write(ref origin, Stopwatch.GetTimestamp());
            for (int i = 0; i < (presses.Length + 1) * fps / 10; i++)
            {
                timer.Wait((long)((i * 1000.0 / fps - Elapsed()) * 10000));
                int mask = Observe();
                if (mask != sequence.LastOrDefault()) sequence.Add(mask);
            }
            ScreenshotService.ReleaseStaging();
            Check(sequence.SequenceEqual(presses.SelectMany(mask => new[] { mask, 0 })),
                "Unexpected overlay transitions: " + string.Join(",", sequence));
            Console.WriteLine($"PASS: {fps} fps WARP output, 50 fixed-rate 20 ms WASD taps, chords and mouse buttons");
        }
    }
}
