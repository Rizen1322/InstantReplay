using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Aura.Controls;
using Aura.Core.Hotkeys;
using Aura.Core.Settings;

namespace Aura.Views;

/// <summary>
/// Горячие клавиши. Применяются сразу: сервис хоткеев перечитывает настройки
/// по событию Changed, ждать «Применить» незачем.
/// </summary>
public partial class KeysPage : PageBase
{
    private Button? _capturing;
    private readonly System.Windows.Threading.DispatcherTimer _captureTimeout = new()
        { Interval = TimeSpan.FromSeconds(12) };

    public override string Title => Loc.Text("Клавиши", "Hotkeys");

    public override bool FillsWindow => true;

    public KeysPage()
    {
        InitializeComponent();
        AddTips(Aside, "keys");
        HideAsideWhenNarrow(AsideCol, Aside);
        Unloaded += (_, _) => CancelCapture();
        _captureTimeout.Tick += (_, _) => CancelCapture();
    }

    public override void OnShown() => Build();
    public override void OnHidden() => CancelCapture();
    public override void OnLanguageChanged() { if (IsPageActive) Build(); }

    private void Build()
    {
        CancelCapture();
        Rows.Children.Clear();
        Rows2.Children.Clear();
        var settings = Services.Settings.Current;
        var bindings = HotkeyConflicts.Bindings(settings);
        var duplicates = HotkeyConflicts.FindDuplicates(bindings);

        // Первые три действия про повтор, остальные про запись, скриншоты и папку
        int index = 0;
        foreach (var binding in bindings)
        {
            var target = index++ < 3 ? Rows : Rows2;
            var row = new AdaptiveRow { Margin = new Thickness(16, 11, 16, 11) };
            row.Children.Add(new TextBlock { Text = binding.Title, Style = (Style)FindResource("RowLabel") });

            var field = new Button
            {
                Style = (Style)FindResource("HotkeyField"),
                Tag = binding.Action,
                Content = Caps(binding.Combo)
            };
            field.Click += Field_Click;
            field.PreviewKeyDown += Field_KeyDown;
            field.PreviewKeyUp += (sender, args) =>
            {
                if ((args.Key == Key.System ? args.SystemKey : args.Key) == Key.PrintScreen)
                    Field_KeyDown(sender, args);
            };
            field.PreviewMouseDown += Field_MouseDown;
            field.LostFocus += (_, _) => StopCapture(field, binding.Combo);
            field.LostKeyboardFocus += (_, _) => StopCapture(field, binding.Combo);
            row.Children.Add(field);

            if (duplicates.ContainsKey(binding.Action) ||
                (binding.Combo.Length > 0 && !HotkeyParser.TryParse(binding.Combo, out _)) ||
                (binding.Action == HotkeyAction.PushToTalk && settings.InvalidPushToTalk))
                field.BorderBrush = (System.Windows.Media.Brush)FindResource("RecBrush");

            target.Children.Add(row);
        }

        if (settings.InvalidPushToTalk)
        {
            ConflictText.Text = Loc.Text("Клавиша микрофона не распознана. Микрофон выключен до переназначения.",
                "Push to talk is invalid. The microphone stays muted until you change the shortcut.");
            ConflictBar.Visibility = Visibility.Visible;
        }
        else if (duplicates.Count > 0)
        {
            ConflictText.Text = Loc.Text("Одно сочетание назначено на несколько действий: ", "Multiple actions use the same shortcut · ") +
                string.Join(", ", duplicates.Values.Distinct()) + Loc.Text(". Сработает только одно из них.", ". Only one will run.");
            ConflictBar.Visibility = Visibility.Visible;
        }
        else ConflictBar.Visibility = Visibility.Collapsed;

        ShowTaken(bindings);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    /// <summary>
    /// Какие сочетания Aura уже держит другая программа. Проверка настоящая:
    /// сочетание пробуем зарегистрировать в системе и сразу снимаем. Сама Aura
    /// ловит клавиши хуком, а не регистрацией, поэтому отказ «уже занято» значит,
    /// что сочетание забрал кто-то ещё (Discord, оверлей видеокарты, другой рекордер).
    /// </summary>
    private void ShowTaken(List<HotkeyBinding> bindings)
    {
        TakenList.Children.Clear();
        TakenList.RowDefinitions.Clear();
        int checkedCount = 0, row = 0;
        bool nvidia = NvidiaOverlayRunning();
        foreach (var binding in bindings)
        {
            if (!HotkeyParser.TryParse(binding.Combo, out var key) || HotkeyParser.IsMouseButton(key.vk)) continue;
            checkedCount++;
            // Оверлей NVIDIA держит свои сочетания хуком, регистрация его не видит
            bool takenByNvidia = nvidia && HotkeyConflicts.UsedByNvidiaOverlay(binding.Combo);
            if (!takenByNvidia)
            {
                uint mods = (key.alt ? 1u : 0) | (key.ctrl ? 2u : 0) | (key.shift ? 4u : 0) | (key.win ? 8u : 0) | 0x4000;
                const int probeId = 0xB10C;
                bool free = RegisterHotKey(IntPtr.Zero, probeId, mods, key.vk);
                int error = free ? 0 : System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                if (free) { UnregisterHotKey(IntPtr.Zero, probeId); continue; }
                if (error != 1409) continue;   // ERROR_HOTKEY_ALREADY_REGISTERED
            }

            TakenList.RowDefinitions.Add(new RowDefinition());
            var name = new TextBlock { Text = binding.Title, Style = (Style)FindResource("KvKey"), TextTrimming = TextTrimming.CharacterEllipsis };
            var combo = new TextBlock
            {
                Text = takenByNvidia ? $"{binding.Combo} (NVIDIA)" : binding.Combo,
                Style = (Style)FindResource("KvVal"),
                Foreground = (System.Windows.Media.Brush)FindResource("OrangeBrush")
            };
            Grid.SetRow(name, row); Grid.SetRow(combo, row); Grid.SetColumn(combo, 1);
            TakenList.Children.Add(name);
            TakenList.Children.Add(combo);
            row++;
        }
        TakenSummary.Text = checkedCount == 0 ? Loc.Text("Клавиатурных сочетаний не задано.", "No keyboard shortcuts assigned.")
            : row == 0 ? Loc.Text("Все сочетания свободны: их не держит ни одна другая программа.", "No other apps are using these shortcuts.")
            : Loc.Text("Эти сочетания уже держит другая программа. Нажатие может уйти ей, а не Aura:", "Another app may intercept these shortcuts.");
    }

    /// <summary>Запущен ли оверлей NVIDIA (GeForce Experience или NVIDIA App).</summary>
    private static bool NvidiaOverlayRunning()
    {
        foreach (string name in new[] { "NVIDIA Overlay", "nvsphelper64", "NVIDIA Share" })
        {
            var found = System.Diagnostics.Process.GetProcessesByName(name);
            bool any = found.Length > 0;
            foreach (var p in found) p.Dispose();
            if (any) return true;
        }
        return false;
    }

    private void Field_Click(object sender, RoutedEventArgs e)
    {
        var field = (Button)sender;
        CancelCapture();
        _capturing = field;
        Services.Hotkeys.Suspended = true;
        _captureTimeout.Start();
        field.Content = new TextBlock
        {
            Text = Loc.Text("Жми клавишу или кнопку мыши, Esc снимает", "Press a key or mouse button. Esc clears the shortcut."),
            FontSize = 12.5,
            Foreground = (System.Windows.Media.Brush)FindResource("AccentTxBrush")
        };
        field.BorderBrush = (System.Windows.Media.Brush)FindResource("AccentBrush");
        if (!field.Focus()) CancelCapture();
    }

    private void Field_KeyDown(object sender, KeyEventArgs e)
    {
        if (_capturing is not { } field || !ReferenceEquals(field, sender)) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl
                or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;

        e.Handled = true;
        // Escape снимает сочетание совсем: действие останется только в окне и трее
        if (key == Key.Escape)
        {
            Assign(field, "");
            return;
        }

        Apply(field, KeyName(key));
    }

    /// <summary>
    /// Назначение на кнопку мыши.
    ///
    /// Левая и правая не назначаются намеренно: левой это поле и открывают, а
    /// перехватывать правую значило бы отобрать у человека контекстные меню.
    /// Остаются колесо и две боковые — то, что для этого и держат.
    /// </summary>
    private void Field_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_capturing is not { } field || !ReferenceEquals(field, sender)) return;

        string name = e.ChangedButton switch
        {
            MouseButton.Middle => "Mouse3",
            MouseButton.XButton1 => "Mouse4",
            MouseButton.XButton2 => "Mouse5",
            _ => ""
        };
        if (name.Length == 0) return;

        e.Handled = true;
        Apply(field, name);
    }

    /// <summary>Собрать сочетание с текущими модификаторами и сохранить.</summary>
    private void Apply(Button field, string name)
    {
        if (name.Length == 0) return;

        var parts = new List<string>();
        var modifiers = Keyboard.Modifiers;
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(name);

        string combo = string.Join("+", parts);
        if (HotkeyParser.Normalize(combo).Length == 0) return;

        Assign(field, combo);
    }

    private void Assign(Button field, string combo)
    {
        var action = (HotkeyAction)field.Tag;
        CancelCapture();
        var change = HotkeyConflicts.PrepareAssignment(Services.Settings.Current, action, combo,
            warning => Dialogs.Ask(Loc.Text("Изменить сочетание?", "Change shortcut?"), warning,
                                   Loc.Text("Изменить", "Change")));
        if (change is not null) Services.Settings.Update(change, "hotkeys");
        Build();
    }

    private static string KeyName(Key key) => key switch
    {
        >= Key.F1 and <= Key.F24 => key.ToString(),
        >= Key.A and <= Key.Z => key.ToString(),
        >= Key.D0 and <= Key.D9 => key.ToString()[1..],
        Key.Space => "Space",
        Key.Enter => "Enter",
        Key.Tab => "Tab",
        Key.PrintScreen => "PrintScreen",
        Key.Back => "Backspace",
        Key.Pause => "Pause",
        Key.Insert => "Insert",
        Key.Delete => "Delete",
        Key.Home => "Home",
        Key.End => "End",
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        Key.Up => "Up",
        Key.Down => "Down",
        Key.Left => "Left",
        Key.Right => "Right",
        _ => ""
    };

    /// <summary>Колпачки клавиш или «не задано», если сочетание снято.</summary>
    private object Caps(string combo) => combo.Length > 0
        ? new KeyCaps { Combo = combo }
        : new TextBlock
        {
            Text = Loc.Text("не задано", "unassigned"),
            FontSize = 12.5,
            Foreground = (System.Windows.Media.Brush)FindResource("Tx3Brush")
        };

    private void StopCapture(Button field, string combo)
    {
        if (!ReferenceEquals(_capturing, field)) return;
        _capturing = null;
        _captureTimeout.Stop();
        Services.Hotkeys.Suspended = false;
        field.Content = Caps(combo);
        field.BorderBrush = System.Windows.Media.Brushes.Transparent;
    }

    private void CancelCapture()
    {
        if (_capturing is not { } field) return;
        var binding = HotkeyConflicts.Bindings(Services.Settings.Current).First(b => b.Action == (HotkeyAction)field.Tag);
        StopCapture(field, binding.Combo);
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        var defaults = new AppSettings();
        Services.Settings.Update(s =>
        {
            s.HotkeySaveReplay = defaults.HotkeySaveReplay;
            s.HotkeySaveLast30 = defaults.HotkeySaveLast30;
            s.HotkeyToggleInstantReplay = defaults.HotkeyToggleInstantReplay;
            s.HotkeyStartRecording = defaults.HotkeyStartRecording;
            s.HotkeyStopRecording = defaults.HotkeyStopRecording;
            s.HotkeyScreenshot = defaults.HotkeyScreenshot;
            s.HotkeyScreenshotRegion = defaults.HotkeyScreenshotRegion;
            s.HotkeyOpenFolder = defaults.HotkeyOpenFolder;
            s.HotkeyPushToTalk = defaults.HotkeyPushToTalk;
        }, "hotkeys");
        Build();
    }
}
