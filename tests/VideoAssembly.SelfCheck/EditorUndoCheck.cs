using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Aura.Core.Tools;
using Aura.Views;
using LibVLCSharp.Shared;
using Player = LibVLCSharp.Shared.MediaPlayer;

internal static partial class EditorIntegrityCheck
{
    private static void CheckUndo(string path)
    {
        Exception? error = null;
        var sta = new Thread(() =>
        {
            try { CheckUndoOnSta(path); }
            catch (Exception ex) { error = ex; }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (error is not null) throw new InvalidOperationException("Preview lifecycle", error);
    }

    private static void CheckUndoOnSta(string path)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var name in new[] { "Palette.Dark", "Icons", "Base", "Controls", "Clips" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri($"pack://application:,,,/Aura;component/Theme/{name}.xaml") });
        CheckReleasePlayback(path);
        var type = typeof(VideoAssemblyWindow);
        var window = (VideoAssemblyWindow)Activator.CreateInstance(type, true)!;
        T Get<T>(string field) => (T)type.GetField(field, hidden)!.GetValue(window)!;
        void Set(string field, object value) => type.GetField(field, hidden)!.SetValue(window, value);
        void Call(string method, params object?[] args) => type.GetMethod(method, hidden)!.Invoke(window, args);
        var parts = Get<ObservableCollection<VideoSegment>>("_segments");
        var selected = Get<Selector>("Segments");
        var audio = Get<List<(Player, Media, int)>>("_audioPlayers");
        var gate = Get<SemaphoreSlim>("_assemblyPlayback");
        using var engine = new LibVLC("--quiet", "--aout=dummy", "--no-video", "--no-osd");
        CheckUnavailableTrack(path, engine);
        Set("_assemblyPlayer", new Player(engine));
        var part = new VideoSegment(path, TimeSpan.Zero, TimeSpan.FromSeconds(4));
        Call("RememberAssembly");
        void Select()
        {
            Set("_changingAssembly", true);
            if (parts.Count == 0) parts.Add(part);
            selected.SelectedIndex = 0;
            Set("_changingAssembly", false);
            Set("_previewIndex", 0);
        }
        Select();
        foreach (string action in new[] { "UndoAssembly_Click", "Remove_Click", "AbortPreviewLoadAsync", "CloseAssemblyPreview" })
        {
            if (action == "CloseAssemblyPreview") CheckHistoryOnSta(window, part);
            if (action == "Remove_Click")
            {
                Call("RedoAssembly_Click", window, new RoutedEventArgs());
                Require(parts.Count == 1, "Redo did not restore the clip");
            }
            Select();
            Set("_wantAssemblyPlaying", true);
            var stopped = new HashSet<int>();
            for (int i = 0; i < 2; i++)
            {
                int track = i;
                var media = new Media(engine, new Uri(path));
                var player = new Player(engine);
                Require(player.SetAudioOutput("dummy"), "No dummy audio output");
                player.Stopped += (_, _) => { lock (stopped) stopped.Add(track); };
                audio.Add((player, media, i));
                Require(player.Play(media), "Could not start dummy playback");
            }
            Require(SpinWait.SpinUntil(() => audio.All(a => a.Item1.IsPlaying && a.Item1.Time > 100), 2000),
                "Synthetic playback did not start");
            int revision = Get<int>("_assemblyLoadRevision");
            // Hold the same gate as an in-flight asynchronous load. UI must detach immediately.
            gate.Wait();
            try
            {
                if (action == "AbortPreviewLoadAsync")
                {
                    // A load failure already owns the gate and must release all previously opened audio.
                    var abort = (Task)type.GetMethod(action, hidden)!.Invoke(window, null)!;
                    Require(abort.Wait(2500), "Failed load tried to acquire the playback gate twice");
                }
                else if (action == "CloseAssemblyPreview") Call(action);
                else Call(action, window, new RoutedEventArgs());
                Require(audio.Count == 0 && !Get<bool>("_wantAssemblyPlaying") && Get<int>("_previewIndex") == -1 &&
                    (action == "AbortPreviewLoadAsync" || Get<int>("_assemblyLoadRevision") > revision),
                    $"Stale preview state after {action}");
            }
            finally { gate.Release(); }
            Require(SpinWait.SpinUntil(() => { lock (stopped) return stopped.Count == 2; }, 2500),
                $"A dummy sound continued after {action}");
            Require(gate.Wait(2500), "Native playback disposal timed out");
            gate.Release();
        }
        object history = Get<object>("_assemblyHistory");
        Require((long)history.GetType().GetProperty("EstimatedBytes")!.GetValue(history)! == 0,
            "History survived closing the assembly");
        app.Shutdown();
        Console.WriteLine("PASS E-20: hidden WPF Undo, Redo, Delete, close, two stopped dummy players, busy playback gate");
        Console.WriteLine("PASS Q-09: failed preview releases earlier tracks while holding the playback gate");
    }

    private static void CheckReleasePlayback(string path)
    {
        string app = Path.Combine(Path.GetDirectoryName(path)!, "release-test");
        string assets = Directory.CreateDirectory(Path.Combine(app, "Assets")).FullName;
        string video = Path.Combine(assets, "whatsnew-1.0.mp4");
        string extra = Path.Combine(assets, "whatsnew-2.0.mp4");
        File.Copy(path, video);
        File.WriteAllText(extra, "extra");
        WhatsNewVideo.DeletePackagedVideos(app);
        Require(File.Exists(video) && File.Exists(extra), "Unverified assets were deleted");
        File.WriteAllText(Path.Combine(app, ".aura-package-files"), "Assets/whatsnew-1.0.mp4\n");
        Play(video, expectFinish: true);
        using (File.Open(video, FileMode.Open, FileAccess.Read, FileShare.None)) { }
        WhatsNewVideo.DeletePackagedVideos(app);
        Require(!File.Exists(video) && File.ReadAllText(extra) == "extra", "Package ownership ignored");
        Play(video, expectFinish: false);
        Console.WriteLine("PASS Q-08/D-05: offscreen VLC end/error, file unlocked, only packaged video deleted");

        static void Play(string video, bool expectFinish)
        {
            var dialog = WhatsNewVideo.Create(video, offscreenTest: true);
            var frame = new DispatcherFrame();
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            timeout.Tick += (_, _) => frame.Continue = false;
            dialog.Closed += (_, _) => frame.Continue = false;
            timeout.Start();
            try
            {
                dialog.Show();
                Dispatcher.PushFrame(frame);
            }
            finally { timeout.Stop(); }
            Require(!dialog.IsVisible && dialog.Tag is Task release && release.Wait(5000), "VLC release timed out");
            var progress = ((StackPanel)dialog.Content).Children.OfType<ProgressBar>().Single();
            Require((progress.Value == 1) == expectFinish, "Unexpected release preview result");
        }
    }

    private static void CheckUnavailableTrack(string path, LibVLC engine)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(ClipEditorWindow);
        var window = (ClipEditorWindow)ClipEditorWindow.CreateForSnapshot(path);
        T Get<T>(string field) => (T)type.GetField(field, hidden)!.GetValue(window)!;
        void Set(string field, object? value) => type.GetField(field, hidden)!.SetValue(window, value);
        using var player = new Player(engine);
        Require(player.SetAudioOutput("dummy"), "No dummy audio output");
        Set("_player", player);
        try
        {
            Set("_audioSelection", 7);
            type.GetMethod("ConfigureAudioChoices", hidden)!.Invoke(window, null);
            Require(Get<int>("_audioSelection") == 7 && Get<bool>("_previewTrackUnavailable"),
                "Preview silently changed an unavailable selection");
            Set("_audioTrackIds", new[] { 1, 2 });
            Set("_mixPreparation", Task.FromException(new InvalidDataException("Synthetic mix failure")));
            var choices = Get<ListBox>("AudioSegment");
            choices.Items.Add(new ListBoxItem { Tag = 0 });
            choices.Items.Add(new ListBoxItem { Tag = -1 });
            choices.SelectedIndex = 1;
            Require(Get<int>("_audioSelection") == -1 && choices.SelectedIndex == 1 && Get<bool>("_previewTrackUnavailable"),
                "Preview substituted the first track after a mix failure");
        }
        finally
        {
            Set("_player", null);
            type.GetMethod("DisposePlayer", hidden)!.Invoke(window, null);
        }
        Console.WriteLine("PASS E-17: missing selection and failed preview mix retain export intent");
    }

    private static void CheckHistoryOnSta(VideoAssemblyWindow window, VideoSegment part)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = window.GetType();
        var segments = type.GetField("_segments", hidden)!;
        var original = segments.GetValue(window);
        var bulk = new ObservableCollection<VideoSegment>(Enumerable.Repeat(part, 1000));
        var history = type.GetField("_assemblyHistory", hidden)!.GetValue(window)!;
        T Read<T>(string name) => (T)history.GetType().GetProperty(name)!.GetValue(history)!;
        void Clear() => history.GetType().GetMethod("Clear")!.Invoke(history, null);
        var remember = type.GetMethod("RememberAssembly", hidden)!;
        var audioEdit = type.GetMethod("RememberAudioEdit", hidden)!;
        segments.SetValue(window, bulk);
        try
        {
            Clear();
            remember.Invoke(window, null);
            long start = GC.GetTotalMemory(true);
            for (int i = 0; i < 5000; i++) remember.Invoke(window, null);
            Require(Read<int>("UndoCount") == 1, "Identical snapshots accumulated in history");
            long unchanged = GC.GetTotalMemory(true) - start;
            for (int i = 0; i < 5000; i++)
            {
                bulk[i % bulk.Count] = part with { Start = TimeSpan.FromTicks(i + 1) };
                remember.Invoke(window, null);
            }
            long changed = GC.GetTotalMemory(true) - start;
            int count = Read<int>("UndoCount");
            long bytes = Read<long>("EstimatedBytes");
            Require(count is > 1 and <= 128 && bytes <= 32 * 1024 * 1024, "History exceeded its limits");
            Clear();
            for (int i = 0; i < 20; i++)
            {
                bulk[0] = part with { Start = TimeSpan.FromTicks(i + 1) };
                audioEdit.Invoke(window, [0, 0, 1d, i != 0]);
            }
            Require(Read<int>("UndoCount") == 1, "Dragging the same audio control stored multiple states");
            Console.WriteLine($"PASS M-10: 1000 parts, 5000 identical + 5000 changed snapshots, count={count}, " +
                $"charged={bytes}, retained deltas={unchanged}/{changed}, 20 coalesced audio edits");
        }
        finally { segments.SetValue(window, original); }
    }
}
