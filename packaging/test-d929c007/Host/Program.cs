using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using Aura.Core.Settings;
using Aura.Core.SystemIntegration;

internal static class Program
{
    private const string Edition = "Aura Test d929c007";
    private static readonly string Profile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuraTest-d929c007");
    private static readonly string Logs = Path.Combine(Profile, "logs");

    [STAThread]
    private static int Main(string[] args)
    {
        bool layout = args.Contains("--snapshot") || args.Contains("--check-layout");
        bool helper = args is ["--capture-host", _] or ["--dump", _, _];
        try
        {
            Environment.SetEnvironmentVariable("AURA_LOG_DIR", Logs);
            Environment.SetEnvironmentVariable("AURA_DATA_DIR", Profile);
            if (helper) { RunAura(); return 0; }

            // Always supply the real --dev/--data-dir arguments. The app intentionally
            // checks command line arguments before touching the Windows startup task.
            string[] launch = ["--dev", "--data-dir", Profile];
            string[] visual = [..launch, "--snapshot", Path.Combine(Profile, "layout.png"), "--page", "app"];
            if (args.Length == 0 || args is ["--check-layout"])
            {
                var info = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory,
                    RedirectStandardError = layout
                };
                foreach (string arg in layout ? visual : launch) info.ArgumentList.Add(arg);
                using var child = Process.Start(info) ?? throw new IOException("Не удалось запустить Aura Test.");
                if (!layout) return 0;
                var errors = child.StandardError.ReadToEndAsync();
                if (!child.WaitForExit(60000)) return 30;
                if (child.ExitCode != 0) Console.Error.Write(errors.GetAwaiter().GetResult());
                return child.ExitCode;
            }
            if (!args.SequenceEqual(layout ? visual : launch)) return 2;

            // Stock Aura holds this mutex, --dev additionally holds the .dev mutex.
            // The two editions cannot start a capture pipeline at the same time.
            using var instance = AppSignals.CreateMutex(@"Global\Aura.SingleInstance", out bool first);
            bool devRunning = Mutex.TryOpenExisting(@"Global\Aura.SingleInstance.dev", out var other);
            other?.Dispose();
            if (!first || devRunning)
            {
                if (!layout)
                    MessageBox.Show("Сначала заверши запись и выйди из Aura через значок в трее.", Edition);
                return 21;
            }
            PrepareProfile();
            RunAura();
            return 0;
        }
        catch (Exception ex)
        {
            if (!layout && !helper) MessageBox.Show(ex.GetBaseException().Message, Edition, MessageBoxButton.OK, MessageBoxImage.Error);
            else Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void PrepareProfile()
    {
        if (SettingsManager.Dir != Profile) throw new InvalidOperationException("Профиль тестовой версии недоступен.");
        string clips = Path.Combine(Profile, "Clips"), shots = Path.Combine(Profile, "Shots");
        foreach (string path in new[] { Profile, Logs, clips, shots, Path.Combine(Profile,"ReplayBuffer") })
        {
            var dir = Directory.CreateDirectory(path);
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException($"Убери ссылку из тестовой папки {dir.Name}.");
        }
        string pathJson = Path.Combine(Profile, "settings.json");
        var opts = new JsonSerializerOptions { WriteIndented = true, Converters = {new JsonStringEnumConverter()} };
        // Do not read any installed profile. Keep the user's test video settings.
        var s = new AppSettings { CaptureMicrophone = false, CaptureGameAudio = false };
        if (File.Exists(pathJson))
        {
            if ((File.GetAttributes(pathJson) & FileAttributes.ReparsePoint) != 0) throw new IOException("Недопустимая ссылка на настройки.");
            s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(pathJson), opts)
                ?? throw new InvalidDataException("Тестовый профиль повреждён.");
        }
        s.AutoStartWithWindows = s.AutoStartReplayBuffer = s.CheckForUpdates = s.CheckNvidiaDriver = false;
        s.BorderlessPermissionAsked = true;
        s.SaveRootPath = clips;
        s.ScreenshotFolder = shots;
        string tmp = Path.Combine(Profile, Guid.NewGuid().ToString("N") + ".tmp");
        using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            JsonSerializer.Serialize(stream, s, opts);
        File.Move(tmp, pathJson, true);
    }

    // The original WPF entry point, resources, encoder, and all native binaries
    // come from the pinned release-mode publish. No code changes inside Aura.dll.
    private static void RunAura()
    {
        // A managed host has its own non-null entry assembly. WPF disallows
        // replacing ResourceAssembly in that case. Select the actual application
        // via the .NET host API before WPF resolves the first pack URI.
        System.Reflection.Assembly.SetEntryAssembly(typeof(Aura.App).Assembly);
        if (Application.ResourceAssembly != typeof(Aura.App).Assembly)
            throw new InvalidOperationException("Не удалось открыть ресурсы Aura.");
        EventManager.RegisterClassHandler(typeof(Aura.MainWindow), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                var window = (Window)sender;
                window.Title = Edition;
                if (window.FindName("Brand") is StackPanel brand)
                    foreach (var text in brand.Children.OfType<TextBlock>()) { text.Text = "Aura Test"; text.ToolTip = Edition; }
            }));
        EventManager.RegisterClassHandler(typeof(Aura.Views.AppSettingsPage), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                var page = (FrameworkElement)sender;
                foreach (var name in new[]{"AutoStart","StartInTray","AutoBuffer","CheckButton","InstallButton","CheckUpdates","DriverWatch"})
                    if (page.FindName(name) is FrameworkElement control) Lock(control);
                // The last maintenance button is Reset, whose production defaults
                // include the real Videos folder. Identify it by its warning brush.
                foreach (var b in Descendants<Button>(page))
                    if (b.Content is Grid g && g.Children.OfType<TextBlock>().Any(t => t.Text == "Сбросить все настройки" ||
                        t.Foreground == page.TryFindResource("RecBrush"))) Lock(b);
            }));
        EventManager.RegisterClassHandler(typeof(Aura.Views.FilesPage), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                // Only the two folder pickers are direct children of those panels.
                var page = (FrameworkElement)sender;
                foreach (var name in new[]{"PathText","ShotsPathText"})
                    if (page.FindName(name) is FrameworkElement text)
                        for (FrameworkElement? p = text; p != null; p = p.Parent as FrameworkElement)
                            if (p is Grid row && row.ColumnDefinitions.Count == 3)
                            {
                                foreach (var button in Descendants<Button>(row))
                                    if (button.Height == 32 && button.Margin.Right == 0) Lock(button);
                                break;
                            }
            }));
        Aura.App.Main();
    }

    private static void Lock(FrameworkElement c)
    {
        c.IsEnabled = false;
        c.ToolTip = "В тестовой версии этот параметр закреплён.";
        ToolTipService.SetShowOnDisabled(c, true);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (object o in LogicalTreeHelper.GetChildren(root))
            if (o is DependencyObject child)
            {
                if (child is T element) yield return element;
                foreach (var next in Descendants<T>(child)) yield return next;
            }
    }
}
