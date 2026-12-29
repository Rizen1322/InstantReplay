using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Aura.Controls;
using Aura.Core.Settings;

internal static partial class Program
{
    // Отрисовка идёт в память. Не вызываем Show, не запускаем движок и не читаем экран.
    private static void TestWinterTheme()
    {
        var shell = new Aura.MainWindow();
        var toggle = (ToggleButton)shell.FindName("SnowToggle");
        var snow = (SnowOverlay)shell.FindName("SnowLayer");
        var brand = (StackPanel)shell.FindName("Brand");
        Check(!shell.IsVisible && brand.Children.Count == 2 && Grid.GetRow(snow) == 1,
            "The brand or header is decorated");
        Check(!snow.IsHitTestVisible && !snow.Focusable, "Snow can steal input");
        foreach (bool enabled in new[] { true, false, true })
        {
            toggle.IsChecked = enabled;
            toggle.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
            Check(SnowOverlay.GetSnowEnabled(snow) == enabled, "The title toggle did not reach the snow layer");
        }
        var toolbar = (Border)shell.FindName("Toolbar");
        var actions = (StackPanel)shell.FindName("ToolActions");
        actions.Children.Add(new Button { Width = 152 });
        var system = (StackPanel)toggle.Parent;
        foreach (double width in new[] { 280.0, 560.0, 1180.0, 560.0, 280.0 })
        {
            toolbar.Measure(new Size(width, 44));
            toolbar.Arrange(new Rect(0, 0, width, 44));
            toolbar.UpdateLayout();
            var right = system.TranslatePoint(new Point(system.ActualWidth, 0), toolbar);
            Check(right.X <= width + 1 && right.X > width - 2, $"Window controls at {right.X} for width {width}");
        }
        var settings = JsonSerializer.Deserialize<AppSettings>("{}")!;
        Check(settings.SnowEnabled, "An old profile lost the default theme");
        settings.SnowEnabled = false;
        Check(!JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!.SnowEnabled,
            "Snow preference did not persist");

        var layer = new SnowOverlay { Width = 480, Height = 260 };
        SnowOverlay.SetSnowEnabled(layer, true);
        byte[] dark = RenderOffscreen(layer);
        layer.CanvasColor = Colors.White;
        byte[] light = RenderOffscreen(layer);
        Check(dark.Any(b => b != 0) && light.Any(b => b != 0) && !dark.SequenceEqual(light),
            $"No visible snow or no palette change, nonzero channels {dark.Count(b => b != 0)} / {light.Count(b => b != 0)}");
        SnowOverlay.SetSnowEnabled(layer, false);
        Check(RenderOffscreen(layer).All(b => b == 0), "Disabling snow left visible particles");

        foreach (int width in new[] { 70, 180 })
        foreach (var edge in new[] { SnowEdge.Both, SnowEdge.Left, SnowEdge.Right, SnowEdge.None })
        {
            var button = new Button
            {
                Width = width, Height = 40, Background = Brushes.Black, BorderBrush = Brushes.Transparent,
                Style = (Style)Application.Current.FindResource(edge == SnowEdge.Both ? "BtnPri" : "Btn")
            };
            if (edge != SnowEdge.Both) SnowButtonBorder.SetSnow(button, edge);
            var baseline = RenderOffscreen(button);
            SnowOverlay.SetSnowEnabled(button, true);
            var result = RenderOffscreen(button);
            bool Bright(int x, int y) => result[4 * (y * width + x)] > 128;
            Check(!Bright(0, 0) && !Bright(width - 1, 0), "Snow escaped rounded corners");
            Check(Bright(12, 1) == (edge is SnowEdge.Both or SnowEdge.Left), "Wrong left cap on " + edge);
            Check(Bright(width - 13, 1) == (edge is SnowEdge.Both or SnowEdge.Right), "Wrong right cap on " + edge);
            Check(result.AsSpan(width * 4 * 7).SequenceEqual(baseline.AsSpan(width * 4 * 7)), "Cap covers content");
            SnowOverlay.SetSnowEnabled(button, false);
            Check(RenderOffscreen(button).SequenceEqual(baseline), "Disabling snow should restore the original button");
        }
        Console.WriteLine("PASS: snow toggle, persistence, brand, three header widths, input, two palettes and eight rounded button variants offscreen");
    }

    private static byte[] RenderOffscreen(FrameworkElement element)
    {
        int width = (int)element.Width, height = (int)element.Height;
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        return pixels;
    }
}
