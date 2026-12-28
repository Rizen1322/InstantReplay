using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Aura.PluginSdk;

/// <summary>Элементы панели используют текущую тему Aura. Оверлей рисуется отдельно.</summary>
public static class PluginUi
{
    public static TextBlock Text(string text, bool secondary = false)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        label.SetResourceReference(FrameworkElement.StyleProperty, secondary ? "RowSub" : "RowLabel");
        return label;
    }

    public static Button Button(string title, Action run, bool primary = false)
    {
        var button = new Button { Content = title, HorizontalAlignment = HorizontalAlignment.Left };
        button.SetResourceReference(FrameworkElement.StyleProperty, primary ? "BtnPri" : "Btn");
        button.Click += (_, _) => run();
        return button;
    }

    public static Border Card(params FrameworkElement[] rows)
    {
        var stack = new StackPanel();
        foreach (var row in rows)
            stack.Children.Add(new Border { Child = row, Margin = new Thickness(0, stack.Children.Count > 0 ? 10 : 0, 0, 0) });
        var card = new Border { Child = stack, Padding = new Thickness(14) };
        card.SetResourceReference(FrameworkElement.StyleProperty, "CardSoft");
        card.SetResourceReference(Border.BackgroundProperty, "Card2Brush");
        return card;
    }

    /// <summary>Прозрачный снимок отдельного WPF-элемента в масштабе 1080p.</summary>
    public static BitmapSource Render(FrameworkElement visual, int width, int height)
    {
        if (width is <= 0 or > 4096 || height is <= 0 or > 4096 || width * height > 4_194_304)
            throw new ArgumentOutOfRangeException(nameof(width));
        var size = new Size(width, height);
        visual.Measure(size);
        visual.Arrange(new Rect(size));
        visual.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>Готовая плашка с цветовым акцентом и двумя строками текста.</summary>
    public static BitmapSource Badge(string title, string value, Color? accent = null)
    {
        var color = accent ?? Color.FromRgb(84, 235, 153);
        var ink = new SolidColorBrush(color);
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var mark = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(36, color.R, color.G, color.B)),
            CornerRadius = new CornerRadius(14), Width = 48, Height = 48,
            Child = new Border { Width = 16, Height = 16, Background = ink, CornerRadius = new CornerRadius(8) }
        };
        row.Children.Add(mark);
        var lines = new StackPanel { Margin = new Thickness(14, 0, 0, 0), Width = 196, VerticalAlignment = VerticalAlignment.Center };
        lines.Children.Add(new TextBlock
        {
            Text = title, Foreground = ink, FontSize = 12, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap
        });
        lines.Children.Add(new TextBlock
        {
            Text = value, Foreground = Brushes.White, FontSize = 24, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap
        });
        row.Children.Add(lines);
        return Render(new Border
        {
            Child = row, Padding = new Thickness(16, 0, 16, 0), CornerRadius = new CornerRadius(20),
            Background = new LinearGradientBrush(Color.FromArgb(244, 30, 34, 43), Color.FromArgb(232, 10, 12, 17), 25),
            BorderBrush = new SolidColorBrush(Color.FromArgb(66, 255, 255, 255)), BorderThickness = new Thickness(1)
        }, 296, 82);
    }
}
