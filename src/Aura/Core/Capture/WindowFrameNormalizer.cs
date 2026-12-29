using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Aura.Core.Capture;

/// <summary>GPU-масштабирование оконного BGRA-кадра в фиксированный чёрный холст.</summary>
internal sealed class WindowFrameNormalizer : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11VideoDevice _videoDevice;
    private readonly ID3D11VideoContext _videoContext;
    private readonly int _canvasWidth;
    private readonly int _canvasHeight;
    private CaptureResourcePair<ID3D11VideoProcessorEnumerator, ID3D11VideoProcessor>? _resources;
    private ID3D11VideoProcessorEnumerator? Enumerator => _resources?.Source;
    private ID3D11VideoProcessor? Processor => _resources?.Dependent;


    public WindowFrameNormalizer(
        ID3D11Device device,
        ID3D11DeviceContext context,
        int canvasWidth,
        int canvasHeight)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _context = context ?? throw new ArgumentNullException(nameof(context));
        if (canvasWidth <= 0) throw new ArgumentOutOfRangeException(nameof(canvasWidth));
        if (canvasHeight <= 0) throw new ArgumentOutOfRangeException(nameof(canvasHeight));
        _canvasWidth = canvasWidth;
        _canvasHeight = canvasHeight;
        _videoDevice = device.QueryInterface<ID3D11VideoDevice>();
        try { _videoContext = context.QueryInterface<ID3D11VideoContext>(); }
        catch
        {
            _videoDevice.Dispose();
            throw;
        }
    }

    public void Normalize(ID3D11Texture2D source, ID3D11Texture2D destination)
    {
        Texture2DDescription sourceDescription = source.Description;
        Texture2DDescription destinationDescription = destination.Description;
        int sourceWidth = checked((int)sourceDescription.Width);
        int sourceHeight = checked((int)sourceDescription.Height);
        if (destinationDescription.Width != (uint)_canvasWidth ||
            destinationDescription.Height != (uint)_canvasHeight)
        {
            throw new InvalidOperationException("Размер texture-назначения не совпадает с canvas");
        }

        if (sourceWidth == _canvasWidth && sourceHeight == _canvasHeight)
        {
            _context.CopyResource(destination, source);
            return;
        }

        EnsureProcessor(sourceWidth, sourceHeight);
        VideoRect fit = VideoOutputGeometry.Fit(
            sourceWidth, sourceHeight, _canvasWidth, _canvasHeight);

        using ID3D11RenderTargetView renderTarget = _device.CreateRenderTargetView(destination);
        _context.ClearRenderTargetView(renderTarget, new Color4(0, 0, 0, 1));

        using ID3D11VideoProcessorInputView input = _videoDevice.CreateVideoProcessorInputView(
            source,
            Enumerator!,
            new VideoProcessorInputViewDescription
            {
                FourCC = 0,
                ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 }
            });
        using ID3D11VideoProcessorOutputView output = _videoDevice.CreateVideoProcessorOutputView(
            destination,
            Enumerator!,
            new VideoProcessorOutputViewDescription
            {
                ViewDimension = VideoProcessorOutputViewDimension.Texture2D
            });

        _videoContext.VideoProcessorSetStreamSourceRect(
            Processor!,
            0,
            true,
            new RawRect(0, 0, sourceWidth, sourceHeight));
        _videoContext.VideoProcessorSetStreamDestRect(
            Processor!,
            0,
            true,
            new RawRect(fit.X, fit.Y, fit.X + fit.Width, fit.Y + fit.Height));

        var stream = new VideoProcessorStream { Enable = true, InputSurface = input };
        _videoContext.VideoProcessorBlt(Processor!, output, 0, 1, [stream]).CheckError();
    }


    private void EnsureProcessor(int sourceWidth, int sourceHeight)
    {
        if (_resources?.Matches(sourceWidth, sourceHeight) == true) return;


        var description = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational(60, 1),
            InputWidth = (uint)sourceWidth,
            InputHeight = (uint)sourceHeight,
            OutputFrameRate = new Rational(60, 1),
            OutputWidth = (uint)_canvasWidth,
            OutputHeight = (uint)_canvasHeight,
            Usage = VideoUsage.OptimalQuality
        };
        CaptureResourcePair<ID3D11VideoProcessorEnumerator, ID3D11VideoProcessor>.Replace(
            ref _resources, sourceWidth, sourceHeight,
            () => _videoDevice.CreateVideoProcessorEnumerator(description),
            enumerator => _videoDevice.CreateVideoProcessor(enumerator, 0));
        try { _videoContext.VideoProcessorSetStreamAutoProcessingMode(Processor!, 0, false); }
        catch (Exception ex)
        {
            Logging.Log.Warn("Capture", $"Драйвер не дал отключить автообработку окна {sourceWidth}x{sourceHeight}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _resources?.Dispose();

        _videoContext.Dispose();
        _videoDevice.Dispose();
    }
}
