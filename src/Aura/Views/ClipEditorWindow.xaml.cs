using Aura.Core.Settings;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Aura.Core.Library;
using Aura.Core.Logging;
using Aura.Core.Tools;
using LibVLCSharp.Shared;
using VlcMedia = LibVLCSharp.Shared.Media;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace Aura.Views;

/// <summary>
/// Встроенный монтажный стол: LibVLC отвечает только за самодостаточный
/// предпросмотр, а экспорт остаётся отдельной транзакцией и не меняет исходник.
/// </summary>
public partial class ClipEditorWindow : Window
{
    private const double MinimumSelectionSeconds = 0.05;
    private double _fps = 60;
    private TimeSpan CurrentFrameStep => TimeSpan.FromSeconds(1.0 / _fps);

    private readonly ClipItem _item;
    private readonly DispatcherTimer _timer;
    private LibVLC? _libVlc;
    private VlcMediaPlayer? _player;
    private VlcMedia? _media;
    private int[] _audioTrackIds = [];
    // Общий MP4 с отдельной дорожкой «Вместе» для точной перемотки в одном плеере.
    private PreviewMixInput? _mixInput;
    private int? _mixTrackId;

    /// <summary>Файл уже переоткрыт вместе со сведённым звуком.</summary>
    private bool _mixAttached;

    /// <summary>Подготовка сведённого звука и переоткрытие файла с ним — один раз.</summary>
    private Task? _mixPreparation;

    /// <summary>
    /// Куда вернуться после переоткрытия файла: позиция и играло ли видео.
    /// null — переоткрытия сейчас нет.
    /// </summary>
    private (long TimeMs, bool Playing)? _reopenRestore;

    /// <summary>
    /// Завершается, когда после переоткрытия найден номер сведённой дорожки (или
    /// искать перестали). Без него подготовка заканчивалась раньше, чем LibVLC
    /// показывал дорожку, и выбор «Вместе» видел пустой номер.
    /// </summary>
    private readonly TaskCompletionSource _mixTrackSearch =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    // -1 = свести все дорожки, 0..N = оставить одну дорожку.
    private int _audioSelection = -1;
    private bool _previewTrackUnavailable;
    private double _durationSeconds;
    private double _startSeconds;
    private double _endSeconds;
    private bool _pauseOnFirstFrame = true;
    private volatile bool _suppressAudioUntilPlay = true;
    private bool _isMuted;
    private bool _disposed;
    private bool _audioConfigured;
    private bool _scrubbing;
    private string? _savedPath;
    private long _fileBytes;
    private CancellationTokenSource? _exportCancellation;
    private readonly CancellationTokenSource _previewMixCancellation = new();
    private Task? _mixGenerationTask;
    private string? _mixedAudioPath;
    private string? _ffmpeg;

    private ClipEditorWindow(ClipItem item)
    {
        _item = item;
        InitializeComponent();
        VideoFileDrop.Attach(this, paths =>
        {
            if (_exportCancellation is not null || _selectForAssembly) return;
            var segments = SelectedSegments();
            _player?.SetPause(true);
            Close();
            VideoAssemblyWindow.ShowSegments(segments, paths);
        });
        _volume = Services.Settings.Current.EditorVolumePercent;
        VolumeSlider.Value = _volume;
        ShowVolume();
        FileNameText.Text = item.FileName;

        _ffmpeg = Ffmpeg.Find(Services.Settings.Current.FfmpegPath, Services.Settings.Current.LosslessCutPath);
        ExportHint.Text = DefaultHint();
        _fileBytes = item.SizeBytes;

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += Timer_Tick;
        Loaded += Window_Loaded;
        Activated += (_, _) => RepaintPausedFrame();
        StateChanged += (_, _) => { if (WindowState != WindowState.Minimized) RepaintPausedFrame(); };
        Closed += (_, _) =>
        {
            DisposePlayer();
            // Громкость запоминаем при закрытии, а не на каждом шаге ползунка:
            // запись настроек на диск на каждое движение мыши ни к чему.
            if (_volume != Services.Settings.Current.EditorVolumePercent)
                Services.Settings.Update(s => s.EditorVolumePercent = _volume, "editor");
        };
    }

    /// <summary>Окно без показа: для снимка вёрстки в режиме --dev.</summary>
    internal static Window CreateForSnapshot(string path) =>
        new ClipEditorWindow(new ClipItem(path, Path.GetDirectoryName(path) ?? "")) { _snapshotOnly = true };

    /// <summary>
    /// Проверка в --dev: редактор за пределами экрана без звука. Щелчок по шкале
    /// сразу после открытия, потом перемотки на паузе. После каждой снимается
    /// кадр, который реально на экране (TakeSnapshot), чтобы было видно, обновился ли он.
    /// </summary>
    internal static void RunSeekSelfTest(string path, string outDir)
    {
        var w = new ClipEditorWindow(new ClipItem(path, Path.GetDirectoryName(path) ?? ""))
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -30000, Top = -30000, ShowActivated = false
        };
        w._isMuted = true;
        if (Environment.GetEnvironmentVariable("AURA_TEST_SCREEN") == "1")
        {
            w.Left = 10;
            w.Top = 10;
            w.Topmost = true;
            w.Loaded += async (_, _) => await w.RunVisibleResumeTestAsync(outDir);
            w.ShowDialog();
            return;
        }
        w.Loaded += async (_, _) =>
        {
            // Щелчок по шкале, пока файл ещё открывается
            for (int i = 0; i < 100 && (w._player is null || w._durationSeconds <= 0); i++) await Task.Delay(50);
            w.Seek(8);
            for (int i = 0; i < 100 && (w._pauseOnFirstFrame || w._player is null); i++) await Task.Delay(100);
            await Task.Delay(800);
            double[] points = [8, 3, 12, 17, 5];
            for (int i = 0; i < points.Length; i++)
            {
                if (i > 0) w.Seek(points[i]);
                await Task.Delay(700);
                await SaveFrameAsync($"seek_{i}_{points[i]:00}.png");
                Log.Info("SelfTest", $"перемотка на {points[i]} с: плеер на {w.CurrentSeconds:F2} с, играет {w._player?.IsPlaying}");
            }
            async Task SaveFrameAsync(string name)
            {
                for (int i = 0; i < 100 && (w._readingStill || w._pendingSeek != null); i++) await Task.Delay(50);
                if (w.PausedFrame.Source is not System.Windows.Media.Imaging.BitmapSource frame)
                {
                    w._player?.TakeSnapshot(0, Path.Combine(outDir, name), 480, 270);
                    return;
                }
                var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(frame));
                using var file = File.Create(Path.Combine(outDir, name));
                png.Save(file);
            }
            // Серия шагов внутри одной группы кадров и возврат назад.
            w.Seek(5.45);
            for (int i = 0; i < 7; i++)
            {
                if (i > 0) w.Step(i < 4 ? w.CurrentFrameStep : -w.CurrentFrameStep);
                await SaveFrameAsync($"step_{i}.png");
            }
            // Несколько нажатий быстрее интервала перемотки. Ожидаем ещё три кадра.
            for (int i = 0; i < 3; i++) w.Step(w.CurrentFrameStep);
            await SaveFrameAsync("burst.png");
            // Имитируем отставание декодера от стоп-кадра и Play сразу после серии шагов.
            foreach (bool stale in new[] { true, false })
            {
                if (w._player is not { } player) break;
                if (player.IsPlaying)
                {
                    w.TogglePlayback();
                    await Task.Delay(350);
                }
                for (int i = 0; i < 12; i++) w.Step(stale ? w.CurrentFrameStep : -w.CurrentFrameStep);
                double target = w.LogicalSeconds;
                if (stale)
                {
                    await SaveFrameAsync("before-play.png");
                    player.Time = (long)((target - 1) * 1000);
                    await Task.Delay(500);
                }
                double before = w.CurrentSeconds;
                w.TogglePlayback();
                double earliest = double.MaxValue;
                for (int i = 0; i < 12; i++)
                {
                    await Task.Delay(100);
                    if (w.PausedFrame.Source == null) earliest = Math.Min(earliest, w.CurrentSeconds);
                }
                bool ok = player.IsPlaying && earliest >= target - .05 && earliest < target + .9 &&
                          w.CurrentSeconds > target + .25 && w.PausedFrame.Source == null;
                Log.Info("SelfTest", $"Play {(ok ? "OK" : "FAIL")}: до {before:F3}, цель {target:F3}, минимум {earliest:F3}, итог {w.CurrentSeconds:F3}");
            }
            if (w._player?.IsPlaying == true) w.TogglePlayback();
            await Task.Delay(350);
            // Воспроизведение: сторож предпросмотра не должен сработать зря
            w.Seek(2);
            w.TogglePlayback();
            for (int i = 0; i < 4; i++)
            {
                await Task.Delay(1000);
                var st = w._media?.Statistics;
                Log.Info("SelfTest", $"играет {w._player?.IsPlaying} на {w.CurrentSeconds:F2} с, показано кадров {st?.DisplayedPictures}");
            }
            w.Close();
        };
        w.ShowDialog();
    }

    // Сценарий с видимым окном для tests/EditorResume. Считываем изображение
    // отдельно от контроллера, в том числе когда UI ждёт ответ LibVLC.
    private async Task RunVisibleResumeTestAsync(string outDir)
    {
        using var log = new StreamWriter(Path.Combine(outDir, "actions.csv")) { AutoFlush = true };
        void Mark(string action) => log.WriteLine(FormattableString.Invariant(
            $"{Environment.TickCount64},{action},{LogicalSeconds:F6},{CurrentSeconds:F6}"));
        try
        {
            for (int i = 0; i < 150 && (_player == null || _pauseOnFirstFrame || _durationSeconds <= 0); i++)
                await Task.Delay(100);
            await Task.Delay(500);
            var center = Preview.PointToScreen(new Point(Preview.ActualWidth / 2, Preview.ActualHeight / 2));
            var width = Math.Min(Preview.ActualWidth, Preview.ActualHeight * 16 / 9)
                * VisualTreeHelper.GetDpi(Preview).DpiScaleX;
            File.WriteAllText(Path.Combine(outDir, "screen.txt"), $"{(int)center.X} {(int)center.Y} {(int)width}");
            await Task.Delay(500);
            Mark($"mix-{_mixTrackId}-active-{_player?.AudioTrack}");
            Seek(3);
            await Task.Delay(1000);
            TogglePlayback();
            foreach (int steps in new[] { 8, -8, 3, -3, 15, -15 })
            {
                await Task.Delay(1250 + steps * 11);
                TogglePlayback();
                await Task.Delay(350);
                Mark("pause");
                for (int i = 0; i < Math.Abs(steps); i++)
                {
                    Step(steps > 0 ? CurrentFrameStep : -CurrentFrameStep);
                    if (Math.Abs(steps) == 3) await Task.Delay(450);
                }
                for (int i = 0; i < 100 && (_readingStill || _pendingSeek != null); i++) await Task.Delay(50);
                await Task.Delay(250);
                Mark($"play{steps}");
                TogglePlayback();
                await Task.Delay(100);
                Mark("after100");
                await Task.Delay(400);
                Mark("after500");
            }
            await Task.Delay(500);
            Mark("end");
        }
        finally { Close(); }
    }

    /// <summary>Снимок вёрстки: плеер не поднимаем, чтобы не играл звук.</summary>
    private bool _snapshotOnly;

    public static void ShowFor(ClipItem item)
    {
        var window = new ClipEditorWindow(item);
        var owner = Application.Current?.Windows.OfType<MainWindow>().FirstOrDefault(w => w.IsVisible);
        if (owner is not null) window.Owner = owner;
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.ShowInTaskbar = true;
        }
        window.ShowDialog();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_snapshotOnly) { _durationSeconds = 185; _endSeconds = 125; _startSeconds = 40; UpdatePreviewTime(74);
            _ = Dispatcher.BeginInvoke(() => { BuildRuler(); UpdateTimelineVisuals(); _ = BuildFilmstripAsync(); }, DispatcherPriority.Loaded); return; }
        Log.Info("Editor", $"Открываю {Path.GetFileName(_item.FullPath)}");
        try
        {
            // VideoLAN.LibVLC.Windows кладёт native runtime рядом с приложением;
            // Initialize находит его сам. Загрузка сотен codec plugins бывает
            // ощутимой на первом старте, поэтому она не должна блокировать WPF.
            var created = await Task.Run(() =>
            {
                LibVLCSharp.Shared.Core.Initialize();
                // Ресемплер задаём явно. Если частота устройства не 48 кГц (гарнитуры
                // часто работают на 44,1 кГц), VLC пересчитывает звук сам. В сборке
                // VideoLAN.LibVLC.Windows нет soxr, и по умолчанию берётся «ugly»:
                // искажения около −26 дБ и зеркальные частоты, звук «как у робота».
                // С speex тот же тест даёт −59 дБ, как без пересчёта.
                // --no-avcodec-hurry-up: при отставании декодер иначе пропускает
                // работу над кадрами, и после частых перемоток картинка идёт кашей
                var engine = new LibVLC("--no-video-title-show", "--quiet", "--aout=directsound",
                    "--audio-resampler=speex_resampler", "--no-avcodec-hurry-up");
                // При возобновлении DXVA может вернуть старый кадр паузы даже после
                // точного seek. Для предпросмотра в редакторе используем программный декодер.
                var player = new VlcMediaPlayer(engine) { EnableHardwareDecoding = false };
                // Keep this window's mute/volume independent of the montage's audio players.
                if (!player.SetAudioOutput("directsound")) { player.Dispose(); engine.Dispose(); throw new InvalidOperationException(Loc.Text("Не удалось открыть независимый вывод звука.", "Could not open a separate audio output.")); }
                var media = CreateMedia(engine, startPaused: true);
                return (engine, player, media);
            });

            if (_disposed)
            {
                created.media.Dispose(); created.player.Dispose(); created.engine.Dispose();
                return;
            }

            (_libVlc, _player, _media) = created;
            _player.LengthChanged += Player_LengthChanged;
            _player.EncounteredError += Player_EncounteredError;
            _player.Playing += Player_Playing;
            _player.TimeChanged += (_, e) => _clockSample = new(e.Time, System.Diagnostics.Stopwatch.GetTimestamp());
            _player.Paused += Player_Paused;
            _player.EndReached += Player_EndReached;
            Preview.MediaPlayer = _player;

            _suppressAudioUntilPlay = true;
            ApplyMuteState();
            if (!_player.Play(_media)) throw new InvalidOperationException(Loc.Text("LibVLC не принял файл", "LibVLC rejected this file"));
            _timer.Start();
            Log.Info("Editor", "LibVLC запущен, жду первый кадр");
        }
        catch (Exception ex)
        {
            Log.Error("Editor", ex);
            ShowPreviewError(ex.Message);
        }
    }

    private void Player_LengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e) =>
        Dispatcher.BeginInvoke(() => ConfigureTimeline(Math.Max(0, e.Length / 1000.0)));

    private void Player_EncounteredError(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => ShowPreviewError(Loc.Text("LibVLC не смог декодировать этот файл.", "LibVLC could not decode this file.")));

    private VlcMedia CreateMedia(LibVLC engine, bool startPaused, double? startSeconds = null, bool attachMix = false)
    {
        var media = attachMix && _mixInput != null
            ? new VlcMedia(engine, _mixInput)
            : new VlcMedia(engine, new Uri(_item.FullPath));
        if (attachMix && _mixInput == null && _mixedAudioPath is not null && File.Exists(_mixedAudioPath) &&
            !media.AddSlave(MediaSlaveType.Audio, 4, new Uri(_mixedAudioPath).AbsoluteUri))
        {
            media.Dispose();
            throw new InvalidOperationException(Loc.Text("Не удалось подключить сведённую дорожку.", "Could not attach the mixed track."));
        }
        if (startPaused) media.AddOption(":start-paused");
        if (startSeconds is > 0.05)
            media.AddOption($":start-time={startSeconds.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}");
        return media;
    }

    private void ReadVideoFps()
    {
        if (_media?.Tracks is not { } mediaTracks) return;
        foreach (var t in mediaTracks)
        {
            if (t.TrackType == TrackType.Video && t.Data.Video.FrameRateDen > 0 && t.Data.Video.FrameRateNum > 0)
            {
                _fps = Math.Clamp((double)t.Data.Video.FrameRateNum / t.Data.Video.FrameRateDen, 1, 240);
                break;
            }
        }
    }

    private void Player_Playing(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        PreviewLoading.Visibility = Visibility.Collapsed;
        if (_seekWhenPlaying is { } restartAt && _player is not null)
        {
            _seekWhenPlaying = null;
            _player.Time = (long)Math.Round(restartAt * 1000);
            _seekTick = Environment.TickCount64;
        }
        if (_reopenRestore is { } restore)
        {
            // Файл только что переоткрыт со сведённым звуком: возвращаем позицию и
            // состояние. Перемотка на паузе у подключённой к файлу дорожки безопасна.
            _reopenRestore = null;
            if (_player is null) return;
            if (restore.Playing)
            {
                _suppressAudioUntilPlay = false;
                ApplyMuteState();
                if (Math.Abs(_player.Time - restore.TimeMs) > 80) _player.Time = restore.TimeMs;
                SetPlayIcon(playing: true);
            }
            else
            {
                _suppressAudioUntilPlay = true;
                ApplyMuteState();
                if (Math.Abs(_player.Time - restore.TimeMs) > 80) _player.Time = restore.TimeMs;
                _player.SetPause(true);
                SetPlayIcon(playing: false);
            }
            _ = FindMixTrackAsync();
            return;
        }
        ConfigureAudioChoices();
        ReadVideoFps();
        if (_pauseOnFirstFrame)
        {
            _pauseOnFirstFrame = false;
            // Щелчок по шкале, пока файл открывался: перемотаем, когда пауза
            // действительно наступит (Player_Paused). SetPause асинхронная, и
            // перемотка сразу за ней иногда терялась: плеер оставался на нуле.
            _seekAfterFirstPause = _pendingSeek;
            _pendingSeek = null;
            _suppressAudioUntilPlay = true;
            ApplyMuteState();
            _player?.SetPause(true);
            SetPlayIcon(playing: false);
            return;
        }
        _suppressAudioUntilPlay = false;
        ApplyMuteState();
        SetPlayIcon(playing: true);
    });

    private double? _seekAfterFirstPause;

    private void Player_Paused(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            PreviewLoading.Visibility = Visibility.Collapsed;
            if (_reopenRestore is { Playing: false } restore)
            {
                _reopenRestore = null;
                if (_player is not null && Math.Abs(_player.Time - restore.TimeMs) > 80)
                    _player.Time = restore.TimeMs;
                _ = FindMixTrackAsync();
            }
            if (!_audioConfigured)
            {
                ConfigureAudioChoices();
                ReadVideoFps();
            }
            if (_pauseOnFirstFrame)
            {
                _pauseOnFirstFrame = false;
                _seekAfterFirstPause ??= _pendingSeek;
                _pendingSeek = null;
            }
            SetPlayIcon(playing: false);
            if (_seekAfterFirstPause is { } early)
            {
                _seekAfterFirstPause = null;
                Seek(early);
            }
        });

    /// <summary>
    /// LibVLC после конца файла переходит в «Ended», и в этом состоянии перемотка
    /// не действует. Раньше здесь ставилась позиция начала выделения, она
    /// терялась, и следующее «Воспроизведение» начинало файл с нуля, а не с
    /// начала выделения. Теперь запоминаем, что файл кончился, и при следующем
    /// запуске или перемотке переоткрываем воспроизведение с нужного места.
    /// </summary>
    private void Player_EndReached(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        _ended = true;
        SetPlayIcon(playing: false);
        UpdatePlayhead(_endSeconds);
    });

    private bool _ended;

    /// <summary>Позиция для восстановления в Playing после паузы или перезапуска.</summary>
    private double? _seekWhenPlaying;

    /// <summary>Перезапустить закончившийся файл с позиции <paramref name="seconds"/>.</summary>
    private void RestartAfterEnd(double seconds, bool play)
    {
        if (_player is null || _libVlc is null) return;
        ClearStill();
        _ended = false;
        _seekWhenPlaying = play ? seconds : null;
        _pauseOnFirstFrame = !play;
        _suppressAudioUntilPlay = !play;
        _seekTarget = seconds;
        _seekTick = Environment.TickCount64;
        UpdatePlayhead(seconds);
        UpdatePreviewTime(seconds);
        _player.Stop();
        var previous = _media;
        _media = CreateMedia(_libVlc, startPaused: !play, startSeconds: seconds > 0.05 ? seconds : null, attachMix: _mixAttached);
        previous?.Dispose();
        if (_mixAttached) _reopenRestore = ((long)Math.Round(seconds * 1000), play);
        ApplyMuteState();
        _player.Play(_media);
    }

    private void SetPlayIcon(bool playing)
    {
        PlayIcon.Data = (Geometry)FindResource(playing ? "Ico.Pause" : "Ico.Play");
        PlayButton.ToolTip = playing ? Loc.Text("Пауза (Space)", "Pause (Space)") : Loc.Text("Воспроизведение (Space)", "Play (Space)");
    }

    private void ConfigureTimeline(double seconds)
    {
        if (seconds <= 0) return;
        bool first = _durationSeconds <= 0;
        _durationSeconds = seconds;
        if (first)
        {
            InitializeCuts();
        }
        else
        {
            _startSeconds = Math.Clamp(_startSeconds, 0, seconds - MinimumSelectionSeconds);
            _endSeconds = Math.Clamp(_endSeconds, _startSeconds + MinimumSelectionSeconds, seconds);
        }
        UpdateTimelineVisuals();
        BuildRuler();
        UpdatePreviewTime(CurrentSeconds);
        if (first) _ = BuildFilmstripAsync();
    }

    /// <summary>
    /// Кадры клипа на шкале, чтобы было видно, где что происходит. Раньше шкала
    /// была сплошной тёмной полосой. Кадры даёт Windows (MediaComposition) по
    /// ближайшему ключевому кадру: быстро и без ffmpeg. Не вышло (нет декодера
    /// HEVC) — шкала просто останется без кадров.
    /// </summary>
    private async Task BuildFilmstripAsync()
    {
        const int count = 14;
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(_item.FullPath);
            var clip = await Windows.Media.Editing.MediaClip.CreateFromFileAsync(file);
            var composition = new Windows.Media.Editing.MediaComposition();
            composition.Clips.Add(clip);
            var total = clip.OriginalDuration;
            Film.Children.Clear();
            for (int i = 0; i < count && !_disposed; i++)
            {
                var at = TimeSpan.FromTicks((long)(total.Ticks * (i + 0.5) / count));
                using var stream = await composition.GetThumbnailAsync(at, 0, 96,
                    Windows.Media.Editing.VideoFramePrecision.NearestKeyFrame);
                var image = new System.Windows.Media.Imaging.BitmapImage();
                using (var managed = stream.AsStream())
                {
                    image.BeginInit();
                    image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    image.StreamSource = managed;
                    image.EndInit();
                }
                image.Freeze();
                Film.Children.Add(new System.Windows.Controls.Image { Source = image, Stretch = Stretch.UniformToFill });
            }
        }
        catch (Exception ex)
        {
            Log.Info("Editor", $"Кадры на шкалу не получены: {ex.Message}");
        }
    }

    private double CurrentSeconds => _player is null ? 0 : Math.Clamp(_player.Time / 1000.0, 0, _durationSeconds);

    /// <summary>
    /// Куда мы последний раз перематывали и когда. LibVLC на паузе ещё какое-то
    /// время отдаёт старое время, пока декодирует новый кадр. Раньше Shift+→
    /// прибавлял секунду к этому устаревшему числу и при повторе улетал на
    /// несколько секунд вперёд, а Shift+← отнимал её от старого значения и
    /// возвращал видео на то же место: казалось, что назад не идёт вовсе.
    /// </summary>
    private double? _seekTarget;
    private long _seekTick;

    /// <summary>
    /// Позиция, от которой считать шаги и ставить границы. Пока свежая перемотка
    /// не доехала (на паузе или первые полсекунды игры), это цель перемотки,
    /// иначе то, что показывает плеер.
    /// </summary>
    private double LogicalSeconds
    {
        get
        {
            if (_seekTarget is { } target && _player is not null)
            {
                if (_seekWhenPlaying != null || PausedFrame.Source != null) return target;
                bool fresh = Environment.TickCount64 - _seekTick < 600;
                bool arrived = Math.Abs(CurrentSeconds - target) < 0.12;
                if (!_player.IsPlaying || fresh)
                {
                    if (!arrived || !_player.IsPlaying) return target;
                }
                _seekTarget = null;
            }
            return _pausedPosition ?? CurrentSeconds;
        }
    }

    // В LibVLC 3 Time между событиями может отставать от изображения на 250–500 мс.
    // Для покадрового шага фиксируем позицию в момент нажатия паузы.
    private sealed record ClockSample(long Milliseconds, long Timestamp);
    private volatile ClockSample? _clockSample;
    private double? _pausedPosition;
    private long _resumeTimestamp;

    private double PositionAtPause()
    {
        if (_player == null || _seekTarget != null || _clockSample is not { } sample) return LogicalSeconds;
        double age = System.Diagnostics.Stopwatch.GetElapsedTime(sample.Timestamp).TotalSeconds;
        if (age > .6 || Math.Abs(_player.Time - sample.Milliseconds) > 2) return CurrentSeconds;
        return Math.Clamp(Math.Round((sample.Milliseconds / 1000d + age * _player.Rate) * _fps) / _fps,
            0, _durationSeconds);
    }

    private void Play_Click(object sender, RoutedEventArgs e) => TogglePlayback();

    private void TogglePlayback()
    {
        if (_player is null || _durationSeconds <= 0) return;
        if (_player.IsPlaying)
        {
            _pausedPosition = PositionAtPause();
            _player.SetPause(true);
            return;
        }
        double position = LogicalSeconds;
        _pausedPosition = null;
        _clockSample = null;
        if (_ended)
        {
            RestartAfterEnd(_startSeconds, play: true);
            return;
        }
        double cutEnd = HasCuts
            ? KeptSegments[^1].End.TotalSeconds
            : PlaybackStopSeconds;
        if (position < _startSeconds || position >= Math.Min(PlaybackStopSeconds, cutEnd) - 0.02) Seek(_startSeconds);
        _seekFlush?.Stop();
        _frameRefresh?.Stop();
        _pendingSeek = null;
        // На паузе стоп-кадр уже виден, но LibVLC ещё может стоять на старой
        // позиции. Повторный seek в Playing нужен только если цель ещё не достигнута.
        if (_seekTarget is { } target)
        {
            _seekWhenPlaying = Math.Abs(CurrentSeconds - target) > .5 / _fps ? target : null;
            _seekTick = Environment.TickCount64;
            _requestedStill = null;
            _stillSession++;
        }
        else ClearStill();
        if (_reopenRestore is not null)
            _reopenRestore = ((long)Math.Round((_seekTarget ?? position) * 1000), Playing: true);
        _suppressAudioUntilPlay = false;
        ApplyMuteState();
        _resumeTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        _player.Play();
    }

    private const double EndOfFileMarginSeconds = 0.15;

    /// <summary>Где остановить воспроизведение: конец выделения, но не вплотную к концу файла.</summary>
    private double PlaybackStopSeconds =>
        Math.Max(_startSeconds, Math.Min(_endSeconds, _durationSeconds - EndOfFileMarginSeconds));

    private void Timer_Tick(object? sender, EventArgs e)
    {
        if (_player is null || _durationSeconds <= 0) return;
        // Пока декодер догоняет стоп-кадр, не показываем старое видео и
        // не проверяем границы выделения по устаревшему времени.
        if (_player.IsPlaying && PausedFrame.Source != null)
        {
            if (_seekTarget is { } target && Environment.TickCount64 - _seekTick < 800)
            {
                // Видеовывод с двойной буферизацией иногда ещё показывает предыдущий
                // кадр на первом обновлении. Даём декодеру два кадра, не дольше 50 мс.
                double warmup = Math.Min(.05, 2 / _fps);
                if (System.Diagnostics.Stopwatch.GetElapsedTime(_resumeTimestamp).TotalSeconds < warmup) return;
                double offset = CurrentSeconds - target;
                if (_seekWhenPlaying != null || offset < -CurrentFrameStep.TotalSeconds || offset > 1.5) return;
            }
            _seekTarget = null;
            ClearStill();
        }
        bool skippingCut = SkipRemovedSection();
        WatchPreview();
        if (skippingCut) return;
        double position = CurrentSeconds;
        // У конца файла встаём чуть раньше: доиграв, LibVLC закрывает видеовывод,
        // и вместо последнего кадра остаётся чёрный экран
        double stopAt = PlaybackStopSeconds;
        if (_player.IsPlaying && position >= stopAt)
        {
            _player.SetPause(true);
            Seek(stopAt);
            return;
        }
        if (_scrubbing) return;            // пока тянут шкалу, позицию ведёт мышь
        // На паузе после перемотки держим цель, а не устаревшее время плеера:
        // иначе метка на шкале дёргалась бы назад и обратно
        position = LogicalSeconds;
        UpdatePlayhead(position);
        UpdatePreviewTime(position);
    }

    // ---------------- Сторож предпросмотра ----------------

    private long _watchNext, _watchSince, _watchShown = -1;
    private int _recoveries;

    // Если две секунды не было новых кадров, переоткрываем файл с текущей позиции.
    private void WatchPreview()
    {
        long now = Environment.TickCount64;
        if (_player is not { IsPlaying: true } player || _media is null || _ended || _scrubbing || _seekWhenPlaying is not null)
        {
            _watchShown = -1;
            return;
        }
        if (now < _watchNext) return;
        _watchNext = now + 500;

        LibVLCSharp.Shared.MediaStats stats;
        try { stats = _media.Statistics; }
        catch (Exception ex)
        {
            _watchShown = -1;
            _watchNext = now + 30_000;
            Log.Info("Editor", "Статистика кадров предпросмотра недоступна: " + ex.Message);
            return;
        }
        long shown = stats.DisplayedPictures;
        if (_watchShown < 0 || shown != _watchShown)
        {
            _watchShown = shown;
            _watchSince = now;
            return;
        }
        if (now - _watchSince < 2000) return;

        _watchShown = -1;
        if (++_recoveries > 3) return;   // не помогает — не крутим по кругу
        double at = _cutSeekTarget ?? CurrentSeconds;
        Log.Warn("Editor", $"Предпросмотр застыл на {at:F1} с: плеер играет, а новых кадров 2 с нет " +
                           $"(декодировано {stats.DecodedVideo}, показано {shown}, потеряно {stats.LostPictures}, " +
                           $"аппаратное декодирование {(player.EnableHardwareDecoding ? "вкл" : "выкл")}). Переоткрываю");
        _seekWhenPlaying = at;
        _pauseOnFirstFrame = false;
        _suppressAudioUntilPlay = false;
        ApplyMuteState();
        var oldMedia = _media;
        var media = _libVlc is not null
            ? CreateMedia(_libVlc, startPaused: false, startSeconds: at > 0.05 ? at : null, attachMix: _mixAttached)
            : _media;
        if (_libVlc is not null)
        {
            _media = media;
            if (_mixAttached) _reopenRestore = ((long)Math.Round(at * 1000), true);
        }
        // Остановка ждёт потоки LibVLC: не на потоке окна (см. DisposePlayer)
        _ = Task.Run(() =>
        {
            try
            {
                player.Stop();
                if (!ReferenceEquals(oldMedia, media)) oldMedia?.Dispose();
                if (media is not null) player.Play(media);
            }
            catch (Exception ex) { Log.Warn("Editor", $"Не переоткрылся: {ex.Message}"); }
        });
    }

    private void PreviousFrame_Click(object sender, RoutedEventArgs e) => Step(-CurrentFrameStep);
    private void NextFrame_Click(object sender, RoutedEventArgs e) => Step(CurrentFrameStep);
    private void ToStart_Click(object sender, RoutedEventArgs e) => Seek(_startSeconds);
    private void ToEnd_Click(object sender, RoutedEventArgs e) => Seek(_endSeconds);

    private void Speed_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_player is null || SpeedSegment.SelectedItem is not ListBoxItem { Tag: string tag }) return;
        if (float.TryParse(tag, System.Globalization.NumberStyles.Float,
                           System.Globalization.CultureInfo.InvariantCulture, out float rate))
            _player.SetRate(rate);
    }

    private Windows.Media.Editing.MediaComposition? _stillSource;
    private double _stillOffset;
    private double? _requestedStill;
    private bool _readingStill, _stillUnavailable;
    private int _stillSession;

    private void ClearStill()
    {
        _stillSession++;
        _requestedStill = null;
        PausedFrame.Source = null;
    }

    // LibVLC при перемотке на паузе иногда оставляет предыдущий кадр.
    // Декодируем только последнюю запрошенную позицию, без очереди на каждое нажатие.
    private async Task ShowStillAsync(double seconds)
    {
        if (_stillUnavailable || _disposed) return;
        _requestedStill = seconds;
        if (_readingStill) return;
        _readingStill = true;
        try
        {
            if (_stillSource is null)
            {
                var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(_item.FullPath);
                var clip = await Windows.Media.Editing.MediaClip.CreateFromFileAsync(file);
                // MediaComposition отсчитывает кадры от начала медиадорожки.
                var timing = await Task.Run(() => Core.Saving.Mp4.Mp4Trim.ReadTrackTimings(_item.FullPath)
                    .FirstOrDefault(t => !t.Audio));
                _stillOffset = (timing?.MediaStartSeconds ?? 0) - (timing?.EmptySeconds ?? 0);
                _stillSource = new Windows.Media.Editing.MediaComposition();
                _stillSource.Clips.Add(clip);
            }
            while (!_disposed && _requestedStill is { } target)
            {
                _requestedStill = null;
                int session = _stillSession;
                // Небольшой сдвиг внутрь кадра исключает округление на границе.
                double at = Math.Clamp(target + _stillOffset + 0.25 / _fps, 0,
                    Math.Max(0, _stillSource.Duration.TotalSeconds - 0.5 / _fps));
                using var stream = await _stillSource.GetThumbnailAsync(TimeSpan.FromSeconds(at), 0,
                    (int)Math.Clamp(Preview.ActualHeight, 270, 1080), Windows.Media.Editing.VideoFramePrecision.NearestFrame);
                if (_disposed || session != _stillSession || _player is not { IsPlaying: false }) continue;
                var frame = new System.Windows.Media.Imaging.BitmapImage();
                using var input = stream.AsStream();
                frame.BeginInit();
                frame.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                frame.StreamSource = input;
                frame.EndInit();
                frame.Freeze();
                PausedFrame.Source = frame;
            }
        }
        catch (Exception ex)
        {
            _stillUnavailable = true;
            if (!_disposed)
            {
                ClearStill();
                RepaintPausedFrame();
            }
            Log.Warn("Editor", $"Стоп-кадр недоступен, оставляем LibVLC: {ex.Message}");
        }
        finally { _readingStill = false; }
    }

    private void Step(TimeSpan delta)
    {
        if (_player is null) return;
        bool playing = _player.IsPlaying;
        double from = playing ? PositionAtPause() : LogicalSeconds;
        if (playing) _player.SetPause(true);
        Seek(from + delta.TotalSeconds);
        if (playing && _seekTarget is { } target) _ = ShowStillAsync(target);
    }

    private void Seek(double seconds)
    {
        if (_player is null || _durationSeconds <= 0) return;
        _pausedPosition = null;
        _cutSeekTarget = null;
        seconds = Math.Clamp(seconds, 0, _durationSeconds);
        if (_ended)
        {
            RestartAfterEnd(seconds, play: false);
            return;
        }
        _seekTarget = seconds;
        if (_seekWhenPlaying != null) _seekWhenPlaying = seconds;
        if (_reopenRestore is { } restore)
            _reopenRestore = ((long)Math.Round(seconds * 1000), restore.Playing);
        _seekTick = Environment.TickCount64;
        UpdatePlayhead(seconds);
        UpdatePreviewTime(seconds);

        // Пока первый кадр не показан, LibVLC ещё открывает файл. Перемотки в этот
        // момент давали кашу из артефактов: декодер начинал не с ключевого кадра.
        // Запоминаем цель и применяем, как только плеер встанет на первом кадре.
        if (_pauseOnFirstFrame)
        {
            _pendingSeek = seconds;
            return;
        }

        // Протягивание по шкале шлёт десятки перемоток в секунду. LibVLC на таком
        // потоке не успевает декодировать и показывает мусор, поэтому применяем не
        // чаще раза в 60 мс, а последнюю цель дотягиваем таймером.
        _pendingSeek = seconds;
        if (Environment.TickCount64 - _lastSeekApplied >= SeekIntervalMs) ApplyPendingSeek();
        else
        {
            _seekFlush ??= CreateSeekFlush();
            _seekFlush.Start();
        }
    }

    private const int SeekIntervalMs = 60;
    private double? _pendingSeek;
    private long _lastSeekApplied;
    private DispatcherTimer? _seekFlush, _frameRefresh;

    private DispatcherTimer CreateSeekFlush()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SeekIntervalMs) };
        timer.Tick += (_, _) => { timer.Stop(); ApplyPendingSeek(); };
        return timer;
    }

    private void ApplyPendingSeek()
    {
        if (_player is null || _pendingSeek is not { } target || _disposed) return;
        _pendingSeek = null;
        _lastSeekApplied = Environment.TickCount64;
        // На паузе выбираем точку внутри кадра, чтобы округление до миллисекунд
        // не переместило декодер за его левую границу.
        bool playing = _player.IsPlaying;
        double time = playing ? target : Math.Min(_durationSeconds, target + .35 / _fps);
        _player.Time = (long)Math.Round(time * 1000);
        if (playing) return;
        if (!_stillUnavailable)
        {
            _ = ShowStillAsync(target);
            return;
        }

        // Известная беда LibVLC: перемотка на паузе не выводит новый кадр, картинка
        // стоит, пока не нажмёшь «плей» и «паузу» (VLC #22456). Когда перемотка
        // улеглась, просим один кадр вперёд: он декодируется и показывается сразу.
        _frameRefresh ??= CreateFrameRefresh();
        _frameRefresh.Stop();
        _frameRefresh.Start();
    }

    /// <summary>
    /// Окно видеовывода LibVLC на паузе само не перерисовывается: после сворачивания
    /// или переключения в игру и обратно там оставался чёрный прямоугольник или
    /// чужой кусок экрана, пока не щёлкнешь по шкале. Перематываем на кадр назад —
    /// шаг кадра в ApplyPendingSeek вернёт ровно на текущий и покажет его.
    /// </summary>
    private void RepaintPausedFrame()
    {
        if (_player is null || _disposed || _ended || _pauseOnFirstFrame || _scrubbing ||
            _player.IsPlaying || _durationSeconds <= 0 || _pendingSeek is not null) return;
        if (PausedFrame.Source != null || _readingStill) return;
        _pendingSeek = _stillUnavailable ? Math.Max(0, LogicalSeconds - CurrentFrameStep.TotalSeconds) : LogicalSeconds;
        ApplyPendingSeek();
    }

    private DispatcherTimer CreateFrameRefresh()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_player is null || _disposed || _player.IsPlaying || _pendingSeek is not null) return;
            _player.NextFrame();
        };
        return timer;
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        if (_player is null) return;
        ToggleMute();
    }

    /// <summary>Громкость предпросмотра, % (LibVLC принимает до 200).</summary>
    private int _volume = 100;

    private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _volume = (int)Math.Round(e.NewValue);
        if (VolumeValue is null) return;          // ещё идёт InitializeComponent
        ShowVolume();
        // Двинули ползунок — значит, звук хотят слышать
        if (_isMuted && _volume > 0) _isMuted = false;
        ApplyMuteState();
    }

    private void ShowVolume() => VolumeValue.Text = $"{_volume}%";

    private void StepVolume(int delta) =>
        VolumeSlider.Value = Math.Clamp(_volume + delta, VolumeSlider.Minimum, VolumeSlider.Maximum);

    private void ToggleMute()
    {
        if (_player is null) return;
        _isMuted = !_isMuted;
        ApplyMuteState();
    }

    private void ConfigureAudioChoices()
    {
        if (_player is null || _audioConfigured) return;
        _audioConfigured = true;
        var descriptions = _player.AudioTrackDescription?.Where(track => track.Id >= 0).ToArray() ?? [];
        if (descriptions.Length == 0)
        {
            if (_audioSelection >= 0)
            {
                AudioLabel.Text = Loc.Text("Дорожка недоступна", "Track unavailable");
                UnavailablePreviewTrack();
            }
            else AudioLabel.Text = Loc.Text("Без звука", "No audio");
            return;
        }

        _audioTrackIds = descriptions.Select(track => track.Id).ToArray();
        if (_audioTrackIds.Length == 1 && _audioSelection < 1)
        {
            // Выбирать нечего — не показываем переключатель из одной кнопки.
            AudioLabel.Text = Loc.Text("Одна звуковая дорожка", "One audio track");
            return;
        }

        AudioSegment.Items.Clear();
        for (int i = 0; i < _audioTrackIds.Length; i++)
        {
            string label = _externalVideo ? (Loc.English ? $"Track {i + 1}" : $"Дорожка {i + 1}") : i == 0 ? Loc.Text("Игра", "Game") : i == 1 ? Loc.Text("Микрофон", "Microphone") : (Loc.English ? $"Track {i + 1}" : $"Дорожка {i + 1}");
            AudioSegment.Items.Add(new ListBoxItem { Content = label, Tag = i });
        }
        if (_audioTrackIds.Length > 1)
        {
            AudioSegment.Items.Add(new ListBoxItem { Content = Loc.Text("Вместе", "Mix"), Tag = -1 });
            _mixPreparation = PrepareMixAsync();
        }

        AudioLabel.Visibility = Visibility.Collapsed;
        AudioSegment.Visibility = Visibility.Visible;
        var current = AudioSegment.Items.Cast<ListBoxItem>().FirstOrDefault(i => (int)i.Tag == _audioSelection);
        if (current is null)
        {
            // После замены исходника старый выбор сохраняется до явного выбора пользователя.
            current = new ListBoxItem
            {
                Content = Loc.Text("Дорожка недоступна", "Track unavailable"), Tag = _audioSelection, IsEnabled = false
            };
            AudioSegment.Items.Add(current);
            UnavailablePreviewTrack();
        }
        AudioSegment.SelectedItem = current;
    }

    private async void AudioTrack_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_player is null || AudioSegment.SelectedItem is not ListBoxItem { Tag: int selected }) return;
        _audioSelection = selected;
        UpdateSizeEstimate();

        if (selected >= 0 || _mixTrackId is not null)
        {
            if (ApplyAudioSelection()) SetStatus(Loc.Text("Готово к сохранению", "Ready to save"), DefaultHint());
            return;
        }

        // Во время подготовки общего звука не проигрываем другую дорожку.
        _previewTrackUnavailable = true;
        ApplyMuteState();
        SetStatus(Loc.Text("Свожу игру и микрофон…", "Mixing game and mic…"), Loc.Text("Первый раз это занимает пару секунд.", "This takes a few seconds the first time."));
        try
        {
            if (_mixPreparation is not null) await _mixPreparation;
            if (_disposed || _player is null || _audioSelection >= 0) return;
            if (_mixTrackId is null) throw new InvalidOperationException(Loc.Text("сведённая дорожка не появилась в плеере", "Mixed track missing in player"));
            if (ApplyAudioSelection()) SetStatus(Loc.Text("Готово к сохранению", "Ready to save"), DefaultHint());
        }
        catch (OperationCanceledException) when (_disposed || _previewMixCancellation.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Log.Warn("Editor", $"Предпросмотр общего звука: {ex.Message}");
            if (_disposed || _player is null || _audioSelection >= 0) return;
            _previewTrackUnavailable = true;
            ApplyMuteState();
            SetStatus(Loc.Text("Общий звук недоступен для предпросмотра", "Mixed preview audio unavailable"), ex.Message);
        }
    }

    private void UnavailablePreviewTrack()
    {
        _previewTrackUnavailable = true;
        ApplyMuteState();
        SetStatus(Loc.Text("Не удалось включить выбранную дорожку", "Could not preview the selected track"),
            Loc.Text("Выберите дорожку или откройте файл заново.", "Select a track or reopen the file."));
    }

    private bool ApplyAudioSelection()
    {
        if (_player is null) return false;
        int? track = _audioSelection < 0 ? _mixTrackId
            : _audioSelection < _audioTrackIds.Length ? _audioTrackIds[_audioSelection] : null;
        if (track is not int id || (_player.AudioTrack != id && !_player.SetAudioTrack(id)))
        {
            UnavailablePreviewTrack();
            return false;
        }
        _previewTrackUnavailable = false;
        ApplyMuteState();
        if (_audioSelection >= 0) return true;
        // Сведённая дорожка, выбранная ВО ВРЕМЯ воспроизведения, молчит, пока не
        // случится перемотка: LibVLC не подтягивает её к текущей позиции. Замер через
        // перехват звука — без перемотки сэмплов нет вовсе, после перемотки на то же
        // место звук идёт сразу. Плата — заминка около 0.4 с. На паузе перемотка не
        // нужна: звук появляется с ближайшим воспроизведением сам.
        if (_player.IsPlaying) _player.Time = (long)Math.Round(LogicalSeconds * 1000);
        return true;
    }

    private Task EnsureMixedAudioAsync()
    {
        if (_audioTrackIds.Length < 2) return Task.CompletedTask;
        if (_mixGenerationTask is not null) return _mixGenerationTask;
        _mixedAudioPath = Path.Combine(Path.GetTempPath(), $"aura-editor-audio-{Guid.NewGuid():N}.m4a");
        string output = _mixedAudioPath;
        _mixGenerationTask = VideoEditor.PrepareMixedAudioAsync(_item.FullPath, output, _audioTrackIds.Length,
            _ffmpeg, _previewMixCancellation.Token);
        return _mixGenerationTask;
    }

    /// <summary>
    /// Свести звук в фоне и переоткрыть файл уже вместе с ним.
    ///
    /// Переоткрытие нужно один раз: дорожку можно подключить к файлу только до
    /// начала воспроизведения (см. <see cref="_mixTrackId"/>). Позиция и состояние
    /// «играет / пауза» переносятся, так что для человека это короткое мигание
    /// картинки через пару секунд после открытия, а не остановка.
    /// </summary>
    private async Task PrepareMixAsync()
    {
        await EnsureMixedAudioAsync();
        if (_disposed || _player is null || _libVlc is null || _mixAttached ||
            _mixedAudioPath is null || !File.Exists(_mixedAudioPath)) return;

        try
        {
            var input = await Task.Run(() => PreviewMixInput.Create(_item.FullPath, _mixedAudioPath,
                _previewMixCancellation.Token));
            if (_disposed) { input.Dispose(); return; }
            _mixInput = input;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            // Для внешних форматов, которые не разбирает Mp4Trim, оставляем отдельный M4A.
            Log.Warn("Editor", $"Внешняя дорожка вместо общего MP4: {ex.Message}");
        }
        if (_disposed || _player is null || _libVlc is null) return;
        _mixAttached = true;
        bool wasPlaying = _player.IsPlaying;
        double restoreSeconds = LogicalSeconds;
        var media = CreateMedia(
            _libVlc,
            startPaused: !wasPlaying,
            startSeconds: !wasPlaying && restoreSeconds > 0.05 ? restoreSeconds : null,
            attachMix: true);
        _reopenRestore = ((long)Math.Round(restoreSeconds * 1000), wasPlaying);
        if (!wasPlaying) _suppressAudioUntilPlay = true;

        // Смена файла синхронно останавливает текущий — в потоке окна это та самая
        // взаимная блокировка с видеовыводом, поэтому уходим в фон.
        var player = _player;
        var previous = _media;
        bool suppress = !wasPlaying || _previewTrackUnavailable;
        _media = media;
        try
        {
            if (!await Task.Run(() =>
            {
                if (suppress)
                {
                    player.Mute = true;
                    player.Volume = 0;
                }
                return player.Play(media);
            }))
                throw new InvalidOperationException(Loc.Text("Не удалось переоткрыть предпросмотр с общим звуком.", "Could not reopen the preview with mixed audio."));
        }
        finally
        {
            if (previous is not null) PreviewCleanup.Run("Закрытие предыдущего видео", previous.Dispose);
        }
        // Предел ожидания: если после переоткрытия плеер так и не начал играть
        // (ошибка декодирования), поиск дорожки не начнётся вовсе, и выбор «Вместе»
        // висел бы с надписью «свожу звук» бесконечно.
        await Task.WhenAny(_mixTrackSearch.Task, Task.Delay(TimeSpan.FromSeconds(8)));
    }

    /// <summary>
    /// Найти номер сведённой дорожки после переоткрытия: это та, которой не было
    /// среди встроенных. Список дорожек LibVLC заполняет не мгновенно, поэтому ждём.
    /// </summary>
    private async Task FindMixTrackAsync()
    {
        var known = new HashSet<int>(_audioTrackIds);
        for (int attempt = 0; attempt < 40 && !_disposed && _player is not null; attempt++)
        {
            foreach (var track in _player.AudioTrackDescription ?? [])
                if (track.Id >= 0 && !known.Contains(track.Id))
                {
                    _mixTrackId = track.Id;
                    // По умолчанию LibVLC включает подключённую дорожку сам; ставим ту,
                    // что выбрана в переключателе.
                    ApplyAudioSelection();
                    _mixTrackSearch.TrySetResult();
                    return;
                }
            await Task.Delay(75);
        }
        Log.Warn("Editor", "Сведённая дорожка не появилась после переоткрытия");
        if (!_disposed && _player is not null) ApplyAudioSelection();
        _mixTrackSearch.TrySetResult();
    }

    private string DefaultHint() => CutMode.SelectedIndex switch
    {
        1 => Loc.Text("Копия может содержать скрытые кадры и звук из удалённых участков.",
                      "A lossless copy can contain hidden frames and audio from deleted sections."),
        2 => Loc.Text("Перекодируется только выбранная часть. Исходный файл сохранится.",
                      "Only the selection will be re-encoded. The original file is preserved."),
        _ => Loc.Text("При обрезке и удалении участков видео перекодируется. Исходный файл сохранится.",
                      "Trimming and removing sections re-encodes the video. The original file is preserved.")
    };

    private void CutMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _exportCancellation is not null) return;
        ExportHint.Text = DefaultHint();
        UpdateSizeEstimate();
    }

    private void SetStatus(string status, string hint)
    {
        if (_exportCancellation is not null) return;       // во время сохранения строку не трогаем
        ExportStatus.Text = status;
        ExportHint.Text = hint;
    }

    private void ApplyMuteState()
    {
        // У LibVLC свойство Mute на части Windows-систем возвращает устаревшее
        // состояние. Громкость задаём явно и храним истину в окне редактора.
        bool silent = _isMuted || _suppressAudioUntilPlay || _previewTrackUnavailable;
        if (_player is not null)
        {
            _player.Mute = silent;
            _player.Volume = silent ? 0 : _volume;
        }
        MuteIcon.Data = (Geometry)FindResource(_isMuted ? "Ico.SpeakerOff" : "Ico.Speaker");
        MuteButton.ToolTip = _isMuted ? Loc.Text("Звук выключен (M)", "Muted (M)") : Loc.Text("Звук (M)", "Volume (M)");
    }

    private void Timeline_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTimelineVisuals();
        BuildRuler();
    }

    private double TimelineSeconds(double x) =>
        Math.Clamp(x / Math.Max(1, Timeline.ActualWidth), 0, 1) * _durationSeconds;

    private void Timeline_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_durationSeconds <= 0 || FindParent<Thumb>(e.OriginalSource as DependencyObject) is not null) return;
        // Щелчок перематывает, а протягивание — «скраббинг», как в LosslessCut.
        _scrubbing = true;
        Timeline.CaptureMouse();
        Seek(TimelineSeconds(e.GetPosition(Timeline).X));
    }

    private void Timeline_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_scrubbing) return;
        _scrubbing = false;
        Timeline.ReleaseMouseCapture();
        // Последняя точка протягивания применяется сразу, без ожидания таймера
        if (!_pauseOnFirstFrame) { _seekFlush?.Stop(); ApplyPendingSeek(); }
    }

    private void Timeline_MouseMove(object sender, MouseEventArgs e)
    {
        if (_durationSeconds <= 0) return;
        double x = Math.Clamp(e.GetPosition(Timeline).X, 0, Timeline.ActualWidth);
        double seconds = TimelineSeconds(x);
        if (_scrubbing) Seek(seconds);

        HoverLine.Visibility = Visibility.Visible;
        HoverLabel.Visibility = Visibility.Visible;
        Canvas.SetLeft(HoverLine, x);
        HoverText.Text = Format(TimeSpan.FromSeconds(seconds));
        HoverLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double labelWidth = HoverLabel.DesiredSize.Width;
        Canvas.SetLeft(HoverLabel, Math.Clamp(x - labelWidth / 2, 0, Math.Max(0, Timeline.ActualWidth - labelWidth)));
    }

    private void Timeline_MouseLeave(object sender, MouseEventArgs e)
    {
        HoverLine.Visibility = Visibility.Collapsed;
        HoverLabel.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Отметки времени над шкалой. Шаг подбирается так, чтобы подписи не слипались:
    /// не чаще одной на ~90 пикселей.
    /// </summary>
    private void BuildRuler()
    {
        Ruler.Children.Clear();
        double width = Timeline.ActualWidth;
        if (width <= 0 || _durationSeconds <= 0) return;

        double[] steps = [0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600];
        double step = steps.FirstOrDefault(value => value / _durationSeconds * width >= 90, 600);
        var brush = (Brush)FindResource("Tx3Brush");
        for (double t = 0; t <= _durationSeconds + 1e-6; t += step)
        {
            double x = t / _durationSeconds * width;
            var tick = new System.Windows.Shapes.Rectangle { Width = 1, Height = 5, Fill = brush, Opacity = 0.7 };
            Ruler.Children.Add(tick);
            Canvas.SetLeft(tick, x);
            Canvas.SetTop(tick, 13);

            var time = TimeSpan.FromSeconds(t);
            var label = new TextBlock
            {
                Text = time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss")
                     : time.ToString(step < 1 ? @"m\:ss\.f" : @"m\:ss"),
                FontSize = 10.5,
                Foreground = brush
            };
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Ruler.Children.Add(label);
            Canvas.SetLeft(label, Math.Clamp(x - label.DesiredSize.Width / 2, 0, Math.Max(0, width - label.DesiredSize.Width)));
            Canvas.SetTop(label, -1);
        }
    }

    private void InHandle_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double delta = PixelsToSeconds(e.HorizontalChange);
        _startSeconds = Math.Clamp(_startSeconds + delta, 0, _endSeconds - MinimumSelectionSeconds);
        Seek(_startSeconds);
        UpdateTimelineVisuals();
    }

    private void OutHandle_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double delta = PixelsToSeconds(e.HorizontalChange);
        _endSeconds = Math.Clamp(_endSeconds + delta, _startSeconds + MinimumSelectionSeconds, _durationSeconds);
        Seek(_endSeconds);
        UpdateTimelineVisuals();
    }

    private double PixelsToSeconds(double pixels) =>
        _durationSeconds <= 0 ? 0 : pixels / Math.Max(1, Timeline.ActualWidth - InHandle.Width) * _durationSeconds;

    private void SetIn_Click(object sender, RoutedEventArgs e) => SetIn();
    private void SetOut_Click(object sender, RoutedEventArgs e) => SetOut();

    private void SetIn()
    {
        _startSeconds = Math.Clamp(LogicalSeconds, 0, _endSeconds - MinimumSelectionSeconds);
        UpdateTimelineVisuals();
    }

    private void SetOut()
    {
        _endSeconds = Math.Clamp(LogicalSeconds, _startSeconds + MinimumSelectionSeconds, _durationSeconds);
        UpdateTimelineVisuals();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        ResetSelectionToSource();
        Seek(_startSeconds);
        UpdateTimelineVisuals();
    }

    private void UpdateTimelineVisuals()
    {
        double width = Timeline.ActualWidth;
        if (width <= 0 || _durationSeconds <= 0) return;

        TimelineTrack.Width = width;
        FilmBox.Width = width;
        DrawCuts(width);
        // Скругление как у шкалы: картинки кадров иначе торчали бы углами
        FilmBox.Clip = new RectangleGeometry(new Rect(0, 0, width, 40), 8, 8);
        double handleWidth = InHandle.Width;
        double usable = Math.Max(1, width - handleWidth);
        double inCenter = handleWidth / 2 + _startSeconds / _durationSeconds * usable;
        double outCenter = handleWidth / 2 + _endSeconds / _durationSeconds * usable;

        Canvas.SetLeft(InHandle, inCenter - handleWidth / 2);
        Canvas.SetLeft(OutHandle, outCenter - handleWidth / 2);
        Canvas.SetLeft(DimBefore, 0); DimBefore.Width = Math.Max(0, inCenter);
        Canvas.SetLeft(SelectedRange, inCenter); SelectedRange.Width = Math.Max(0, outCenter - inCenter);
        Canvas.SetLeft(DimAfter, outCenter); DimAfter.Width = Math.Max(0, width - outCenter);

        StartTimeText.Text = Format(TimeSpan.FromSeconds(_startSeconds));
        EndTimeText.Text = Format(TimeSpan.FromSeconds(_endSeconds));
        SelectionTimeText.Text = Format(TimeSpan.FromSeconds(_endSeconds - _startSeconds));
        UpdatePlayhead(CurrentSeconds);
        UpdateSizeEstimate();
    }

    /// <summary>
    /// Оценка по доле длительности применима только при копировании видео.
    /// </summary>
    private void UpdateSizeEstimate()
    {
        if (_fileBytes <= 0 || _durationSeconds <= 0) { SizeEstimateText.Text = ""; return; }
        bool trimmed = _startSeconds > 0 || _endSeconds < _durationSeconds || HasCuts;
        if (CutMode.SelectedIndex == 2 || CutMode.SelectedIndex == 0 && (trimmed || _externalVideo))
        {
            SizeEstimateText.Text = Loc.Text("Размер зависит от кодирования.", "Size depends on encoding.");
            return;
        }
        if (HasCuts || _startSeconds > 0)
        {
            SizeEstimateText.Text = Loc.Text("Размер зависит от ключевых кадров.", "Size depends on keyframes.");
            return;
        }
        double share = (_endSeconds - _startSeconds) / _durationSeconds;
        SizeEstimateText.Text = $"≈ {Aura.Core.Storage.ByteSize.Format((long)(_fileBytes * share))}";
    }

    private void UpdatePlayhead(double seconds)
    {
        if (_durationSeconds <= 0 || Timeline.ActualWidth <= 0) return;
        Canvas.SetLeft(Playhead, seconds / _durationSeconds * Timeline.ActualWidth - Playhead.Width / 2);
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_audioConfigured && _audioSelection >= _audioTrackIds.Length)
        {
            UnavailablePreviewTrack();
            return;
        }
        if (_selectForAssembly)
        {
            var selected = SelectedSegments();
            if (selected.Count == 0) { Dialogs.Say(Loc.Text("Нет фрагментов", "No segments"), Loc.Text("Выделите оставшуюся часть видео.", "Select a remaining part of the video.")); return; }
            _pickedSegments = selected;
            Close();
            return;
        }
        if (CutMode.SelectedIndex == 1 && !Dialogs.Ask(
            Loc.Text("Сохранить копию без потерь?", "Save a lossless copy?"),
            Loc.Text("Удалённые кадры и звук могут остаться в файле. Их можно восстановить. Для публикации выберите «Авто» или «Точный». При склейке и сведении дорожек звук может перекодироваться.",
                     "Removed frames and audio may remain in the file and can be recovered. Choose Auto or Precise for sharing. Joining clips or mixing tracks may re-encode audio."),
            Loc.Text("Сохранить копию", "Save copy"))) return;
        if (_externalVideo || HasCuts) { await ExportAssemblyAsync(); return; }
        switch (CutMode.SelectedIndex)
        {
            case 1:
                await ExportAsync((start, end, progress, ct) => VideoEditor.TrimLosslessAsync(
                    _item.FullPath, start, end, _audioSelection, progress, ct, mixAudio: MixAudio), fast: true);
                break;
            case 2:
                await ExportAsync((start, end, progress, ct) => VideoEditor.TrimPreciseAsync(
                    _item.FullPath, start, end, _audioSelection, progress, ct, _ffmpeg), fast: false);
                break;
            default:
                await ExportAsync(SmartExportAsync, fast: false);
                break;
        }
    }

    /// <summary>Сохранить игру и микрофон сведёнными: это требует нового звука.</summary>
    private bool MixAudio => _audioSelection < 0 && _audioTrackIds.Length > 1;

    private Task<string> SmartExportAsync(
        TimeSpan start, TimeSpan end, IProgress<double>? progress, CancellationToken ct) =>
        VideoEditor.TrimAutoAsync(_item.FullPath, start, end, _audioSelection, progress, ct, _ffmpeg);

    private async Task ExportAsync(
        Func<TimeSpan, TimeSpan, IProgress<double>?, CancellationToken, Task<string>> export,
        bool fast)
    {
        if (_exportCancellation is not null || _durationSeconds <= 0) return;
        // SetPause(true), а не Pause(): в LibVLC Pause() — ПЕРЕКЛЮЧАТЕЛЬ. Если видео уже
        // стояло на паузе, «остановка перед сохранением» его запускала, и после
        // сохранения всё шло наоборот: иконка «воспроизвести», а видео играет, нажатие
        // Play ставит паузу — со стороны это выглядело как неработающая кнопка.
        // Поэтому во всём редакторе пауза ставится только явно.
        _player?.SetPause(true);
        ExportStatus.Text = Loc.Text("Сохраняю фрагмент…", "Saving clip…");
        ExportHint.Text = fast
            ? Loc.Text("Копирую видео без потери качества. Исходный клип не меняется.", "Copying video without quality loss. The original clip stays intact.")
            : CutMode.SelectedIndex == 2 ? Loc.Text("Перекодирую выбранные кадры. Это может занять время.", "Re-encoding selected frames. This may take a while.")
            : Loc.Text("Сохраняю выбранные участки. Исходный клип не меняется.", "Saving the selected sections. The original clip stays intact.");
        _exportCancellation = new CancellationTokenSource();
        SetExporting(true, fast);
        OpenFolderButton.Visibility = Visibility.Collapsed;

        var progress = new Progress<double>(value => ExportProgress.Value = value);
        try
        {
            using var saving = App.Installation.TryBeginWrite();
            if (saving is null) return;
            string output = await export(TimeSpan.FromSeconds(_startSeconds), TimeSpan.FromSeconds(_endSeconds),
                progress, _exportCancellation.Token);
            ClipCommands.RegisterSavedVideo(output);
            ExportProgress.Value = 1;
            ExportStatus.Text = Loc.Text("Фрагмент сохранён", "Clip saved");
            ExportHint.Text = output;
            _savedPath = output;
            OpenFolderButton.Visibility = Visibility.Visible;
            Services.Plugins.Publish(new(PluginSdk.EventKind.VideoExported, output));
            Services.Notifications.ShowExport(output);
        }
        catch (OperationCanceledException)
        {
            ExportStatus.Text = Loc.Text("Сохранение отменено", "Save canceled");
            ExportHint.Text = Loc.Text("Исходный клип не изменён.", "The original clip is unchanged.");
        }
        catch (Exception ex)
        {
            Log.Error("Editor", ex);
            ExportStatus.Text = Loc.Text("Не удалось сохранить", "Could not save");
            ExportHint.Text = ex.Message;
            Dialogs.Say(Loc.Text("Не удалось сохранить фрагмент", "Could not save clip"), ex.Message);
        }
        finally
        {
            _exportCancellation.Dispose();
            _exportCancellation = null;
            SetExporting(false, fast);
        }
    }

    private void SetExporting(bool value, bool fast)
    {
        CutMode.IsEnabled = !value;
        ExportButton.IsEnabled = !value;
        AudioSegment.IsEnabled = !value;
        RemoveRangeButton.IsEnabled = AssemblyButton.IsEnabled = !value;
        UpdateCutButtons();
        CancelExportButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        ExportProgress.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        ExportProgress.IsIndeterminate = value && fast;
    }

    private void ShowPreviewError(string message)
    {
        PreviewLoading.Visibility = Visibility.Collapsed;
        Preview.Visibility = Visibility.Collapsed;
        PreviewError.Visibility = Visibility.Visible;
        PreviewErrorText.Text = message;
    }

    private void DisposePlayer()
    {
        if (_disposed) return;
        _disposed = true;
        _montage?.ClearHistory();
        _timer.Stop();
        _seekFlush?.Stop();
        _frameRefresh?.Stop();
        _exportCancellation?.Cancel();
        _previewMixCancellation.Cancel();
        _mixTrackSearch.TrySetResult();
        PreviewCleanup.Run("Отключение видеовывода", () => Preview.MediaPlayer = null);

        // Остановку и освобождение LibVLC уносим из потока окна. Stop синхронный
        // (в замере — около 80 мс) и ждёт внутренние потоки LibVLC; если один из них
        // в этот момент шлёт сообщение окну видеовывода, поток окна, стоящий в Stop,
        // его не примет — и закрытие редактора подвисает. В фоне ждать некому.
        var player = _player;
        var media = _media;
        var engine = _libVlc;
        var mixPath = _mixedAudioPath;
        var mixTask = _mixGenerationTask;
        var preparation = _mixPreparation;
        var mixCancellation = _previewMixCancellation;
        _player = null; _media = null; _libVlc = null;
        _ = Task.Run(async () =>
        {
            static async Task FinishAsync(Task? task)
            {
                if (task is null) return;
                try { await task.ConfigureAwait(false); }
                catch (OperationCanceledException) when (task.IsCanceled) { return; }
                catch (Exception ex) { Log.Warn("Editor", $"Завершение предпросмотра: {ex.Message}"); }
            }
            await FinishAsync(preparation);
            PreviewCleanup.ReleaseMedia(player, media, disposePlayer: true);
            if (_mixInput is not null) PreviewCleanup.Run("Закрытие аудиовхода", _mixInput.Dispose);
            if (engine is not null) PreviewCleanup.Run("Закрытие VLC", engine.Dispose);
            // Микшер мог ещё дописывать сведённый звук — дожидаемся отмены, иначе
            // файл удалить нельзя: он занят.
            await FinishAsync(mixTask);
            mixCancellation.Dispose();
            if (mixPath is not null) VideoAssembly.DeleteTemporary(mixPath);
        });
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_savedPath is null || !File.Exists(_savedPath)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "explorer.exe", "/select,\"" + _savedPath + "\"") { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Warn("Editor", $"Не удалось открыть папку: {ex.Message}"); }
    }

    private void CancelExport_Click(object sender, RoutedEventArgs e) => _exportCancellation?.Cancel();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        // PreviewKeyDown приходит ДО сфокусированной кнопки. Обычный KeyDown она
        // поглощает сама: после клика Space повторно нажимал эту кнопку вместо
        // управления видео. Автоповтор Space тоже блокируем, иначе удержание
        // клавиши быстро переключает play/pause несколько раз.
        // В поле лимита размера клавиши принадлежат полю: иначе Delete вырезал
        // участок видео, а стрелки и Ctrl+Z управляли шкалой вместо текста.
        if (e.OriginalSource is TextBox && e.Key != Key.Escape) return;
        if (e.Key == Key.Delete)
        { RemoveRange_Click(RemoveRangeButton, new RoutedEventArgs()); e.Handled = true; }
        else if (e.Key == Key.Z && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        { UndoCut_Click(UndoCutButton, new RoutedEventArgs()); e.Handled = true; }
        else if (e.Key == Key.Space)
        {
            e.Handled = true;
            if (!e.IsRepeat) TogglePlayback();
        }
        else if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        else if (e.Key == Key.I) { SetIn(); e.Handled = true; }
        else if (e.Key == Key.O) { SetOut(); e.Handled = true; }
        else if (e.Key == Key.M) { ToggleMute(); e.Handled = true; }
        else if (e.Key == Key.Up) { StepVolume(10); e.Handled = true; }
        else if (e.Key == Key.Down) { StepVolume(-10); e.Handled = true; }
        else if (e.Key == Key.Home) { Seek(_startSeconds); e.Handled = true; }
        else if (e.Key == Key.End) { Seek(_endSeconds); e.Handled = true; }
        else if (e.Key == Key.Left)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) Seek(LogicalSeconds - 1);
            else Step(-CurrentFrameStep);
            e.Handled = true;
        }
        else if (e.Key == Key.Right)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) Seek(LogicalSeconds + 1);
            else Step(CurrentFrameStep);
            e.Handled = true;
        }
        else if (e.Key == Key.E && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (ExportButton.IsEnabled) Export_Click(ExportButton, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else DragMove();
    }

    private void UpdatePreviewTime(double seconds)
    {
        PreviewTime.Text = Format(TimeSpan.FromSeconds(seconds));
        DurationText.Text = $" / {Format(TimeSpan.FromSeconds(_durationSeconds))}";
    }

    private static string Format(TimeSpan value) => value.TotalHours >= 1
        ? value.ToString(@"hh\:mm\:ss\.fff")
        : value.ToString(@"mm\:ss\.fff");

    private static T? FindParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T match) return match;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }
}
