using System.Diagnostics;
using Aura.Core.Buffering;
using Aura.Core.Logging;
using Aura.Core.Saving;
using Aura.Core.Saving.Mp4;
using Aura.Core.Settings;
using Aura.Core.Storage;

namespace Aura.Core.Engine;

/// <summary>
/// Часть <see cref="ReplayEngine"/>: сохранение повтора в файл.
/// </summary>
public sealed partial class ReplayEngine
{
    // Видеоданные общие; лимит ограничивает массивы метаданных и снимки AAC.
    private const int MaxPendingSaves = 4;
    private readonly Func<IEnumerable<string>> _backupDirectories;
    private int _saveCount;
    private int _deferredSaves;
    private long _nextSaveId;
    internal event Action<long, int>? ReplayCaptureStarted;
    internal event Action<long, string, int>? ReplayCaptureSaved;
    internal event Action<long, string>? ReplayCaptureFailed;
    internal event Action<string>? SaveRejected;

    private void NotifySaveFailed(string reason, long? id = null)
    {
        if (id.HasValue) NotifyObservers(ReplayCaptureFailed, send => send(id.Value, reason));
        else NotifyObservers(SaveRejected, send => send(reason));
        NotifyObservers(SaveFailed, send => send(reason));
    }

    private void NotifyReplaySaved(long id, string path, int seconds)
    {
        NotifyObservers(ReplayCaptureSaved, send => send(id, path, seconds));
        NotifyObservers(ReplaySaved, send => send(path, seconds));
    }

    private int _pendingAudioReads;
    private long _queuedAudioBytes;

    private bool UnderMediaPressure(long nextSnapshotBytes = 0) =>
        NativeArenaStorage.AllBytes + _audioBuffer.CapacityBytes + (_recorder?.QueuedBytes ?? 0) +
        Interlocked.Read(ref _queuedAudioBytes) + _historyAudio.Total + nextSnapshotBytes > ReplayVideoBuffer.MaximumCapacityBytes;

    /// <summary>
    /// Описание звуковых дорожек, снятое ДО остановки микшера. В терминальной
    /// блокировке захвата микшер останавливается (экономия устройств), но AAC-кодеры
    /// вместе с ним освобождаются, и FormatOf начал бы возвращать null — клип из
    /// сохранённого RAM-буфера записался бы без звука. Снимок форматов переживает
    /// остановку и используется при сохранении.
    /// </summary>
    private Dictionary<AudioTrackKind, Mp4AudioFormat>? _audioFormatsAfterStop;

    private void SnapshotAudioFormatsBeforeStop()
    {
        try
        {
            var snapshot = new Dictionary<AudioTrackKind, Mp4AudioFormat>(_audioFormatsAfterStop ?? []);
            foreach (var kind in Enum.GetValues<AudioTrackKind>())
                if (_audio.FormatOf(kind) is { } format) snapshot[kind] = format;
            _audioFormatsAfterStop = snapshot.Count > 0 ? snapshot : null;
        }
        catch (Exception ex)
        {
            Log.Warn("Audio", $"Описание звука перед остановкой не снято: {ex.Message}");
            _audioFormatsAfterStop = null;
        }
    }

    private Mp4AudioFormat? AudioFormatFor(AudioTrackKind kind) =>
        _audio.FormatOf(kind) ??
        (_audioFormatsAfterStop is { } snapshot && snapshot.TryGetValue(kind, out Mp4AudioFormat? format)
            ? format
            : null);

    private List<(AudioTrackKind Kind, Mp4AudioFormat Format)> ReplayTracks(long from, long to,
        AudioTrackMode? mode = null, List<AudioTrackKind>? missing = null)
    {
        // Доступность проверяем внутри окна снимка. Отключение устройства
        // не удаляет его старые данные, режим «только» исключает чужой источник.
        var candidates = ReplaySaver.TracksFor(mode ?? ActiveTrackMode, true, true);
        var tracks = new List<(AudioTrackKind, Mp4AudioFormat)>();
        foreach (var kind in candidates)
        {
            if (!_audioBuffer.ExpectedIn(kind, from, to)) continue;
            if (AudioFormatFor(kind) is not { } format)
            {
                if (missing == null) throw new InvalidDataException($"Описание дорожки {kind} недоступно");
                missing.Add(kind);
                continue;
            }
            tracks.Add((kind, format));
        }
        return tracks;
    }

    public readonly record struct SaveRequest(DateTime CapturedAt, long ThroughDts)
    {
        internal bool ResetAfterSave { get; init; }
        internal long PressedTicks { get; init; }
    }

    public SaveRequest CaptureSaveRequest(bool resetAfterSave = false) => new(DateTime.Now, _videoBuffer.LatestDts ?? long.MinValue) { PressedTicks = NowTicks(), ResetAfterSave = resetAfterSave };

    public void SaveReplay(int? secondsOverride = null) => SaveReplay(CaptureSaveRequest(), secondsOverride);

    public void SaveReplay(SaveRequest request, int? secondsOverride = null)
    {
        // Зовётся с потока интерфейса (хоткей, трей). Пока конвейер пересобирается,
        // замок жизненного цикла может быть занят надолго, и ждать его здесь значило
        // бы заморозить всё приложение. Тогда сохранение уходит в фон и ждёт там.
        if (Monitor.TryEnter(_lifecycle))
        {
            try { SaveReplayLocked(secondsOverride, request); }
            finally { Monitor.Exit(_lifecycle); }
            return;
        }

        if (Interlocked.Increment(ref _deferredSaves) > MaxPendingSaves)
        {
            Interlocked.Decrement(ref _deferredSaves);
            NotifySaveFailed(Loc.Text("Очередь сохранения заполнена.", "The save queue is full."));
            return;
        }

        Log.Info("Engine", "Сохранение ждёт пересборку конвейера");
        _ = Task.Run(() =>
        {
            bool taken = false;
            try
            {
                Monitor.TryEnter(_lifecycle, TimeSpan.FromSeconds(20), ref taken);
                if (taken) SaveReplayLocked(secondsOverride, request);
                else
                {
                    Log.Warn("Engine", "Сохранение не дождалось пересборки конвейера за 20 секунд");
                    NotifySaveFailed(Loc.Text("Захват перезапускается и не отвечает — клип не сохранён. Попробуйте ещё раз.", "Capture stopped responding during restart. The clip was not saved. Try again."));
                }
            }
            catch (Exception ex)
            {
                Log.Error("Engine", ex);
                NotifySaveFailed(ex.Message);
            }
            finally
            {
                if (taken) Monitor.Exit(_lifecycle);
                Interlocked.Decrement(ref _deferredSaves);
            }
        });
    }

    private void SaveReplayLocked(int? secondsOverride, SaveRequest request)
    {
        var clock = Stopwatch.StartNew();
        if (_state == EngineState.Stopped && !_hasRescuedParts)
        {
            NotifySaveFailed(Loc.Text("Повтор выключен — сохранять нечего", "Instant Replay is off. There is nothing to save."));
            return;
        }

        // Для одной записи кольца нет, хоткей не должен сохранять скрытую историю.
        if (_recordingOnly)
        {
            NotifySaveFailed(Loc.Text("Повтор выключен. Идёт запись в файл, она сохранится по кнопке «Стоп»", "Instant Replay is off. Press Stop to save the current recording."));
            return;
        }

        int pending = Volatile.Read(ref _saveCount);
        if (pending >= MaxPendingSaves || UnderMediaPressure())
        {
            NotifySaveFailed(Loc.Text("Очередь сохранения или лимит памяти исчерпаны. Новый момент не принят.", "The save queue is full or memory is low. This moment could not be saved."));
            return;
        }

        // При восстановлении сам захват может быть остановлен. Зафиксированная
        // история и части предыдущего формата остаются пригодными для записи.
        SnapshotLease? lease = null;
        RescuedPart[]? parts = null;
        try
        {
            long wanted = TimeSpan.FromSeconds(secondsOverride ?? ActiveReplaySeconds).Ticks;
            lease = CaptureReplayVideo(wanted, request.ThroughDts, out parts);
            if (lease == null)
            {
                if (TryQueueRescued(secondsOverride, request)) return;
                NotifySaveFailed(_state switch
                {
                    EngineState.Recovering => Loc.Text("Запись восстанавливается — в буфере пока нет кадров",
                        "Recording is recovering. The buffer is still empty."),
                    EngineState.CaptureBlocked => Loc.Text("Захват не восстановился, и в буфере ещё нет кадров",
                        "Capture failed to recover. The buffer is still empty."),
                    _ => Loc.Text("Буфер ещё пуст", "The replay buffer is still empty")
                });
                return;
            }

            long snapshotMs = clock.ElapsedMilliseconds;
            var tracks = ReplayTracks(lease.Start, lease.End, lease.TrackMode);
            // До первого копирования AAC в фоне может прийти ещё один хоткей.
            // Резервируем объём выбранных дорожек до публикации события о приёме.
            lease.AudioReservation = tracks.Sum(track => ReplayAudioBuffer.TrackCapacityBytes(
                track.Kind == AudioTrackKind.Mic ? ReplayAudioBuffer.MonoBitrate : ReplayAudioBuffer.StereoBitrate,
                lease.End - lease.Start));
            if (UnderMediaPressure(lease.AudioReservation))
            {
                lease.Dispose();
                foreach (var part in parts) part.Dispose();
                NotifySaveFailed(Loc.Text("Недостаточно памяти для звука повтора. Дождитесь окончания сохранения.",
                    "Not enough memory for replay audio. Wait for the current save to finish."));
                return;
            }
            string game = ClipGameOrDesktop(lease.Start, lease.End);
            _pipeline.Encoder?.RequestKeyframe();
            QueueSave(lease.Seconds, account =>
            {
                long audioStart = clock.ElapsedMilliseconds;
                var audio = WaitAndSnapshotAudio(lease.Start, lease.End, tracks);
                account(audio.PayloadBytes);
                long audioMs = clock.ElapsedMilliseconds - audioStart;
                return () =>
                {
                    Log.Info("Saver", $"Снимок видео {snapshotMs} мс, ожидание и снимок AAC {audioMs} мс");
                    string path = PublishReplay(lease, game, request.CapturedAt, audio, tracks);
                    Log.Info("Saver", $"До публикации {clock.ElapsedMilliseconds} мс, файл {path}");
                    return (path, lease.Seconds);
                };
            }, lease, parts, request.ResetAfterSave ? request.ThroughDts : null);
        }
        catch (Exception ex)
        {
            lease?.Dispose();
            if (parts != null) foreach (var part in parts) part.Dispose();
            Log.Error("Saver", ex);
            NotifySaveFailed(ex.Message);
        }
    }

    private SnapshotLease? CaptureReplayVideo(long wanted, long throughDts, out RescuedPart[] parts)
    {
        parts = [];
        lock (_rescueSync)
        {
            // Захват и список предыдущих частей должны относиться к одному
            // поколению, иначе одновременная смена формата продублирует снимок.
            var video = _videoBuffer.PinReplay(wanted, throughDts, out long token);
            if (video.Count == 0) return null;
            try
            {
                var format = Mp4VideoFormat.FromBitstream(ContainerCodec(_bufferCodec), _bufferWidth, _bufferHeight,
                    _bufferSequenceHeader ?? [], video[0].Span) with { FrameRate = _bufferFps };
                var lease = new SnapshotLease(_videoBuffer, token, video, format,
                    _trackModeAtRestart ?? ActiveTrackMode);
                parts = ClaimRescued(wanted, lease.End, throughDts);
                return lease;
            }
            catch
            {
                _videoBuffer.ReleaseSnapshot(token);
                video.Dispose();
                throw;
            }
        }
    }

    private string ClipGameOrDesktop(long start, long end)
    {
        try { return GameForClip(start, end); }
        catch (Exception ex) { Log.Warn("Saver", ex.Message); return "Desktop"; }
    }

    private string PublishReplay(SnapshotLease lease, string game, DateTime capturedAt, AudioSnapshot audio,
        List<(AudioTrackKind, Mp4AudioFormat)> tracks)
    {
        string path = ReserveFilePath(game, "replay", capturedAt);
        try
        {
            string published = SaveWithRescue(path, lease.Video, lease.Format, audio, tracks);
            lease.Commit();
            _storage.RegisterSaved(published);
            // «stats» не берёт _lifecycle. Остановка может ждать эту запись под тем же замком.
            _settings.Update(x => x.TotalReplaysSaved++, "stats");
            return published;
        }
        finally { ReleaseFilePath(path); }
    }

    private bool TryQueueRescued(int? secondsOverride, SaveRequest request)
    {
        long window = TimeSpan.FromSeconds(secondsOverride ?? ActiveReplaySeconds).Ticks;
        long at = request.PressedTicks == 0 ? NowTicks() : request.PressedTicks;
        long through = request.ThroughDts == long.MinValue ? at : request.ThroughDts;
        var parts = ClaimRescued(window, at, through);
        if (parts.Length == 0) return false;
        QueueSave(parts.Sum(p => p.Seconds), null, parts: parts, resetThrough: request.ResetAfterSave ? through : null);
        return true;
    }

    private bool PublishClaimed(RescuedPart[] parts, long? onlyId, ref (string Path, int Seconds)? saved)
    {
        bool complete = true;
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            long? id = i == parts.Length - 1 ? onlyId : null;
            try
            {
                string path = PublishRescued(part);
                if (part.MissingAudio.Count != 0)
                {
                    complete = false;
                    string absent = string.Join(", ", part.MissingAudio);
                    NotifySaveFailed(Loc.Text($"Часть сохранена без дорожек {absent}. Файл {path}",
                        $"Segment saved without {absent} audio. File {path}"), id);
                    continue;
                }
                if (id.HasValue) saved = (path, part.Seconds);
                else NotifyObservers(RecordingPartSaved, send => send(path));
            }
            catch (Exception ex)
            {
                complete = false;
                Log.Error("Saver", ex);
                NotifySaveFailed(Loc.Text(
                    $"Предыдущая часть не сохранена. Пока она в окне повтора, сохранение можно повторить. {ex.Message}",
                    $"Previous segment not saved. You can retry within the replay window. {ex.Message}"), id);
            }
        }
        return complete;
    }

    // Снимки AAC готовятся параллельно, публикация файлов остаётся последовательной.
    private void QueueSave(int seconds, Func<Action<long>, Func<(string Path, int Seconds)>>? prepare, SnapshotLease? lease = null,
        RescuedPart[]? parts = null, long? resetThrough = null)
    {
        Task previous = _saveTask ?? Task.CompletedTask;
        long reservation = lease?.AudioReservation ?? 0;
        Interlocked.Add(ref _queuedAudioBytes, reservation);
        Interlocked.Increment(ref _saveCount);
        Interlocked.Increment(ref _pendingAudioReads);
        if (_state == EngineState.Running) SetState(EngineState.Saving);
        long id = Interlocked.Increment(ref _nextSaveId);
        NotifyObservers(ReplayCaptureStarted, send => send(id, seconds));
        NotifyObservers(ReplayCaptured, send => send(seconds));
        _saveTask = Task.Run(async () =>
        {
            long held = reservation;
            void Account(long bytes)
            {
                long delta = bytes - reservation;
                reservation = 0;
                held += delta;
                Interlocked.Add(ref _queuedAudioBytes, delta);
            }

            (string Path, int Seconds)? saved = null;
            Func<(string Path, int Seconds)>? write = null;
            try
            {
                try
                {
                    write = prepare?.Invoke(Account);
                }
                finally
                {
                    if (Interlocked.Decrement(ref _pendingAudioReads) == 0)
                        ReleaseInactiveAudioBuffer();
                    await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    _saveWorker = this;
                }
                SaveProgress = 0;
                if (write is not null) saved = write();
            }
            catch (Exception ex)
            {
                Log.Error("Engine", ex);
                NotifySaveFailed(ex.Message, id);
            }
            finally
            {
                try
                {
                    lease?.Dispose();
                    bool partsOk = parts == null || PublishClaimed(parts, prepare == null ? id : null, ref saved);
                    if (saved is { } result)
                    {
                        if (partsOk && resetThrough is long cutoff)
                        {
                            try { DiscardPublishedReplay(cutoff); }
                            catch (Exception ex) { Log.Error("Saver", ex); }
                        }
                        NotifyReplaySaved(id, result.Path, result.Seconds);
                    }
                }
                finally
                {
                    if (parts != null) foreach (var part in parts) part.Dispose();
                    Interlocked.Add(ref _queuedAudioBytes, -held);
                    try { if (Interlocked.Decrement(ref _saveCount) == 0) CompleteSavingState(); }
                    finally { _saveWorker = null; }
                }
            }
        });
    }

    /// <summary>
    /// Дождаться, пока микшер сведёт звук до конца клипа, и снять его кадры.
    ///
    /// Звук сводится с отставанием в 0.2 с (см. AudioMixerEngine.MixLagTicks):
    /// снимок, взятый сразу, остался бы без последних долей секунды звука.
    /// </summary>
    private AudioSnapshot WaitAndSnapshotAudio(long clipStart, long clipEnd,
        IReadOnlyList<(AudioTrackKind Kind, Mp4AudioFormat Format)> tracks)
    {
        // У части до сбоя свой список дорожек. Пока запись ждала в очереди,
        // настройка режима звука уже могла измениться.
        if (tracks.Count == 0) return AudioSnapshot.Empty;
        var kinds = tracks.Select(t => t.Kind).ToArray();
        WaitForAudioUpTo(clipEnd, kinds);
        return _audioBuffer.SnapshotForClip(clipStart, clipEnd, Audio.AudioMixerEngine.SilentFrameOf, kinds);
    }

    /// <summary>
    /// Недоступная папка не исключает весь том. При заполнении тома
    /// повторная попытка допустима только на другом томе.
    /// </summary>
    private string SaveWithRescue(string file, VideoSnapshot video, Mp4VideoFormat videoFormat,
        AudioSnapshot audio, List<(AudioTrackKind, Mp4AudioFormat)> audioTracks)
    {
        Exception? firstError = null;
        string published = ReplayDestinations.Publish(file, target =>
            ReplaySaver.Save(target, video, videoFormat, audio, audioTracks, p => SaveProgress = p),
            _backupDirectories(), (error, directory) =>
            {
                firstError ??= error;
                Log.Warn("Saver", $"Папка {directory} не приняла клип: {error.Message}");
            });
        if (firstError != null)
            ReportWarning(Loc.English
                ? $"Recording folder unavailable ({firstError.Message}). Clip saved to {published}"
                : $"Папка записей недоступна ({firstError.Message}). Клип сохранён в {published}");
        return published;
    }

    private static IEnumerable<string> RescueDirectories()
    {
        yield return Path.Combine(SettingsManager.Dir, "Rescued");
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (IOException ex)
        {
            Log.Warn("Saver", $"Список запасных дисков недоступен: {ex.Message}");
            yield break;
        }
        foreach (var drive in drives)
        {
            bool usable;
            try { usable = drive.DriveType == DriveType.Fixed && drive.IsReady; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn("Saver", $"Диск {drive.Name} недоступен: {ex.Message}");
                continue;
            }
            if (usable) yield return Path.Combine(drive.RootDirectory.FullName, "Aura (запасная папка)");
        }
    }

    private static Mp4VideoCodec ContainerCodec(VideoCodec codec) => codec switch
    {
        VideoCodec.HEVC => Mp4VideoCodec.Hevc,
        VideoCodec.AV1 => Mp4VideoCodec.Av1,
        _ => Mp4VideoCodec.H264
    };

    /// <summary>Снимок и его место в арене: отпускаются вместе и ровно один раз.</summary>
    private sealed class SnapshotLease(ReplayVideoBuffer owner, long token, VideoSnapshot snapshot,
        Mp4VideoFormat format, AudioTrackMode trackMode) : IDisposable
    {
        private int _disposed;
        internal VideoSnapshot Video { get; } = snapshot;
        internal Mp4VideoFormat Format { get; } = format;
        internal AudioTrackMode TrackMode { get; } = trackMode;
        internal long Start { get; } = snapshot[0].PtsTicks;
        // Последний в порядке декодирования B-кадр может быть не последним по времени показа.
        internal long End { get; } = ReplaySaver.EndTicks(snapshot);
        internal long AudioReservation { get; set; }
        internal int Seconds => Math.Max(1, (int)Math.Round((End - Start) / (double)TimeSpan.TicksPerSecond));

        internal void Commit() => Release(commit: true);
        public void Dispose() => Release(commit: false);

        private void Release(bool commit)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                if (commit) owner.CommitReplay(token);
                else owner.ReleaseSnapshot(token);
            }
            finally { Video.Dispose(); }
        }
    }

    private string ReserveFilePath(string game, string fallbackPrefix, DateTime capturedAt)
    {
        var s = _settings.Current;
        lock (_pathSync)
        {
            string path = FileNaming.BuildPath(s.SaveRootPath, s.GroupByGame, s.FileNameTemplate, game,
                capturedAt, $"{s.VerticalResolution}p{s.Fps}", fallbackPrefix,
                candidate => FileNaming.Exists(candidate) || _reservedPaths.Contains(candidate));
            _reservedPaths.Add(path);
            return path;
        }
    }

    private void ReleaseFilePath(string path)
    {
        lock (_pathSync) _reservedPaths.Remove(path);
    }
}
