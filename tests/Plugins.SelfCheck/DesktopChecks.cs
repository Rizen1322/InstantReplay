using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Aura;
using Aura.Core.Hardware;
using Aura.Core.Plugins;
using Aura.Core.Settings;
using Aura.Core.SystemIntegration;
using Aura.PluginSdk;
using Aura.Views;

internal static partial class Program
{
    private sealed class ActivityPage : PageBase
    {
        public override string Title => "";
        internal int Opened, Hidden;
        public override void OnShown() => Opened++;
        public override void OnHidden() => Hidden++;
    }

    private static void TestPageActivity()
    {
        Check(!App.StartInTray([], false, true), "Manual launch should open a window");
        Check(!App.StartInTray(["--autostart"], false, false), "Autostart preference ignored");
        Check(App.StartInTray(["--autostart"], false, true), "Autostart opened an unused window");
        Check(App.StartInTray(["--minimized"], false, false), "Legacy tray switch ignored");
        Check(!App.StartInTray(["--minimized"], true, true), "Development launch hidden");
        var now = DateTime.UtcNow;
        Check(MainWindow.RecordingTime(now.AddHours(-25), TimeSpan.FromSeconds(15), now) == "25:00:00",
            "The main window reset elapsed time to its own age or the latest part");
        Check(MainWindow.RecordingTime(now.AddMinutes(2), TimeSpan.FromSeconds(15), now) == "0:15",
            "Clock adjustment displayed negative recording time");

        var page = new ActivityPage();
        for (int i = 1; i <= 20; i++)
        {
            page.SetActive(false);
            page.SetActive(true);
            page.SetActive(true);   // Loaded and IsVisibleChanged can both fire.
            Check(page.IsPageActive && page.Opened == i && page.Hidden == i - 1, "Duplicate page subscription");
            page.SetActive(false);
            page.SetActive(false);  // Minimize, hide, navigate away or close.
            Check(!page.IsPageActive && page.Hidden == i, "Page left active");
        }
        Console.WriteLine("PASS: tray startup policy and repeated page activation");
    }

    private static void TestSettingsRouting()
    {
        const string plugin = """
            public sealed class LanguagePlugin : IAuraPlugin
            {
                private IAuraContext _context;
                public string Name => _context.Language;
                public string Description => "version-" + _context.Language;
                public void Start(IAuraContext context) => _context = context;
                public void Dispose() { }
            }
            """;
        Loc.Lang = AppLanguage.Ru;
        using var session = new PluginSession("Language.cs", () => { });
        session.Start(PluginCompiler.Compile("Language.cs", System.Text.Encoding.UTF8.GetBytes(plugin), default));
        var details = new List<string?>();
        int changes = 0;
        void Publish(AuraEvent message)
        {
            details.Add(message.Detail);
            session.Dispatch(message);
        }
        void Apply(string group, AppSettings settings) =>
            App.ApplyInterfaceSettings(group, settings, Publish, () => changes++);
        var profile = new AppSettings { Theme = AppTheme.Dark, Language = AppLanguage.En };
        Apply("", profile);
        Check(details.SequenceEqual(["", "language"]) && changes == 1 && session.Name == "en" &&
            session.Description == "version-en", "Reset did not update existing plugin metadata");
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        var dark = dictionaries[0];
        details.Clear();
        Apply("", profile);
        Apply("language", profile);
        Check(details.SequenceEqual([""]) && changes == 1 && ReferenceEquals(dark, dictionaries[0]),
            "Unchanged language or palette was reapplied");

        int ArchiveLabels()
        {
            var scroll = Dialogs.ChangelogBody([
                new("3.2.0", "new", []), new("3.1.1", "архив", []), new("2.0.0", "архив", [])
            ], Application.Current);
            return ((StackPanel)scroll.Content).Children.OfType<TextBlock>()
                .Count(text => text.Text.Contains("Russian only"));
        }
        Check(ArchiveLabels() == 1, "Historic notes need one visible language notice");
        profile.Language = AppLanguage.Ru;
        Apply("", profile);
        Check(session.Name == "ru" && session.Description == "version-ru" && changes == 2 && ArchiveLabels() == 0,
            "Reverse language reset failed");
        profile.Theme = AppTheme.Light;
        Apply("ui", profile);
        Check(!ReferenceEquals(dark, dictionaries[0]), "Changed palette was ignored");
        App.ApplyTheme(AppTheme.Dark);

        var settings = Services.Settings;
        Check(settings.Isolated, "Settings check requires an isolated directory");
        settings.Current.SaveRootPath = settings.Current.ScreenshotFolder = SettingsManager.Dir;
        using var release = new ManualResetEventSlim();
        int reads = 0, frames = 0;
        var page = new AppSettingsPage(() =>
        {
            Interlocked.Increment(ref reads);
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return 0;
        }, () => { frames++; return new DrawingImage(); });
        var label = (TextBlock)page.FindName("ThumbCacheSize");
        var context = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            page.SetActive(true);
            page.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            page.SetActive(false);
            page.SetActive(true);
            release.Set();
            PumpUntil(() => label.Text == "кэш пуст");
            Check(reads == 1 && frames == 2, "Repeated page events started duplicate scans");
            page.SetActive(false);
            page.SetActive(true);
            PumpUntil(() => label.Text == "кэш пуст");
            Check(reads == 2 && frames == 3, "A new page visit did not refresh the cache size");
        }
        finally { SynchronizationContext.SetSynchronizationContext(context); }
        var slider = (Slider)page.FindName("Duration");
        var groups = new List<string>();
        settings.Changed += groups.Add;
        try { for (int i = 2; i <= 10; i++) slider.Value = i; }
        finally { settings.Changed -= groups.Add; page.SetActive(false); }
        Check(groups.Count == 9 && groups.All(group => group == "notifications") &&
            settings.Current.NotificationDurationSeconds == 10 && settings.FlushDeferred(),
            "Notification slider triggered a global UI rebuild or lost the last value");
        foreach (int value in new[] { 1, 160, 200 })
        {
            session.SetVideo(60, value);
            Check(settings.Current.BitrateMbps == value, "Plugin and settings bitrate limits differ");
        }
        foreach (int value in new[] { 0, 201 })
        {
            try { session.SetVideo(60, value); }
            catch (ArgumentOutOfRangeException) { continue; }
            throw new Exception("Invalid bitrate accepted");
        }
        Console.WriteLine("PASS: isolated notification updates, theme reuse, live plugin language reset and archive label");
    }

    private sealed class FakeDriverRequests : HttpMessageHandler
    {
        internal bool Timeout;
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (Timeout) throw new TaskCanceledException("Synthetic network timeout");
            string json = request.RequestUri!.Host.StartsWith("raw.", StringComparison.Ordinal)
                ? """{"desktop":{"GeForce RTX 3070":933}}"""
                : """{"IDS":[{"downloadInfo":{"Version":"567.10","DownloadURL":"https://download.nvidia.com/driver.exe"}}]}""";
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(json) });
        }
    }

    private static void TestDriverPage()
    {
        using var requests = new FakeDriverRequests();
        using var http = new HttpClient(requests);
        var service = new NvidiaDriverService(http, TimeSpan.Zero);
        var page = new SystemPage();
        var gpu = new GpuInfo("NVIDIA GeForce RTX 3070", "32.0.15.6603", "");
        var download = (Button)page.FindName("DownloadDriverButton");
        var pill = (FrameworkElement)page.FindName("DriverPill");
        var status = (TextBlock)page.FindName("DriverStatus");
        string CheckStatus()
        {
            var task = page.CheckDriverAsync(service, () => gpu);
            if (!task.IsCompleted) PumpUntil(() => task.IsCompleted);
            task.GetAwaiter().GetResult();
            Check(((Button)page.FindName("DriverButton")).IsEnabled, "Driver check stayed disabled");
            return status.Text;
        }
        Check(CheckStatus().Contains("567.10") && download.Visibility == Visibility.Visible &&
            pill.Visibility == Visibility.Visible, "Valid update not displayed");
        requests.Timeout = true;
        Check(CheckStatus().Contains("вовремя") && download.Visibility == Visibility.Collapsed &&
            pill.Visibility == Visibility.Collapsed, "Timeout retained a stale download or indicated no GPU");
        int attempts = requests.Calls;
        gpu = gpu with { Name = "AMD Radeon" };
        Check(CheckStatus().Contains("только для") && requests.Calls == attempts &&
            download.Visibility == Visibility.Collapsed, "Unsupported GPU sent a request or displayed stale data");
        Console.WriteLine("PASS: NVIDIA update, timeout, hidden stale link and unsupported GPU");
    }

    private static void TestHardwareCoalescing()
    {
        using var gate = new ManualResetEventSlim();
        int calls = 0;
        HardwareInfo Collect()
        {
            Interlocked.Increment(ref calls);
            if (!gate.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return new("CPU", 1, 2, [], "RAM", [], "", "", "");
        }
        var requests = Enumerable.Range(0, 20).Select(_ => HardwareInfoService.CollectAsync(Collect)).ToArray();
        gate.Set();
        Task.WhenAll(requests).GetAwaiter().GetResult();
        Check(calls == 1 && requests.Distinct().Count() == 1, "Duplicate simultaneous hardware probes");
        HardwareInfoService.CollectAsync(Collect).GetAwaiter().GetResult();
        Check(calls == 2, "Later visits should refresh hardware");
        Console.WriteLine("PASS: one pending hardware probe and a fresh result after completion");
    }
}
