using System.Text.Json;
using System.Windows;
using Aura.PluginSdk;

namespace Aura.Core.Plugins;

// X и Y задают долю свободного места. Край или центр сохраняется и при смене формата кадра.
internal sealed record OverlayPlacement(double X, double Y, double Scale)
{
    internal const double MinScale = 0.1, MaxScale = 8;

    internal static OverlayPlacement? Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var saved = JsonSerializer.Deserialize<OverlayPlacement>(File.ReadAllText(path));
            return saved is { X: >= 0 and <= 1, Y: >= 0 and <= 1, Scale: >= MinScale and <= MaxScale } ? saved : null;
        }
        catch (Exception ex) { Logging.Log.Warn("Plugins", ex.Message); return null; }
    }

    internal static Rect Bounds(OverlayImage image, double width, double height, OverlayPlacement? placement)
    {
        double margin = placement == null ? image.Margin : 0;
        double scale = Math.Min((placement?.Scale ?? 1) * height / 1080,
            Math.Min(width / (image.Width + 2 * margin), height / (image.Height + 2 * margin)));
        double w = image.Width * scale, h = image.Height * scale;
        if (placement != null)
            return new Rect((width - w) * placement.X, (height - h) * placement.Y, w, h);
        double inset = margin * scale;
        return new Rect(image.Corner is Corner.TopRight or Corner.BottomRight ? width - inset - w : inset,
            image.Corner is Corner.BottomLeft or Corner.BottomRight ? height - inset - h : inset, w, h);
    }

    internal static OverlayPlacement FromRect(Rect rect, double width, double height, double scale) => new(
        width > rect.Width ? Math.Clamp(rect.X / (width - rect.Width), 0, 1) : 0.5,
        height > rect.Height ? Math.Clamp(rect.Y / (height - rect.Height), 0, 1) : 0.5,
        Math.Clamp(scale, MinScale, MaxScale));
}
