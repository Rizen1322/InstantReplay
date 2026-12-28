using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Threading;
using Aura.PluginSdk;

public sealed class ReplayWidget : IAuraPlugin
{
    private bool English => _aura.Language == "en";
    public string Name => English ? "Recording timer" : "Таймер записи";
    public string Description => English ? "Displays the recording time or available replay duration." : "Показывает время записи или длину доступного повтора.";
    private IAuraContext _aura = null!;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private string? _previous;

    public void Start(IAuraContext aura)
    {
        _aura = aura;
        Update();
        _timer.Tick += Tick;
        _timer.Start();
    }

    private void Tick(object? sender, EventArgs e) => Update();

    private void Update()
    {
        var s = _aura.Status;
        string label = English ? (s.Recording ? "RECORDING" : s.ReplayActive ? "BUFFERED" : "REPLAY OFF")
            : s.Recording ? "ЗАПИСЬ" : s.ReplayActive ? "В БУФЕРЕ" : "ПОВТОР ВЫКЛЮЧЕН";
        string time = (s.RecordingTime ?? s.Buffered).ToString(@"hh\:mm\:ss");
        if (_previous == label + time) return;
        _previous = label + time;
        var accent = s.Recording ? Color.FromRgb(255, 109, 124) : Color.FromRgb(74, 233, 183);
        _aura.SetOverlay(PluginUi.Badge(label, time, accent), Corner.TopRight);
    }

    private Button? _save;
    private string Caption => English ? "Save last 30 seconds" : "Сохранить последние 30 секунд";

    public FrameworkElement CreatePanel() =>
        _save = PluginUi.Button(Caption, () => _aura.SaveReplay(30));

    public void OnEvent(AuraEvent message)
    {
        if (message is not { Kind: EventKind.SettingsChanged, Detail: "language" }) return;
        if (_save != null) _save.Content = Caption;
        Update();
    }

    public void Dispose()
    {
        _timer.Stop();
        _timer.Tick -= Tick;
    }
}
