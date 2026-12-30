using Aura.Core.Plugins;
using Vortice.D3DCompiler;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Aura.Core.Capture;

// Выполняется под замком устройства. Здесь только готовые пиксели, без вызова кода плагина.
internal sealed class PluginCompositor(ID3D11Device device, ID3D11DeviceContext context) : IDisposable
{
    private const string Shader = """
        struct Vertex { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
        Vertex Vs(uint id : SV_VertexID) {
            Vertex v;
            v.uv = float2(id & 1, id >> 1);
            v.pos = float4(v.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return v;
        }
        Texture2D image : register(t0);
        SamplerState smp : register(s0);
        float4 Ps(Vertex v) : SV_Target { return image.Sample(smp, v.uv); }
        """;

    private sealed class Sprite : IDisposable
    {
        public OverlayImage? Image;
        public ID3D11Texture2D? Texture;
        public ID3D11ShaderResourceView? View;
        public void Dispose() { View?.Dispose(); Texture?.Dispose(); }
    }

    private readonly List<Sprite> _sprites = [];
    private ID3D11Texture2D? _frame;
    internal nint FramePointer => _frame?.NativePointer ?? 0;
    private ID3D11RenderTargetView? _target;
    private ID3D11VertexShader? _vs;
    private ID3D11PixelShader? _ps;
    private ID3D11SamplerState? _sampler;
    private ID3D11BlendState? _blend;
    private bool _failed;
    private int _width, _height;

    private void Initialize(Texture2DDescription desc)
    {
        _width = (int)desc.Width;
        _height = (int)desc.Height;
        desc.BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource;
        desc.MiscFlags = ResourceOptionFlags.None;
        _frame = Diagnostics.GpuResourceLedger.Track(device.CreateTexture2D(desc), "оверлеи плагинов");
        _target = device.CreateRenderTargetView(_frame);
        _vs = device.CreateVertexShader(Compiler.Compile(Shader, "Vs", "plugin.hlsl", "vs_4_0").Span);
        _ps = device.CreatePixelShader(Compiler.Compile(Shader, "Ps", "plugin.hlsl", "ps_4_0").Span);
        _sampler = device.CreateSamplerState(SamplerDescription.LinearClamp);
        _blend = device.CreateBlendState(BlendDescription.AlphaBlend);
    }

    private unsafe void Upload(Sprite sprite, OverlayImage layer)
    {
        // A live layer can update pixels without replacing the UI layout.
        if (sprite.Image?.Buffer == layer.Buffer && sprite.Image.Version == layer.Buffer.Version) return;
        if (sprite.Image?.Width != layer.Width || sprite.Image.Height != layer.Height)
        {
            sprite.Dispose();
            sprite.Texture = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)layer.Width, Height = (uint)layer.Height, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource
            });
            sprite.View = device.CreateShaderResourceView(sprite.Texture);
        }
        // Если входная очередь уже пропустила несколько состояний клавиш,
        // загружаем сразу последнее. Размер буфера закреплён за одним слоем.
        using var lease = layer.Buffer.ReadLatest();
        fixed (byte* p = lease.Pixels)
            context.UpdateSubresource(sprite.Texture!, 0, null, (nint)p, (uint)layer.Width * 4, 0);
        sprite.Image = lease.Version == layer.Version ? layer : layer with { Version = lease.Version };
    }

    public ID3D11Texture2D Composite(ID3D11Texture2D input, OverlayImage[] layers)
    {
        if (_failed) return input;
        try
        {
            while (_sprites.Count > layers.Length)
            {
                _sprites[^1].Dispose();
                _sprites.RemoveAt(_sprites.Count - 1);
            }
            if (layers.Length == 0) return input;
            if (_frame == null) Initialize(input.Description);
            // Оригинал принадлежит брокеру, его ещё могут читать скриншоты и предпросмотр.
            context.CopyResource(_frame!, input);
            context.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleStrip);
            context.IASetInputLayout(null);
            context.VSSetShader(_vs);
            context.PSSetShader(_ps);
            context.PSSetSampler(0, _sampler);
            context.RSSetState(null);
            context.OMSetDepthStencilState(null);
            context.OMSetBlendState(_blend);
            context.OMSetRenderTargets(_target!);
            for (int i = 0; i < layers.Length; i++)
            {
                var layer = layers[i];
                if (i == _sprites.Count) _sprites.Add(new());
                Upload(_sprites[i], layer);
                var rect = OverlayPlacement.Bounds(layer, _width, _height, layer.Placement);
                context.RSSetViewport((float)rect.X, (float)rect.Y, (float)rect.Width, (float)rect.Height);
                context.PSSetShaderResource(0, _sprites[i].View!);
                context.Draw(4, 0);
            }
            return _frame!;
        }
        catch (Exception ex)
        {
            _failed = true;
            Logging.Log.Warn("Plugins", $"Оверлеи недоступны: {ex.Message}");
            return input;
        }
        finally
        {
            if (layers.Length != 0)
            {
                context.PSSetShaderResource(0, null!);
                context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
                context.OMSetBlendState(null);
            }
        }
    }

    public void Dispose()
    {
        foreach (var sprite in _sprites) sprite.Dispose();
        _blend?.Dispose();
        _sampler?.Dispose();
        _ps?.Dispose();
        _vs?.Dispose();
        _target?.Dispose();
        _frame?.Dispose();
    }
}
