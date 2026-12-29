using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Aura.Controls;
using Aura.Core.Audio;
using Aura.Core.Engine;
using Aura.Core.Logging;
using Aura.Core.Settings;

namespace Aura.Views;

/// <summary>
/// Настройки звука.
///
/// Источники, устройства и раскладка дорожек копятся до «Применить»: от них
/// зависит состав дорожек в файле, и конвейер пересобирается. Громкость,
/// шумодав и порог гейта применяются сразу: их подбирают на слух.
///
/// Выключенный источник прячет свои строки целиком. Серые неактивные строки
/// только отвлекали: настраивать выключенный микрофон незачем.
/// </summary>
public partial class AudioPage : PageBase
{
    private readonly DispatcherTimer _levels = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private bool _loading;
    private bool _dirty;
    private double _gameDb = LevelMeter.FloorDb, _micDb = LevelMeter.FloorDb;

    public override string Title => Loc.Text("Звук", "Audio");

    public override bool FillsWindow => true;

    public AudioPage()
    {
        InitializeComponent();
        AddTips(Aside, "audio");

        // Подписка ПОСЛЕ разбора разметки: присвоение Minimum само поднимает
        // ValueChanged, а обработчик читает поля, которых в тот момент ещё нет.
        Gate.ValueChanged += Gate_Changed;
        GameVolume.ValueChanged += Volume_Changed;
        MicVolume.ValueChanged += Volume_Changed;

        _levels.Tick += (_, _) => ShowLevels();
        SizeChanged += (_, _) =>
        {
            bool wide = ActualWidth >= 820;
            AsideCol.Width = new GridLength(wide ? 300 : 0);
            Aside.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        };
    }

    /// <summary>Неприменённые правки переживают уход в другой раздел.</summary>
    public override void OnShown()
    {
        if (!_dirty) LoadFromSettings();
        _levels.Start();
    }

    public override void OnLanguageChanged()
    {
        if (!_dirty)
        {
            if (IsPageActive) LoadFromSettings();
            return;
        }
        foreach (var devices in new[] { RenderDevice, CaptureDevice })
            if (devices.Items.Count > 0 && devices.Items[0] is ComboBoxItem item)
                item.Content = Loc.Text("Устройство по умолчанию", "Default device");
        if (MicChannel.Items.Count > 0) MicChannel.Items[0] = Loc.Text("Автоматически", "Automatic");
        FillProcesses(SelectedProcesses);
        UpdateDependents();
    }

    public override void ApplyPending()
    {
        if (CollectPending() is { } apply && Services.Settings.Update(apply, "audio").Succeeded)
            AcceptPending();
    }

    internal void AcceptPending() => SetDirty(false);

    public override void RevertPending() => LoadFromSettings();

    public override void OnHidden() => _levels.Stop();

    // ---------------- Загрузка и сохранение ----------------

    private void LoadFromSettings()
    {
        _loading = true;
        var s = Services.Settings.Current;
        GameAudio.IsChecked = s.CaptureGameAudio;
        MicAudio.IsChecked = s.CaptureMicrophone;
        NoiseGate.IsChecked = s.MicNoiseSuppression;
        NeuralDenoise.IsChecked = s.MicNeuralNoiseSuppression;
        Gate.Value = s.MicNoiseGateDb;
        GameVolume.Value = s.GameVolumePercent;
        MicVolume.Value = s.MicVolumePercent;
        ShowVolumes();
        ShowGate();
        SelectTrack(s.TrackMode.ToString());
        FillAudioDevices(s);
        MicChannel.Items.Clear();
        MicChannel.Items.Add(Loc.Text("Автоматически", "Automatic"));
        for (int channel = 1; channel <= 32; channel++) MicChannel.Items.Add(channel);
        MicChannel.SelectedIndex = s.MicrophoneChannel;
        GameScope.SelectedIndex = s.GameAudioProcess is null ? 0 : 1;
        FillProcesses(AudioMixerEngine.ParseProcesses(s.GameAudioProcess));
        UpdateDependents();
        _loading = false;
        SetDirty(false);
    }

    private void FillAudioDevices(AppSettings s)
    {
        RenderDevice.Items.Clear();
        CaptureDevice.Items.Clear();
        RenderDevice.Items.Add(new ComboBoxItem { Content = Loc.Text("Устройство по умолчанию", "Default device"), Tag = null });
        CaptureDevice.Items.Add(new ComboBoxItem { Content = Loc.Text("Устройство по умолчанию", "Default device"), Tag = null });

        try
        {
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(
                         NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active))
                using (device) RenderDevice.Items.Add(new ComboBoxItem { Content = device.FriendlyName, Tag = device.ID });
            foreach (var device in enumerator.EnumerateAudioEndPoints(
                         NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.Active))
                using (device) CaptureDevice.Items.Add(new ComboBoxItem { Content = device.FriendlyName, Tag = device.ID });
        }
        catch (Exception ex) { Log.Warn("Audio", $"Перечисление устройств: {ex.Message}"); }

        SelectTag(RenderDevice, s.RenderDeviceId);
        SelectTag(CaptureDevice, s.CaptureDeviceId);
        ShowDeviceNames();
    }

    internal Action<AppSettings>? CollectPending()
    {
        // «Одна игра» без выбранной игры раньше молча сохранялась как «весь звук»,
        // и в запись шёл Discord. Теперь без игры не применяем.
        if (GameAudio.IsChecked == true && OneGame && SelectedProcesses.Length == 0)
        {
            Dialogs.Say(Loc.Text("Выбери программы", "Select apps"),
                Loc.Text("Запусти игру, нажми «Обновить список» рядом с полем «Какие программы» и выбери её. ", "Start your game, refresh the app list, then select the game. ") +
                Loc.Text("С Ctrl можно выбрать несколько. Или переключи «Что писать» на «Весь звук».", "Ctrl-click to select multiple apps, or switch to All audio."));
            return null;
        }
        var selection = new AudioSelection(
            Enum.Parse<AudioTrackMode>((string)((ListBoxItem)TrackMode.SelectedItem).Tag),
            GameAudio.IsChecked == true, MicAudio.IsChecked == true);
        if (selection.Conflict)
        {
            if (!Dialogs.Ask(Loc.Text("Выбранный источник отключён", "Selected source is off"),
                    selection.Game ? Loc.Text("Записывать только звук игры?", "Record game audio only?")
                                   : Loc.Text("Записывать только микрофон?", "Record the microphone only?"),
                    Loc.Text("Применить", "Apply"))) return null;
            SelectTrack(selection.CompatibleMode.ToString());
        }
        string? renderDevice = (RenderDevice.SelectedItem as ComboBoxItem)?.Tag as string;
        string? captureDevice = (CaptureDevice.SelectedItem as ComboBoxItem)?.Tag as string;
        int micChannel = Math.Max(0, MicChannel.SelectedIndex);
        string? processes = OneGame ? AudioMixerEngine.JoinProcesses(SelectedProcesses) : null;
        return s =>
        {
            s.CaptureGameAudio = selection.Game;
            s.CaptureMicrophone = selection.Mic;
            s.TrackMode = selection.CompatibleMode;
            s.RenderDeviceId = renderDevice;
            s.CaptureDeviceId = captureDevice;
            s.MicrophoneChannel = micChannel;
            s.GameAudioProcess = processes;
        };
    }

    // ---------------- Обработчики ----------------

    private void AudioSelection_Changed(object sender, SelectionChangedEventArgs e) => Audio_Changed(sender, e);

    private bool OneGame => (GameScope.SelectedItem as ListBoxItem)?.Tag as string == "One";

    private void GameScope_Changed(object sender, SelectionChangedEventArgs e)
    {
        // Выбор источника принадлежит пользователю. Первый по алфавиту процесс может быть чужим звонком.
        Audio_Changed(sender, e);
    }

    /// <summary>Выбранные программы (имена exe) в порядке списка.</summary>
    private string[] SelectedProcesses => GameProcess.Items.Cast<ListBoxItem>()
        .Where(item => item.IsSelected).Select(item => (string)item.Tag).ToArray();

    private void GameProcess_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ShowProcessSummary();
        Audio_Changed(sender, e);
    }

    /// <summary>
    /// Пока список открыт, кнопка не ловит мышь: иначе щелчок по ней сначала
    /// закрывал бы список (щелчок мимо), а потом открывал его снова.
    /// </summary>
    private void GameProcessPopup_Opened(object? sender, EventArgs e) => GameProcessToggle.IsHitTestVisible = false;
    private void GameProcessPopup_Closed(object? sender, EventArgs e) => GameProcessToggle.IsHitTestVisible = true;

    private void ShowProcessSummary()
    {
        var titles = GameProcess.Items.Cast<ListBoxItem>().Where(item => item.IsSelected)
            .Select(item => (string)item.Tag).ToArray();
        GameProcessText.Text = titles.Length switch
        {
            0 => Loc.Text("Ничего не выбрано", "Nothing selected"),
            1 => GameProcess.Items.Cast<ListBoxItem>().First(item => item.IsSelected).Content?.ToString() ?? titles[0],
            _ => string.Join(", ", titles)
        };
        GameProcessToggle.ToolTip = titles.Length > 1 ? string.Join("\n", titles) : null;
    }

    private void RefreshProcesses_Click(object sender, RoutedEventArgs e)
    {
        FillProcesses(SelectedProcesses);
    }

    /// <summary>
    /// Программы, из которых можно писать звук: те, у кого сейчас есть звуковой
    /// сеанс (хоть раз что-то играли), и запущенные игры из списка известных.
    /// Выбранная раньше игра остаётся в списке, даже если сейчас не запущена.
    /// </summary>
    private void FillProcesses(string[] selected)
    {
        // Сначала сразу только выбранная игра: список всех процессов собирается в
        // фоне. Раньше он собирался в потоке интерфейса (обход всех процессов и
        // их модулей), и страница «Звук» открывалась с заметной задержкой.
        int generation = ++_processFill;
        var database = Core.GameDetection.GameDatabase.Load();
        var initial = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in selected)
            initial[name] = database.TryGetGame(name, out var t0) ? $"{t0} ({name})" : name;
        ShowProcesses(initial, selected, database, final: false);

        _ = RefreshAvailableProcessesAsync(database, generation);
    }

    private async Task RefreshAvailableProcessesAsync(Core.GameDetection.GameDatabase database, int generation)
    {
        try
        {
            var names = await Task.Run(() => CollectProcesses(database));
            // Пока шёл опрос, можно было сменить либо полностью снять выделение.
            if (generation == _processFill) ShowProcesses(names, SelectedProcesses, database, final: true);
        }
        catch (Exception ex)
        {
            Log.Warn("Audio", $"Не удалось обновить список программ: {ex.Message}");
            if (generation == _processFill) GameProcessSub.Text = Loc.Text(
                "Список программ не обновлён. Повтори попытку.", "Couldn’t refresh the app list. Try again.");
        }
    }

    private int _processFill;

    private void ShowProcesses(SortedDictionary<string, string> names, string[] selected,
                               Core.GameDetection.GameDatabase database, bool final)
    {
        bool wasLoading = _loading;
        _loading = true;
        try
        {
            if (final)
                foreach (string name in selected)
                    if (!names.ContainsKey(name))
                        names[name] = database.TryGetGame(name, out var t) ? (Loc.English ? $"{t} ({name}), not running" : $"{t} ({name}), не запущена") : (Loc.English ? $"{name}, not running" : $"{name}, не запущена");

            GameProcess.Items.Clear();
            foreach (var (exe, title) in names)
                GameProcess.Items.Add(new ListBoxItem { Content = title, Tag = exe });
            foreach (ListBoxItem item in GameProcess.Items)
                if (selected.Contains((string)item.Tag, StringComparer.OrdinalIgnoreCase)) item.IsSelected = true;
            ShowProcessSummary();
            if (final)
                GameProcessSub.Text = names.Count == 0
                    ? Loc.Text("Запусти игру и нажми обновить: она появится в списке", "Start your game and refresh the list")
                    : Loc.Text("Все запущенные экземпляры. Дочерние процессы учитываются один раз",
                        "All running instances. Child processes are included once");
        }
        finally { _loading = wasLoading; }
    }

    /// <summary>
    /// Программы, из которых можно писать звук: те, у кого сейчас есть звуковой
    /// сеанс (хоть раз что-то играли), и запущенные программы с окном. Идёт в фоне.
    /// </summary>
    private static SortedDictionary<string, string> CollectProcesses(Core.GameDetection.GameDatabase database)
    {
        var names = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Process — IDisposable-обёртка: без using дескриптор процесса утекал на каждом сборе списка
        using var selfProcess = System.Diagnostics.Process.GetCurrentProcess();
        string self = selfProcess.ProcessName;

        void Add(string exe)
        {
            if (string.IsNullOrWhiteSpace(exe) || names.ContainsKey(exe)) return;
            if (exe.Equals(self, StringComparison.OrdinalIgnoreCase) || exe is "Idle" or "System" or "audiodg") return;
            names[exe] = database.TryGetGame(exe, out var title) ? $"{title} ({exe})" : exe;
        }

        int unavailable = 0;
        static bool ProcessUnavailable(Exception error) => error is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException or UnauthorizedAccessException;

        try
        {
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(
                NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active))
            {
                try
                {
                    using (device)
                    {
                        var sessions = device.AudioSessionManager.Sessions;
                        for (int i = 0; i < sessions.Count; i++)
                        {
                            try
                            {
                                using var session = sessions[i];
                                uint pid = session.GetProcessID;
                                if (pid == 0) continue;
                                using var source = System.Diagnostics.Process.GetProcessById((int)pid);
                                Add(source.ProcessName);
                            }
                            catch (Exception ex) when (ProcessUnavailable(ex) || ex is System.Runtime.InteropServices.COMException)
                            {
                                unavailable++;
                            }
                        }
                    }
                }
                catch (Exception ex) { Log.Warn("Audio", $"Получение аудиосеансов устройства: {ex.Message}"); }
            }
        }
        catch (Exception ex) { Log.Warn("Audio", $"Поиск источников звука: {ex.Message}"); }

        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + System.IO.Path.DirectorySeparatorChar;
        foreach (var p in System.Diagnostics.Process.GetProcesses())
        using (p)
        {
            try
            {
                string name = p.ProcessName;
                if (database.TryGetGame(name, out _)) { Add(name); continue; }
                if (p.MainWindowHandle == IntPtr.Zero || database.IsIgnored(name)) continue;
                string? path = null;
                try { path = p.MainModule?.FileName; }
                catch (Exception ex) when (ProcessUnavailable(ex)) { unavailable++; }
                if (path is not null && path.StartsWith(windows, StringComparison.OrdinalIgnoreCase)) continue;
                Add(name);
            }
            catch (Exception ex) when (ProcessUnavailable(ex)) { unavailable++; }
        }
        if (unavailable > 0) Log.Info("Audio", $"При поиске программ недоступно процессов или сеансов: {unavailable}");
        return names;
    }

    private void Audio_Changed(object sender, RoutedEventArgs e)
    {
        UpdateDependents();
        ShowDeviceNames();
        if (_loading) return;
        SetDirty(true);
    }

    /// <summary>Шумодав и порог применяются сразу: значение подбирают на слух.</summary>
    private void NoiseGate_Changed(object sender, RoutedEventArgs e)
    {
        UpdateDependents();
        ShowGate();
        if (_loading) return;
        Services.Settings.Update(s => s.MicNoiseSuppression = NoiseGate.IsChecked == true, "audio-live");
    }

    private void Gate_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        ShowGate();
        if (_loading) return;
        Services.Settings.UpdateDeferred(s => s.MicNoiseGateDb = (float)Gate.Value, "audio-live");
    }

    private void NeuralDenoise_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Services.Settings.Update(s => s.MicNeuralNoiseSuppression = NeuralDenoise.IsChecked == true, "audio-live");
    }

    /// <summary>Громкость, как и шумодав, применяется сразу: её подбирают на слух.</summary>
    private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        ShowVolumes();
        if (_loading) return;
        int game = (int)GameVolume.Value, mic = (int)MicVolume.Value;
        Services.Settings.UpdateDeferred(s =>
        {
            s.GameVolumePercent = game;
            s.MicVolumePercent = mic;
        }, "audio-live");
    }

    // ---------------- Показ ----------------

    /// <summary>
    /// Строки, которые имеют смысл только при включённом источнике, прячутся
    /// вместе с ним. Раскладка дорожек нужна, только когда есть что раскладывать.
    /// </summary>
    private void UpdateDependents()
    {
        bool game = GameAudio.IsChecked == true, mic = MicAudio.IsChecked == true;
        bool gate = NoiseGate.IsChecked == true;
        GameScopeRow.Visibility = Show(game);
        GameProcessRow.Visibility = Show(game && OneGame);
        // Звук одной игры берётся у самой игры, устройство вывода ему не нужно
        GameDeviceRow.Visibility = Show(game && !OneGame);
        MicDeviceRow.Visibility = MicChannelRow.Visibility = Show(mic);
        GameVolumeRow.Visibility = Show(game);
        MicVolumeRow.Visibility = Show(mic);
        VolumeGroup.Visibility = Show(game || mic);
        TracksGroup.Visibility = Show(game || mic);
        VoiceGroup.Visibility = Show(mic);
        GateRow.Visibility = Show(gate);
        GameMeterRow.Visibility = Show(game);
        MicMeterRow.Visibility = Show(mic);
        GateNote.Visibility = Show(mic && gate);
        MicKey.Visibility = MicDeviceName.Visibility = Show(mic);
        MicMeter.MarkDb = mic && gate ? Gate.Value : double.NaN;
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void ShowVolumes()
    {
        GameVolumeValue.Text = $"{(int)GameVolume.Value} %";
        MicVolumeValue.Text = $"{(int)MicVolume.Value} %";
    }

    private void ShowGate()
    {
        GateValue.Text = (Loc.English ? $"−{Math.Abs((int)Gate.Value)} dB" : $"−{Math.Abs((int)Gate.Value)} дБ");
        MicMeter.MarkDb = NoiseGate.IsChecked == true && MicAudio.IsChecked == true ? Gate.Value : double.NaN;
    }

    private void ShowDeviceNames()
    {
        GameDeviceName.Text = OneGame
            ? SelectedProcesses is { Length: > 0 } exes ? (Loc.English ? $"only {string.Join(", ", exes)}" : $"только {string.Join(", ", exes)}") : Loc.Text("ничего не выбрано", "nothing selected")
            : (RenderDevice.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "";
        MicDeviceName.Text = (CaptureDevice.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "";
    }

    /// <summary>
    /// Живые уровни. Пики сглаживаются на спаде (как у обычных индикаторов), иначе
    /// шкала дёргалась бы на каждом кадре звука.
    /// </summary>
    private string? _shownTargets;

    private void ShowLevels()
    {
        bool running = Services.Engine.State is not (EngineState.Stopped or EngineState.CaptureBlocked);
        string? targets = running && OneGame ? Services.Engine.AudioProcessTargets : null;
        if (_shownTargets != targets)
        {
            _shownTargets = targets;
            GameProcessLive.Visibility = Show(targets is not null);
            GameProcessLive.Text = string.IsNullOrEmpty(targets)
                ? Loc.Text("Пока нет подключённых программ", "No applications connected yet")
                : Loc.Text("Подключены ", "Connected to ") + targets;
            GameProcessLive.ToolTip = GameProcessLive.Text;
        }
        MeterIdle.Visibility = Show(!running);
        var (game, mic) = running ? Services.Engine.AudioLevels : (0f, 0f);
        _gameDb = Smooth(_gameDb, LevelMeter.ToDb(game));
        _micDb = Smooth(_micDb, LevelMeter.ToDb(mic));
        GameMeter.LevelDb = _gameDb;
        MicMeter.LevelDb = _micDb;
        GameDb.Text = DbText(_gameDb);
        MicDb.Text = DbText(_micDb);
    }

    private static double Smooth(double shown, double now) => now > shown ? now : Math.Max(now, shown - 1.5);

    private static string DbText(double db) =>
        db <= LevelMeter.FloorDb + 0.5 ? Loc.Text("тихо", "silent") : (Loc.English ? $"−{Math.Abs(Math.Round(db)):0} dB" : $"−{Math.Abs(Math.Round(db)):0} дБ");

    // ---------------- Вспомогательное ----------------

    private void SelectTrack(string tag)
    {
        foreach (ListBoxItem item in TrackMode.Items)
            if ((string)item.Tag == tag) { TrackMode.SelectedItem = item; return; }
        TrackMode.SelectedIndex = 0;
    }

    internal static void SelectTag(ComboBox box, string? tag)
    {
        foreach (ComboBoxItem item in box.Items)
            if ((string?)item.Tag == tag) { box.SelectedItem = item; return; }
        if (string.IsNullOrEmpty(tag)) { box.SelectedIndex = 0; return; }
        var unavailable = new ComboBoxItem
        {
            Content = Loc.Text("Выбранное устройство отключено", "Selected device disconnected"),
            ToolTip = tag, Tag = tag
        };
        box.Items.Add(unavailable);
        box.SelectedItem = unavailable;
    }

    /// <summary>
    /// Плашка «есть несохранённое» живёт в окне, а не на странице: так она видна
    /// всегда, а не только если долистать до низа.
    /// </summary>
    private void SetDirty(bool dirty)
    {
        if (_dirty == dirty) return;
        _dirty = dirty;

        ReportPending(dirty);
    }
}
