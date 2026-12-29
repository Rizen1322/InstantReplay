namespace Aura.Core.Capture;

/// <summary>
/// Связанные объекты одного размера, например текстура и её представление.
/// Вызывающая сторона сериализует замену с использованием на устройстве.
/// </summary>
internal sealed class CaptureResourcePair<TSource, TDependent> : IDisposable
    where TSource : class, IDisposable
    where TDependent : class, IDisposable
{
    private readonly int _width, _height;
    public TSource Source { get; }
    public TDependent Dependent { get; }
    public bool Matches(int width, int height) => _width == width && _height == height;

    private CaptureResourcePair(int width, int height, Func<TSource> createSource,
                                Func<TSource, TDependent> createDependent)
    {
        _width = width;
        _height = height;
        Source = createSource();
        try { Dependent = createDependent(Source); }
        catch
        {
            Source.Dispose();
            throw;
        }
    }

    public static void Replace(ref CaptureResourcePair<TSource, TDependent>? current,
                               int width, int height, Func<TSource> createSource,
                               Func<TSource, TDependent> createDependent)
    {
        var next = new CaptureResourcePair<TSource, TDependent>(width, height, createSource, createDependent);
        var previous = current;
        current = next;
        previous?.Dispose();
    }

    public void Dispose()
    {
        try { Dependent.Dispose(); }
        finally { Source.Dispose(); }
    }
}
