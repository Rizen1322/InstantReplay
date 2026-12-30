using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Aura.Core.Plugins;
using Aura.Core.Settings;

namespace Aura.Views;

public partial class PluginsPage : PageBase
{
    public override string Title => Loc.Text("Плагины", "Plugins");
    private static PluginHost Host => Services.Plugins;
    internal static string Prompt()
    {
        string api = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "PluginTemplate", "Api.cs"));
        return (Loc.English ? """
            Write an Aura plugin in a single UTF-8 .cs file (C# 14, .NET 10, Windows x64, WPF).
            Return the file or a single C# code block with its suggested filename. No terminal commands, NuGet,
            separate XAML, external assets or project files. Use the actual SDK below. Include all using directives.
            Implement a single public sealed IAuraPlugin with a parameterless constructor, Start and Dispose.
            Use the WPF UI thread for UI and SDK calls, keep callbacks fast, stop timers and unsubscribe on Dispose.
            Register commands in Start. Store preferences in DataDirectory. Do not collect or transmit private data.
            For a settings panel return a responsive WPF element from CreatePanel. Use PluginUi helpers and theme
            resources. Design a clear hierarchy, consistent spacing, readable labels and subtle accent colors.
            Register a video overlay in Start with a visible preview on a transparent background at its natural
            1080p size. Aura handles placement and scaling. For infrequent changes use SetOverlay on the UI thread.
            For live input (keys, mouse), use if (aura is ILiveOverlayContext live) and call
            live.SetLiveOverlay(initial, Update, Corner.BottomLeft, 28) on the UI thread. Avoid DispatcherTimer for input.
            Aura calls BitmapSource? Update() on a dedicated STA thread. Return null if unchanged, otherwise a Pbgra32
            image the same size as initial. Use only worker-owned objects or frozen drawings. No UI or IAuraContext calls
            in Update. Read only the current state of selected buttons. Never log keystrokes.
            Aura can also show the overlay over a game. Do not open your own window. Use a separate WPF tree for Render.
            Pass both Russian and English titles to AddCommand and AddClipCommand.
            For RU/EN use IAuraContext.Language ("ru"/"en") and EventKind.SettingsChanged with Detail "language".
            """ : """
            Напиши плагин для Aura одним файлом .cs в UTF-8 (C# 14, .NET 10, Windows x64, WPF).
            Верни готовый файл или один блок C# с именем файла. Без команд, NuGet, проекта, внешних ресурсов и отдельного XAML.
            Используй только реальный SDK ниже. Включи все using. Реализуй один public sealed класс IAuraPlugin
            с конструктором без параметров, Start и Dispose. Не блокируй UI. Останови таймеры и сними подписки в Dispose.
            Регистрируй команды в Start. Настройки храни в DataDirectory. Не собирай и не отправляй личные данные.
            Для настроек верни из CreatePanel адаптивную WPF-панель. Используй PluginUi и ресурсы темы Aura.
            Сделай продуманный дизайн с ясной иерархией, ровными отступами, читаемыми подписями и аккуратными акцентами.
            Для графики в видео в Start задай видимое превью на прозрачном фоне в размере для 1080p.
            Для редких обновлений вызывай SetOverlay в UI-потоке. Для клавиш и мыши проверь if (aura is ILiveOverlayContext live)
            и вызови live.SetLiveOverlay(initial, Update, Corner.BottomLeft, 28) в UI-потоке. Не опрашивай ввод через DispatcherTimer.
            Aura вызывает BitmapSource? Update() в отдельном STA-потоке. Без изменений возвращай null, иначе изображение
            Pbgra32 того же размера, что initial. Используй объекты этого потока или замороженные рисунки (Freeze).
            В Update не обращайся к UI и IAuraContext. Читай только текущее состояние выбранных кнопок, не веди журнал нажатий.
            Размещение, масштаб и показ поверх игры берёт на себя Aura. Не создавай своё окно. Для Render используй отдельное дерево WPF.
            В AddCommand и AddClipCommand передавай заголовки на русском и английском.
            Для RU/EN используй IAuraContext.Language ("ru"/"en") и EventKind.SettingsChanged с Detail "language".
            """) + "\n\n" + api + """

            // Aura.PluginSdk.PluginUi (static)
            TextBlock PluginUi.Text(string text, bool secondary = false)
            Button PluginUi.Button(string title, Action run, bool primary = false)
            Border PluginUi.Card(params FrameworkElement[] rows)
            BitmapSource PluginUi.Badge(string title, string value, Color? accent = null)
            BitmapSource PluginUi.Render(FrameworkElement visual, int width, int height)
            // WPF DynamicResource: TxBrush, Tx2Brush, Tx3Brush, CardBrush, Card2Brush, HairBrush, AccentBrush, AccentTxBrush.
            // Example: aura.SetOverlay(PluginUi.Badge("FPS", aura.Status.Fps.ToString()), Corner.TopRight);
            """ + (Loc.English ? "\n\nPlugin task — " : "\n\nЗадача плагина — ");
    }

    public PluginsPage() => InitializeComponent();

    public override void OnLanguageChanged() { Feedback.Text = ""; Render(); }

    public override void OnShown()
    {
        Host.Changed += Render;
        Refresh();
    }

    public override void OnHidden() => Host.Changed -= Render;

    private void Refresh()
    {
        try { Host.Discover(); _ = Host.ScanSourcesAsync(); }
        catch (Exception ex) { Feedback.Text = ex.Message; }
        Render();
    }

    private void Render()
    {
        foreach (var entry in Host.Entries)
            if (entry.Session?.Panel is { Parent: Panel parent } child) parent.Children.Remove(child);
        Cards.Children.Clear();
        Empty.Visibility = Host.Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RestoreKeyframe.Visibility = Host.Entries.Any(e => e.Id.Equals(PluginHost.DefaultFile, StringComparison.OrdinalIgnoreCase))
            ? Visibility.Collapsed : Visibility.Visible;
        foreach (var entry in Host.Entries)
        {
            var body = new StackPanel { IsEnabled = !entry.Removing };
            var header = new DockPanel();
            var toggle = new Controls.Switch
            {
                IsChecked = entry.Session != null, IsEnabled = !entry.Source || entry.Compiled != null, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0), ToolTip = entry.Session == null ? Loc.Text("Включить", "Enable") : Loc.Text("Выключить", "Disable")
            };
            toggle.Click += (_, _) => Toggle(entry);
            DockPanel.SetDock(toggle, Dock.Right);
            header.Children.Add(toggle);
            string removeLabel = Loc.Text($"Удалить {entry.Id}", $"Delete {entry.Id}");
            var remove = new Button { Style = (Style)FindResource("RemovePlugin"), ToolTip = removeLabel };
            System.Windows.Automation.AutomationProperties.SetName(remove, removeLabel);
            remove.Click += async (_, _) => await RemoveAsync(entry);
            DockPanel.SetDock(remove, Dock.Right);
            header.Children.Add(remove);
            var text = new StackPanel();
            text.Children.Add(Label(entry.Name, "RowLabel"));
            text.Children.Add(Label(entry.Description, "RowSub"));
            header.Children.Add(text);
            body.Children.Add(header);
            if (entry.Error is { } error)
            {
                var warning = Label(error, "RowSub");
                warning.SetResourceReference(TextBlock.ForegroundProperty, "OrangeBrush");
                body.Children.Add(warning);
                var copy = PluginSdk.PluginUi.Button(Loc.Text("Скопировать ошибку", "Copy error"), () => Copy(error));
                copy.Margin = new Thickness(0, 6, 0, 0);
                body.Children.Add(copy);
            }
            if (entry.Session == null && entry.Remembered)
            {
                var forget = new Button
                {
                    Content = Loc.Text("Убрать из автозапуска", "Remove from startup"), Style = (Style)FindResource("BtnPlain"),
                    HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0)
                };
                forget.Click += (_, _) =>
                {
                    try { Host.Disable(entry); }
                    catch (Exception ex) { Dialogs.Say(Title, ex.Message); }
                    Render();
                };
                body.Children.Add(forget);
            }
            if (entry.Session is { } session)
            {
                body.Children.Add(new ContentControl
                {
                    Content = session, ContentTemplate = (DataTemplate)FindResource("OverlayPreview"),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                });
                if (session.Panel is { } panel)
                {
                    panel.Margin = new Thickness(0, 12, 0, 0);
                    body.Children.Add(panel);
                }
                var buttons = new WrapPanel();
                foreach (var (ru, en, run) in session.Commands)
                {
                    var button = new Button { Content = Loc.Text(ru, en), Style = (Style)FindResource("Btn"), Margin = new Thickness(0, 10, 8, 0) };
                    button.Click += (_, _) => Host.Invoke(entry, session, run);
                    buttons.Children.Add(button);
                }
                body.Children.Add(buttons);
            }
            Cards.Children.Add(new Border
            {
                Style = (Style)FindResource("Card"), Padding = new Thickness(16, 14, 16, 14),
                Margin = new Thickness(0, 0, 0, 8), Child = body
            });
        }
    }

    private TextBlock Label(string content, string style) => new()
    {
        Text = content, Style = (Style)FindResource(style)
    };

    private async Task RemoveAsync(PluginEntry entry)
    {
        string message = entry.Source
            ? Loc.Text($"Файл «{entry.Id}» переместится в корзину.", $"The file “{entry.Id}” will move to the Recycle Bin.")
            : Loc.Text($"Папка «{entry.Id}» со всем содержимым переместится в корзину.",
                       $"The folder “{entry.Id}” and all its contents will move to the Recycle Bin.");
        message += Loc.Text(" Настройки плагина сохранятся.", " Plugin settings will be kept.");
        if (!Dialogs.Ask(Loc.Text("Удалить плагин?", "Delete plugin?"), message, Loc.Text("Удалить", "Delete"))) return;
        try
        {
            await Host.RemoveAsync(entry);
            Feedback.Text = Loc.Text($"Удалён {entry.Id}", $"Deleted {entry.Id}");
        }
        catch (Exception ex) { Dialogs.Say(Loc.Text("Не удалось удалить плагин", "Could not delete plugin"), ex.Message); }
    }

    private void Toggle(PluginEntry entry)
    {
        try
        {
            if (entry.Session != null) Host.Disable(entry);
            else
            {
                var package = entry.Source ? entry.Compiled : new PluginPackage(entry.Folder);
                if (package == null) return;
                string warning = Loc.Text(
                    "Плагин получит права администратора, доступ к файлам и сети. Эта версия будет запускаться вместе с Aura.",
                    "The plugin will have administrator privileges and access to files and the network. This version will start with Aura.");
                if (Dialogs.Ask(Loc.Text($"Доверять плагину {entry.Id}?", $"Trust {entry.Id}?"),
                    $"{warning}\n\n{entry.Folder}\nSHA-256 · {package.Hash}", Loc.Text("Доверять и включить", "Trust and enable"))
                    && (!entry.Source || (entry.Compiled == package && Host.Entries.Contains(entry))))
                    Host.Enable(entry, package, remember: true);
            }
        }
        catch (Exception ex) { Dialogs.Say(Title, ex.GetBaseException().Message); }
        Render();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true, ArgumentList = { path } });
    }

    private void Folder_Click(object sender, RoutedEventArgs e)
    {
        try { OpenFolder(PluginHost.Root); }
        catch (Exception ex) { Dialogs.Say(Title, ex.Message); }
    }

    private void PreviewVisibility(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Image { DataContext: PluginSession session }) session.IsPreviewVisible = (bool)e.NewValue;
    }

    private void ScreenModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { DataContext: PluginSession session, SelectedIndex: 0 or 1 } choice)
            session.SetScreenMode(choice.SelectedIndex == 1);
    }

    private void Place_Click(object sender, RoutedEventArgs e)
    {
        var sessions = Host.Entries.Select(p => p.Session).OfType<PluginSession>().Where(p => p.CanPlace).ToArray();
        if (sessions.Length == 0)
        {
            Feedback.Text = Loc.Text("Включите плагин с оверлеем, чтобы настроить размещение.",
                                     "Enable a plugin with an overlay to arrange it.");
            return;
        }
        Feedback.Text = "";
        var selected = (sender as Button)?.DataContext as PluginSession;
        try { OverlayEditorWindow.Edit(Window.GetWindow(this), sessions, selected); }
        catch (Exception ex) { Dialogs.Say(Title, ex.Message); }
    }

    private void Prompt_Click(object sender, RoutedEventArgs e)
    {
        try { Copy(Prompt()); }
        catch (Exception ex) { Feedback.Text = ex.Message; }
    }

    private void Copy(string value)
    {
        try { Clipboard.SetText(value); Feedback.Text = Loc.Text("Скопировано в буфер обмена", "Copied to clipboard"); }
        catch (Exception ex) { Feedback.Text = ex.Message; }
    }

    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            PluginHost.InstallKeyframe(restore: true);
            Feedback.Text = Loc.Text("Keyframe снова в списке плагинов.", "Keyframe is back in the plugin list.");
            Refresh();
        }
        catch (Exception ex) { Dialogs.Say(Title, ex.Message); }
    }

    private void Create_Click(object sender, RoutedEventArgs e)
    {
        var id = Dialogs.Prompt(Loc.Text("Имя проекта латиницей", "Project name (Latin letters)"), "MyPlugin", Loc.Text("Создать", "Create"))?.Trim();
        if (id == null) return;
        try
        {
            string path = CreateProject(id);
            Feedback.Text = Loc.Text("Проект создан · ", "Project created · ") + path;
            OpenFolder(path);
        }
        catch (Exception ex) { Dialogs.Say(Loc.Text("Не удалось создать проект", "Could not create project"), ex.Message); }
    }

    internal static string CreateProject(string id)
    {
        if (!PluginPackage.ValidId(id))
            throw new ArgumentException(Loc.Text("Начните с латинской буквы. Допустимы цифры, точка, дефис и подчёркивание.", "Start with a Latin letter. Digits, dots, hyphens and underscores are allowed."));
        string path = Path.Combine(SettingsManager.Dir, "PluginProjects", id);
        if (Directory.Exists(path) || Directory.Exists(Path.Combine(PluginHost.Root, id)))
            throw new IOException(Loc.Text("Такое имя уже занято.", "This name is taken."));
        Directory.CreateDirectory(path);
        string template = Path.Combine(AppContext.BaseDirectory, "PluginTemplate");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Aura.PluginSdk.dll"), Path.Combine(path, "Aura.PluginSdk.dll"));
        File.Copy(Path.Combine(template, "ClipLog.csproj"), Path.Combine(path, id + ".csproj"));
        File.Copy(Path.Combine(template, "Plugin.cs"), Path.Combine(path, "Plugin.cs"));
        File.Copy(Path.Combine(template, "Api.cs"), Path.Combine(path, "Api.txt"));
        File.WriteAllText(Path.Combine(path, "README.md"), Loc.English ? $"""
            # {id}

            See Api.txt for the API and Plugin.cs for a working example.

            Build here using PowerShell and the .NET 10 SDK

                dotnet publish .\{id}.csproj -c Release -o ..\..\Plugins\{id}

            Open Plugins in Aura, refresh the list and enable {id}.
            To load a new build, disable and re-enable the plugin.
            Place all DLLs next to {id}.dll. Aura provides the shared SDK.
            Events and commands run on the UI thread. Register commands in Start.
            Store preferences in DataDirectory and cancel background tasks on Stopping.
            Plugins run with administrator privileges. Review all code and dependencies.
            """ : $"""
            # {id}

            API находится в Api.txt. В Plugin.cs лежит рабочий пример.

            Сборка из этой папки в PowerShell с установленным .NET 10 SDK

                dotnet publish .\{id}.csproj -c Release -o ..\..\Plugins\{id}

            В Aura откройте «Плагины», обновите список и включите {id}.
            Для замены сборки выключите плагин и включите снова.
            Все DLL должны лежать рядом с {id}.dll. Общий SDK предоставляет Aura.
            События и команды выполняются в UI-потоке. Регистрируйте команды в Start.
            Храните настройки в DataDirectory. Остановите фоновые задачи по Stopping.
            Плагин выполняется с правами администратора. Проверяйте весь код и зависимости.
            """);
        return path;
    }
}
