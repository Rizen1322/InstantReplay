using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Aura.Controls;

public enum SnowEdge { None, Left, Right, Both }

/// <summary>Снег рисуется вместе с рамкой, не меняет размеры и следует за анимацией нажатия.</summary>
public sealed class SnowButtonBorder : Border
{
    private static readonly Geometry LeftCap = FrozenCap(
        "M0,6.5 L0,0 L62,0 C55,0 50,2.2 42,2.8 C34,3.4 26,1.8 18,3.6 C10,5.2 4,4.8 0,6.5 Z");
    private static readonly Geometry RightCap = FrozenCap(
        "M-46,0 L0,0 L0,6 C-5,4.6 -11,5 -19,3.4 C-27,1.8 -34,3 -41,1.2 C-44,0.4 -46,0 -46,0 Z");
    private static readonly SolidColorBrush SnowBrush = new(Color.FromArgb(240, 242, 248, 255));

    static SnowButtonBorder() => SnowBrush.Freeze();

    public static readonly DependencyProperty SnowProperty = DependencyProperty.RegisterAttached(
        nameof(Snow), typeof(SnowEdge), typeof(SnowButtonBorder),
        new FrameworkPropertyMetadata(SnowEdge.None, FrameworkPropertyMetadataOptions.AffectsRender));

    public static SnowEdge GetSnow(DependencyObject target) => (SnowEdge)target.GetValue(SnowProperty);
    public static void SetSnow(DependencyObject target, SnowEdge value) => target.SetValue(SnowProperty, value);

    public SnowEdge Snow
    {
        get => GetSnow(this);
        set => SetSnow(this, value);
    }

    private static Geometry FrozenCap(string data)
    {
        var shape = Geometry.Parse(data);
        shape.Freeze();
        return shape;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (Snow == SnowEdge.None || !SnowOverlay.GetSnowEnabled(this)) return;
        var size = RenderSize;
        if (size.Width <= 0 || size.Height <= 0) return;

        // ClipToBounds в WPF обрезает по прямоугольнику, без радиуса углов.
        double radius = CornerRadius.TopLeft;
        dc.PushClip(new RectangleGeometry(new Rect(size), radius, radius));
        double scaleX = Math.Min(1, size.Width / (Snow == SnowEdge.Both ? 108 : 62));
        double scaleY = Math.Min(1, size.Height / 38);
        if (Snow is SnowEdge.Both or SnowEdge.Left)
        {
            dc.PushTransform(new ScaleTransform(Snow == SnowEdge.Left ? scaleX * 0.71 : scaleX, scaleY));
            dc.DrawGeometry(SnowBrush, null, LeftCap);
            dc.Pop();
        }
        if (Snow is SnowEdge.Both or SnowEdge.Right)
        {
            dc.PushTransform(new MatrixTransform(scaleX, 0, 0, scaleY, size.Width, 0));
            dc.DrawGeometry(SnowBrush, null, RightCap);
            dc.Pop();
        }
        dc.Pop();
    }
}
