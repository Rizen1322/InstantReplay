using System.Windows.Media;
using System.Windows.Media.Imaging;
using Aura.Core.Capture;
using Aura.Core.Engine;
using Aura.Core.Logging;

namespace Aura.Views;

/// <summary>Миниатюры из работающего конвейера. На CPU переходит только уменьшенная текстура.</summary>
public static class LivePreview
{
    private static long _lastWarning;

    public static async Task<BitmapSource?> GrabAsync(int maxWidth) =>
        (await GrabFrameAsync(maxWidth, forReplay: false).ConfigureAwait(false))?.Image;

    internal static Task<ReplayFilmstrip.Frame?> GrabFrameAsync(int maxWidth, bool forReplay) => Task.Run(() =>
    {
        var engine = Services.Engine;
        if (engine.State is EngineState.Stopped or EngineState.CaptureBlocked ||
            forReplay && !engine.ReplayBufferAvailable) return null;
        try
        {
            ReplayFilmstrip.Frame? result = null;
            engine.TryUseLiveFrame((device, context, texture) =>
            {
                var stamp = engine.ReplayTimeline;
                if (forReplay && (stamp.LatestDts == long.MinValue || stamp.DurationTicks <= 0)) return;
                var image = PreviewReadback.Read(device, context, texture, maxWidth, static (pixels, w, h) =>
                {
                    var bitmap = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, pixels, w * 4);
                    bitmap.Freeze();
                    return bitmap;
                });
                result = new(stamp.Generation, stamp.LatestDts, image);
            }, allowStale: !forReplay);
            return result;
        }
        catch (Exception ex)
        {
            long now = Environment.TickCount64, previous = Volatile.Read(ref _lastWarning);
            if ((previous == 0 || now - previous >= 60_000) &&
                Interlocked.CompareExchange(ref _lastWarning, now, previous) == previous)
                Log.Warn("Preview", "Не получена миниатюра кадра: " + ex.Message);
            return null;
        }
    });
}

/// <summary>Лента хранит метку кодированного буфера, а не время системных часов.</summary>
public static class ReplayFilmstrip
{
    public const int IntervalSeconds = 15;
    public sealed record Frame(long Generation, long Dts, BitmapSource Image);
    private static readonly object Sync = new();
    private static readonly List<Frame> Frames = [];
    private static System.Threading.Timer? _timer;
    private static int _busy;

    public static event Action? Changed;

    public static void Start()
    {
        if (_timer is not null) return;
        _timer = new System.Threading.Timer(_ => Tick(), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(IntervalSeconds));
        Services.Engine.StateChanged += OnStateChanged;
        if (System.Windows.Application.Current is { } app) app.Exit += (_, _) =>
        {
            _timer?.Dispose();
            _timer = null;
            Services.Engine.StateChanged -= OnStateChanged;
            lock (Sync) Frames.Clear();
        };
    }

    private static void OnStateChanged(EngineState state)
    {
        if (state != EngineState.Stopped) return;
        lock (Sync) Frames.Clear();
        Changed?.Invoke();
    }

    private static bool Contains(Frame frame, (long Generation, long LatestDts, long DurationTicks) window) =>
        window.LatestDts != long.MinValue && window.DurationTicks > 0 && frame.Generation == window.Generation &&
        frame.Dts <= window.LatestDts && frame.Dts >= window.LatestDts - window.DurationTicks;

    public static List<Frame> Snapshot()
    {
        var window = Services.Engine.ReplayTimeline;
        lock (Sync) return Frames.Where(frame => Contains(frame, window)).ToList();
    }

    internal static Frame?[] Slots((long Generation, long LatestDts, long DurationTicks) window)
    {
        lock (Sync) return SelectFrames(Frames, window);
    }

    internal static Frame?[] SelectFrames(IReadOnlyList<Frame> frames,
        (long Generation, long LatestDts, long DurationTicks) window)
    {
        if (window.DurationTicks <= 0 || window.LatestDts == long.MinValue || frames.Count == 0) return [];
        int count = Math.Clamp((int)Math.Ceiling(window.DurationTicks / (double)TimeSpan.TicksPerSecond / IntervalSeconds), 1, 8);
        var chosen = new Frame?[count];
        long first = window.LatestDts - window.DurationTicks;
        foreach (var frame in frames)
        {
            if (!Contains(frame, window)) continue;
            int slot = Math.Min(count - 1, (int)((frame.Dts - first) * (double)count / window.DurationTicks));
            double target = count == 1 ? window.LatestDts : first + window.DurationTicks * (double)slot / (count - 1);
            if (chosen[slot] is not { } other || Math.Abs(frame.Dts - target) < Math.Abs(other.Dts - target))
                chosen[slot] = frame;
        }
        // Пустая ячейка обозначает интервал без кадра. Занятую полосу не растягиваем на всё время.
        return chosen;
    }

    internal static int SelectionSeconds(long durationTicks, double start) =>
        (int)Math.Round(Math.Max(0, durationTicks) / (double)TimeSpan.TicksPerSecond * (1 - Math.Clamp(start, 0, 1)));

    internal static bool ShouldCapture(bool available, bool active, long durationTicks) =>
        available && active && durationTicks > 0;

    private static async void Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            var engine = Services.Engine;
            if (!ShouldCapture(engine.ReplayBufferAvailable, engine.ReplayActive, engine.ReplayTimeline.DurationTicks)) return;
            var frame = await LivePreview.GrabFrameAsync(PreviewReadback.FilmstripWidth, forReplay: true).ConfigureAwait(false);
            var window = engine.ReplayTimeline;
            if (!engine.ReplayBufferAvailable || frame is null || !Contains(frame, window)) return;
            lock (Sync)
            {
                Frames.RemoveAll(f => !Contains(f, window));
                if (Frames.Count > 0 && Frames[^1].Dts >= frame.Dts) return;
                Frames.Add(frame);
            }
            Changed?.Invoke();
        }
        catch (Exception ex) { Log.Warn("Preview", "Лента повтора: " + ex.Message); }
        finally { Volatile.Write(ref _busy, 0); }
    }
}
