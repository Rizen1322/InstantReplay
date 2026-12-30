using System.Windows;
using System.Windows.Media.Imaging;

namespace Aura.PluginSdk;

/// <summary>Один открытый класс с конструктором без параметров на DLL. Вызовы идут в UI-потоке.</summary>
public interface IAuraPlugin : IDisposable
{
    string Name { get; }
    string Description => "";
    void Start(IAuraContext aura);
    void OnEvent(AuraEvent message) { }
    FrameworkElement? CreatePanel() => null;
}

public enum EventKind
{
    EngineState, RecordingStarted, RecordingStopped, ReplaySaved, RecordingSaved, RecordingPartSaved,
    ScreenshotSaved, VideoExported, Compressed, GifSaved, SettingsChanged, Hotkey, Warning, SaveFailed
}

public sealed record AuraEvent(EventKind Kind, string? Path = null, int? Seconds = null, string? Detail = null);
public sealed record AuraStatus(string EngineState, bool ReplayActive, bool Recording, TimeSpan? RecordingTime,
    TimeSpan Buffered, int Fps, int Width, int Height, float GameLevel, float MicLevel, string RecordingsDirectory);

public enum Corner { TopLeft, TopRight, BottomLeft, BottomRight }

/// <summary>Вызывать в UI-потоке. Для возврата из фоновой задачи используйте Application.Current.Dispatcher.</summary>
public interface IAuraContext
{
    string DataDirectory { get; }
    CancellationToken Stopping { get; }
    bool IsCapturing { get; }
    /// <summary>Превью, редактор положения или оверлей поверх игры видны на экране.</summary>
    bool IsPreviewVisible => false;
    /// <summary>Текущий язык Aura, "ru" или "en".</summary>
    string Language => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
    AuraStatus Status { get; }
    void Notify(string title, string? detail = null);
    void Log(string message);
    void SaveReplay(int? seconds = null);
    void ToggleReplay();
    void StartRecording();
    void StopRecording();
    Task ScreenshotAsync(bool region = false);
    void Compress(string path);
    void SetMicrophone(bool enabled);
    void SetVideo(int fps, int bitrateMbps);
    void AddCommand(string title, Action run);
    void AddCommand(string ru, string en, Action run) => AddCommand(Language == "en" ? en : ru, run);
    /// <summary>Глобальное сочетание с Ctrl, Alt или Win. Возвращает false при конфликте.</summary>
    bool TryAddHotkey(string combo, Action run);
    void AddClipCommand(string title, Action<string> run);
    void AddClipCommand(string ru, string en, Action<string> run) => AddClipCommand(Language == "en" ? en : ru, run);
    /// <summary>До 4096×4096, максимум 4 Мп. По одному слою на плагин. null убирает слой.</summary>
    void SetOverlay(BitmapSource? image, Corner corner = Corner.BottomLeft, int margin = 24);
}

/// <summary>Дополнительная возможность для часто меняющихся оверлеев.</summary>
public interface ILiveOverlayContext
{
    /// <summary>
    /// Регистрация из UI. После неё Aura вызывает update на отдельном STA-потоке
    /// только во время захвата или показа. Возвращайте null без изменений либо
    /// Pbgra32 того же размера. Не обращайтесь к UI и IAuraContext из update.
    /// При замене слоя уже начатый вызов может завершиться на старом буфере.
    /// </summary>
    void SetLiveOverlay(BitmapSource initial, Func<BitmapSource?> update, Corner corner, int margin);
}
