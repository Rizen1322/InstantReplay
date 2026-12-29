using System.Diagnostics;
using Aura.Core.Diagnostics;
using Vortice.Direct3D11;

namespace Aura.Core.Capture;

/// <summary>Уменьшение на GPU и два малых переиспользуемых буфера для обзора и ленты.</summary>
internal static class PreviewReadback
{
    internal const int FilmstripWidth = 240;
    internal const int OverviewWidth = 960;
    private static readonly object Sync = new();
    private static Slot? _small, _large;
    private static long _generation;

    internal static (int Width, int Height) SizeFor(int width, int height, int limit)
    {
        if (width <= 0 || height <= 0 || limit < 2) throw new ArgumentOutOfRangeException(nameof(limit));
        double scale = Math.Min(1, (double)limit / Math.Max(width, height));
        int Even(int side) => Math.Max(2, Math.Min(limit, (int)Math.Ceiling(side * scale / 2) * 2) & ~1);
        return (Even(width), Even(height));
    }

    // consume копирует данные синхронно: массив снова доступен для записи после возврата.
    internal static T Read<T>(ID3D11Device device, ID3D11DeviceContext context, ID3D11Texture2D source,
        int limit, Func<byte[], int, int, T> consume)
    {
        var desc = source.Description;
        var (width, height) = SizeFor((int)desc.Width, (int)desc.Height, Math.Min(limit, OverviewWidth));
        Slot? slot;
        long generation;
        ref Slot? cached = ref (limit <= FilmstripWidth ? ref _small : ref _large);
        lock (Sync)
        {
            generation = _generation;
            slot = cached;
            cached = null;
        }
        try
        {
            if (slot is null || !slot.Matches(device, context, width, height))
            {
                slot?.Dispose();
                slot = null;
                slot = new Slot(device, context, desc, width, height);
            }
            // Драйвер может зависнуть. Остановка движка не должна ждать его под замком кэша.
            slot.Copy(source);
            var result = consume(slot.Pixels, width, height);
            lock (Sync)
            {
                if (_generation == generation && cached is null)
                {
                    cached = slot;
                    slot = null;
                }
            }
            return result;
        }
        finally { slot?.Dispose(); }
    }

    public static void Release()
    {
        Slot? small, large;
        lock (Sync)
        {
            ++_generation;
            small = _small;
            large = _large;
            _small = _large = null;
        }
        small?.Dispose();
        large?.Dispose();
    }

    private sealed class Slot : IDisposable
    {
        private readonly ID3D11Device _device;
        private readonly ID3D11DeviceContext _context;
        private readonly WindowFrameNormalizer _scaler;
        private readonly ID3D11Texture2D _scaled, _staging;
        private readonly int _width, _height;
        public byte[] Pixels { get; }

        internal Slot(ID3D11Device device, ID3D11DeviceContext context, Texture2DDescription desc, int width, int height)
        {
            _device = device;
            _context = context;
            _width = width;
            _height = height;
            Pixels = new byte[checked(width * height * 4)];
            desc.Width = (uint)width;
            desc.Height = (uint)height;
            desc.BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource;
            desc.MiscFlags = ResourceOptionFlags.None;
            _scaler = new WindowFrameNormalizer(device, context, width, height);
            try
            {
                _scaled = GpuResourceLedger.Track(device.CreateTexture2D(desc), "миниатюра на GPU");
                desc.Usage = ResourceUsage.Staging;
                desc.BindFlags = BindFlags.None;
                desc.CPUAccessFlags = CpuAccessFlags.Read;
                _staging = GpuResourceLedger.Track(device.CreateTexture2D(desc), "чтение миниатюры");
            }
            catch
            {
                _scaled?.Dispose();
                _scaler.Dispose();
                throw;
            }
        }

        public bool Matches(ID3D11Device device, ID3D11DeviceContext context, int width, int height) =>
            ReferenceEquals(device, _device) && ReferenceEquals(context, _context) && _width == width && _height == height;

        public unsafe void Copy(ID3D11Texture2D source)
        {
            lock (_device)
            {
                _scaler.Normalize(source, _scaled);
                _context.CopyResource(_staging, _scaled);
                _context.Flush();
            }
            // При занятом GPU пропускаем одну миниатюру. Ожидание вне
            // блокировки устройства, без очереди штатных снимков экрана.
            long started = Stopwatch.GetTimestamp();
            MappedSubresource mapped;
            while (true)
            {
                lock (_device)
                {
                    var hr = _context.Map(_staging, 0, MapMode.Read, MapFlags.DoNotWait, out mapped);
                    if (hr.Success) break;
                    if (hr.Code != unchecked((int)0x887A000A)) hr.CheckError(); // DXGI_ERROR_WAS_STILL_DRAWING
                }
                if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 100)
                    throw new TimeoutException("Видеокарта занята, миниатюра пропущена.");
                Thread.Sleep(2);
            }
            try
            {
                int stride = _width * 4;
                byte* src = (byte*)mapped.DataPointer;
                for (int row = 0; row < _height; row++)
                    new ReadOnlySpan<byte>(src + row * mapped.RowPitch, stride).CopyTo(Pixels.AsSpan(row * stride));
            }
            finally { lock (_device) _context.Unmap(_staging, 0); }
        }

        public void Dispose()
        {
            _staging.Dispose();
            _scaled.Dispose();
            _scaler.Dispose();
        }
    }
}
