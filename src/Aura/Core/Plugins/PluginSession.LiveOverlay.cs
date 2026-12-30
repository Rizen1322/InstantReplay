using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Aura.PluginSdk;

namespace Aura.Core.Plugins;

internal sealed partial class PluginSession
{
    private sealed record LiveLayer(OverlayImage Image, Func<BitmapSource?> Update);
    private LiveLayer? _live;
    private Thread? _liveThread;
    private int _previewPending;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    public void SetLiveOverlay(BitmapSource initial, Func<BitmapSource?> update, Corner corner, int margin)
    {
        _dispatcher.VerifyAccess();
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(update);
        if (_stop.IsCancellationRequested) return;
        SetOverlay(initial, corner, margin);
        Volatile.Write(ref _live, new LiveLayer(Layer!, update));
        if (_liveThread != null) return;
        _liveThread = new Thread(PumpLiveOverlay) { IsBackground = true, Name = "Aura.Overlay." + Id };
        _liveThread.SetApartmentState(ApartmentState.STA);
        _liveThread.Start();
    }

    private void PumpLiveOverlay()
    {
        using var timer = new Interop.PreciseTimer();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var live = Volatile.Read(ref _live);
                if (live == null || !(_previewVisible || _editing || _screenVisible ||
                    Services.Engine is { } engine && (engine.IsRecordingToFile || engine.ReplayActive)))
                {
                    Thread.Sleep(20);
                    continue;
                }
                long started = Stopwatch.GetTimestamp();
                try
                {
                    if (live.Update() is { } next && ReferenceEquals(live, Volatile.Read(ref _live)))
                    {
                        var image = live.Image;
                        if (next.PixelWidth != image.Width || next.PixelHeight != image.Height ||
                            next.Format != PixelFormats.Pbgra32)
                            throw new InvalidOperationException("Unexpected live overlay size or format");
                        image.Buffer.Publish(bytes => next.CopyPixels(bytes, image.Width * 4, 0));
                        // Video consumes the buffer directly. Only the newest preview needs the UI.
                        if (Interlocked.Exchange(ref _previewPending, 1) == 0)
                            _dispatcher.InvokeAsync(RefreshLivePreview, DispatcherPriority.Render);
                    }
                }
                catch (Exception ex)
                {
                    _dispatcher.InvokeAsync(() =>
                    {
                        if (Layer?.Buffer == live.Image.Buffer) SetOverlay(null);
                    });
                    Interlocked.CompareExchange(ref _live, null, live);
                    Logging.Log.Error("Plugins", ex);
                }
                timer.Wait(4 * TimeSpan.TicksPerMillisecond - Stopwatch.GetElapsedTime(started).Ticks);
            }
        }
        finally { Dispatcher.FromThread(Thread.CurrentThread)?.InvokeShutdown(); }
    }

    private void RefreshLivePreview()
    {
        Interlocked.Exchange(ref _previewPending, 0);
        if (_stop.IsCancellationRequested || Volatile.Read(ref _live) is not { } live ||
            Layer?.Buffer != live.Image.Buffer) return;
        var image = live.Image;
        using var frame = image.Buffer.ReadLatest();
        bool first = Preview is not WriteableBitmap;
        if (Preview is not WriteableBitmap preview)
        {
            preview = new WriteableBitmap(image.Width, image.Height, 96, 96, PixelFormats.Pbgra32, null);
            Preview = preview;
        }
        preview.WritePixels(new Int32Rect(0, 0, image.Width, image.Height), frame.Pixels, image.Width * 4, 0);
        SyncScreen();
        if (first) PropertyChanged?.Invoke(this, new(nameof(Preview)));
    }

    private void StopLiveOverlay()
    {
        Interlocked.Exchange(ref _live, null);
        if (_liveThread?.Join(TimeSpan.FromSeconds(1)) == false)
            Logging.Log.Warn("Plugins", $"[{Id}] Live overlay worker did not stop in time");
    }
}
