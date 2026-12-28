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
    private int _saveCount;
    private long _queuedAudioBytes;

    private bool UnderMediaPressure() =>
        NativeArenaStorage.AllBytes + _audioBuffer.CapacityBytes + (_recorder?.QueuedBytes ?? 0) +
        Interlocked.Read(ref _queuedAudioBytes) > ReplayVideoBuffer.MaximumCapacityBytes;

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
            var s = _settings.Current;
            var snapshot = new Dictionary<AudioTrackKind, Mp4AudioFormat>();
            foreach (var kind in ReplaySaver.TracksFor(s.TrackMode, s.CaptureGameAudio, s.CaptureMicrophone))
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

    public void SaveReplay(int? secondsOverride = null)
    {
        // Зовётся с потока интерфейса (хоткей, трей). Пока конвейер пересобирается,
        // замок жизненного цикла может быть занят надолго, и ждать его здесь значило
        // бы заморозить всё приложение. Тогда сохранение уходит в фон и ждёт там.
        DateTime capturedAt = DateTime.Now;
        long throughDts = _videoBuffer.LatestDts ?? long.MinValue;
        if (Monitor.TryEnter(_lifecycle))
        {
            try { SaveReplayLocked(secondsOverride, capturedAt, throughDts); }
            finally { Monitor.Exit(_lifecycle); }
            return;
        }

        Log.Info("Engine", "Сохранение ждёт пересборку конвейера");
        _ = Task.Run(() =>
        {
            if (!Monitor.TryEnter(_lifecycle, TimeSpan.FromSeconds(20)))
            {
                Log.Warn("Engine", "Сохранение не дождалось пересборки конвейера за 20 секунд");
                SaveFailed?.Invoke(Loc.Text("Захват перезапускается и не отвечает — клип не сохранён. Попробуйте ещё раз.", "Capture stopped responding during restart. The clip was not saved. Try again."));
                return;
            }
            try { SaveReplayLocked(secondsOverride, capturedAt, throughDts); }
            catch (Exception ex)
            {
                Log.Error("Engine", ex);
                SaveFailed?.Invoke(ex.Message);
            }
            finally { Monitor.Exit(_lifecycle); }
        });
    }

    private void SaveReplayLocked(int? secondsOverride, DateTime capturedAt, long throughDts)
    {
        var saveClock = System.Diagnostics.Stopwatch.StartNew();
        if (_state == EngineState.Stopped)
        {
            SaveFailed?.Invoke(Loc.Text("Повтор выключен — сохранять нечего", "Instant Replay is off. There is nothing to save."));
            return;
        }

        // Конвейер поднят только ради записи в файл. Буфер при этом копится лишь
        // для непрерывности записи, и клип из него человек не заказывал: раньше
        // хоткей молча сохранял «повтор», которого в интерфейсе нет.
        if (_recordingOnly)
        {
            SaveFailed?.Invoke(Loc.Text("Повтор выключен. Идёт запись в файл, она сохранится по кнопке «Стоп»", "Instant Replay is off. Press Stop to save the current recording."));
            return;
        }

        int pending = Volatile.Read(ref _saveCount);
        if (pending >= MaxPendingSaves || pending > 0 && UnderMediaPressure())
        {
            SaveFailed?.Invoke(Loc.Text("Очередь сохранения или лимит памяти исчерпаны. Новый момент не принят.", "The save queue is full or memory is low. This moment could not be saved."));
            return;
        }

        // Состояние Recovering сохранению не мешает: захват пересобирается, но буфер
        // со всеми кадрами и описанием потока лежит в памяти. Раньше нажатие во время
        // восстановления терялось молча — ровно в тот момент, когда игра дёрнулась.
        byte[]? sequenceHeaderSnapshot;
        long totalVideoBytes;
        lock (_rescueSync)
        {
            sequenceHeaderSnapshot = _bufferSequenceHeader;
            totalVideoBytes = _videoBuffer.TotalBytes;
        }
        if (totalVideoBytes == 0 || sequenceHeaderSnapshot is null && _bufferCodec != VideoCodec.AV1)
        {
            // Новый энкодер ещё ничего не накопил, но часть до сбоя лежит в памяти.
            // Запись файла в фоне: здесь держится замок жизненного цикла.
            if (TryQueueRescued(secondsOverride)) return;
            SaveFailed?.Invoke(_state switch
            {
                EngineState.Recovering => Loc.Text("Запись восстанавливается — в буфере пока нет кадров", "Recording is recovering. The buffer is still empty."),
                EngineState.CaptureBlocked => Loc.Text("Захват не восстановился, и в буфере ещё нет кадров", "Capture failed to recover. The buffer is still empty."),
                _ => Loc.Text("Буфер ещё пуст", "The replay buffer is still empty")
            });
            return;
        }

        var s = _settings.Current;
        long wanted = TimeSpan.FromSeconds(secondsOverride ?? s.ReplayLengthSeconds).Ticks;
        long snapshotStart = saveClock.ElapsedMilliseconds;
        VideoSnapshot video;
        long snapshotToken;
        VideoCodec bufferCodec;
        int bufferWidth, bufferHeight, bufferFps;
        lock (_rescueSync)
        {
            video = _videoBuffer.PinReplay(wanted, throughDts, out snapshotToken);
            sequenceHeaderSnapshot = _bufferSequenceHeader;
            bufferCodec = _bufferCodec;
            bufferWidth = _bufferWidth;
            bufferHeight = _bufferHeight;
            bufferFps = _bufferFps;
        }
        long snapshotMs = saveClock.ElapsedMilliseconds - snapshotStart;
        var lease = new SnapshotLease(_videoBuffer, snapshotToken, video);
        if (video.Count == 0)
        {
            lease.Dispose();
            // Пока хоткей ждал _lifecycle, в новой арене уже могли появиться
            // кадры, но все они ПОСЛЕ нажатия. Ищем старый снимок.
            if (TryQueueRescued(secondsOverride)) return;
            SaveFailed?.Invoke(Loc.Text("Буфер ещё пуст", "The replay buffer is still empty"));
            return;
        }

        Mp4VideoFormat videoFormat;
        try
        {
            videoFormat = Mp4VideoFormat.FromBitstream(ContainerCodec(bufferCodec), bufferWidth, bufferHeight,
                                                       sequenceHeaderSnapshot ?? [], video[0].Span)
                          with { FrameRate = bufferFps };
        }
        catch (Exception ex)
        {
            lease.Dispose();
            Log.Error("Engine", ex);
            SaveFailed?.Invoke((Loc.English ? $"Could not parse the video stream: {ex.Message}" : $"Не удалось разобрать поток кодека: {ex.Message}"));
            return;
        }

        var audioTracks = new List<(AudioTrackKind, Mp4AudioFormat)>();
        foreach (var kind in ReplaySaver.TracksFor(s.TrackMode, s.CaptureGameAudio, s.CaptureMicrophone))
            if (AudioFormatFor(kind) is { } format) audioTracks.Add((kind, format));

        // Игра — по тому, что было на экране, пока копился буфер (см. GameForClip).
        // Имя файла подбирает уже фоновая задача: подбор упирается в диск, а этот
        // метод держит замок всего жизненного цикла конвейера.
        string game;
        try { game = GameForClip(); }
        catch (Exception ex) { Log.Warn("Saver", ex.Message); game = "Desktop"; }
        // Конец клипа — самое позднее время ПОКАЗА. С B-кадрами последний кадр в
        // порядке декодирования показывается раньше предыдущих, и по нему звук
        // обрезался бы на пару кадров раньше картинки.
        long lastPts = video[video.Count - 1].PtsTicks;
        for (int i = Math.Max(0, video.Count - 8); i < video.Count; i++)
            lastPts = Math.Max(lastPts, video[i].PtsTicks);
        int seconds = (int)Math.Round(TimeSpan.FromTicks(lastPts - video[0].PtsTicks).TotalSeconds);
        long clipStart = video[0].PtsTicks;
        long clipEnd = lastPts + Math.Max(0, video[video.Count - 1].DurationTicks);

        // Начинаем новый GOP сразу, не теряя время ожидания AAC и диска.
        // До успешной публикации старый повтор остаётся доступен для повтора попытки.
        _pipeline.Encoder?.RequestKeyframe();
        var partBeforeGap = ClaimRescued(wanted);
        QueueSave(Math.Max(seconds, 1), account =>
        {
            long audioStart = saveClock.ElapsedMilliseconds;
            var audio = WaitAndSnapshotAudio(clipStart, clipEnd, audioTracks);
            account(audio.PayloadBytes);
            long audioMs = saveClock.ElapsedMilliseconds - audioStart;
            return () =>
            {
                string? file = null;
                try
                {
                    file = ReserveFilePath(game, "replay", capturedAt);
                    Log.Info("Saver", $"До записи: {saveClock.ElapsedMilliseconds} мс с начала обработки сохранения, " +
                                      $"снимок видео {snapshotMs} мс, ожидание/снимок AAC {audioMs} мс; файл {file}");
                    string published = SaveWithRescue(file, video, videoFormat, audio, audioTracks);
                    _videoBuffer.CommitReplay(snapshotToken);
                    _storage.RegisterSaved(published);
                    VerifyPublished(published, (clipEnd - clipStart) / (double)TimeSpan.TicksPerSecond, audioTracks.Count);
                    // ГРУППА ОБЯЗАНА ОСТАВАТЬСЯ "stats": обработчик групп video/audio/replay
                    // берёт _lifecycle, а Stop() в это время ждёт ЭТУ задачу под тем же замком.
                    _settings.Update(x => x.TotalReplaysSaved++, "stats");
                    ReplaySaved?.Invoke(published, Math.Max(seconds, 1));
                    Log.Info("Saver", $"До уведомления включительно: {saveClock.ElapsedMilliseconds} мс с начала обработки сохранения; файл {published}");
                }
                finally { if (file is not null) ReleaseFilePath(file); }
            };
        }, lease, partBeforeGap);
    }

    private void VerifyPublished(string path, double? seconds, int? tracks)
    {
        try { Mp4Trim.Verify(path, seconds, tracks); }
        catch (Exception ex)
        {
            Log.Warn("Saver", $"Проверка {path}: {ex.Message}");
            Warning?.Invoke((Loc.English ? $"Check “{Path.GetFileName(path)}”: {ex.Message}. The file is still on disk." : $"Проверьте «{Path.GetFileName(path)}»: {ex.Message}. Файл оставлен на диске."));
        }
    }

    private bool TryQueueRescued(int? secondsOverride)
    {
        long window = TimeSpan.FromSeconds(secondsOverride ?? _settings.Current.ReplayLengthSeconds).Ticks;
        if (ClaimRescued(window) is not { } part) return false;
        QueueSave(part.Seconds, null, part: part);
        return true;
    }

    private void PublishClaimed(RescuedPart part, AudioSnapshot audio, bool only)
    {
        if (PublishRescued(part, audio) is { } saved)
        {
            if (only) ReplaySaved?.Invoke(saved.Path, saved.Seconds);
            else RecordingPartSaved?.Invoke(saved.Path);
        }
        else SaveFailed?.Invoke(Loc.Text("Не удалось записать часть повтора до сбоя", "Could not save the replay segment from before the error"));
    }

    // Снимки AAC обеих частей готовим ДО ожидания диска. Пишем последовательно;
    // ожидание последней задачи при Stop покрывает всю цепочку.
    private void QueueSave(int seconds, Func<Action<long>, Action>? prepare, SnapshotLease? lease = null, RescuedPart? part = null)
    {
        Task previous = _saveTask ?? Task.CompletedTask;
        Interlocked.Increment(ref _saveCount);
        if (_state == EngineState.Running) SetState(EngineState.Saving);
        _saveTask = Task.Run(async () =>
        {
            long held = 0;
            void Account(long bytes)
            {
                held += bytes;
                Interlocked.Add(ref _queuedAudioBytes, bytes);
            }

            Action? write = null;
            AudioSnapshot earlier = AudioSnapshot.Empty;
            try
            {
                try
                {
                    if (part != null)
                    {
                        try
                        {
                            earlier = WaitAndSnapshotAudio(part.StartTicks, part.EndTicks, part.AudioTracks);
                            Account(earlier.PayloadBytes);
                        }
                        catch (Exception ex) { Log.Warn("Saver", $"Звук части до сбоя недоступен: {ex.Message}"); }
                    }
                    write = prepare?.Invoke(Account);
                }
                finally
                {
                    await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    _saveWorker = this;
                }
                SaveProgress = 0;
                write?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Error("Engine", ex);
                SaveFailed?.Invoke(ex.Message);
            }
            finally
            {
                try
                {
                    lease?.Dispose();
                    if (part != null) PublishClaimed(part, earlier, prepare == null);
                }
                finally
                {
                    part?.Lease.Dispose();
                    Interlocked.Add(ref _queuedAudioBytes, -held);
                    try { if (Interlocked.Decrement(ref _saveCount) == 0) CompleteSavingState(); }
                    finally { _saveWorker = null; }
                }
            }
        });
        try { ReplayCaptured?.Invoke(seconds); }
        catch (Exception ex) { Log.Warn("Saver", $"Уведомление о фиксации: {ex.Message}"); }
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
        if (_audio.IsRunning)
        {
            long need = clipEnd + ReplayAudioBuffer.FrameTicks * 2;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (_audio.IsRunning && _audio.MixedUpToTicks < need && clock.ElapsedMilliseconds < 1000)
                Thread.Sleep(20);
        }
        return _audioBuffer.Snapshot(clipStart, clipEnd, Audio.AudioMixerEngine.SilentFrameOf,
                                     tracks.Select(t => t.Kind).ToArray());
    }

    /// <summary>
    /// Записать клип; если не вышло — попробовать запасную папку на другом диске.
    ///
    /// Даже если пользователь закрыл захват, неудача записи раньше
    /// означала потерянный клип. Кончилось место, отвалился внешний диск, папку
    /// заблокировал антивирус — клип всё равно должен где-то оказаться.
    /// </summary>
    private string SaveWithRescue(string file, VideoSnapshot video, Mp4VideoFormat videoFormat,
        AudioSnapshot audio, List<(AudioTrackKind, Mp4AudioFormat)> audioTracks)
    {
        try
        {
            DiskSpace.Require(file, video.TotalBytes, Loc.Text("клипа", "the clip"));
            return ReplaySaver.Save(file, video, videoFormat, audio, audioTracks,
                                    p => SaveProgress = p);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            long needed = video.TotalBytes + DiskSpace.SafetyMarginBytes;
            string? rescue = RescueDirectory(file, needed);
            if (rescue is null) throw;

            string target = FileNaming.NextAvailablePath(Path.Combine(rescue, Path.GetFileName(file)), File.Exists);
            Log.Warn("Engine", $"Клип не записался в папку записей ({ex.Message}) — сохраняю в {target}");
            string published = ReplaySaver.Save(target, video, videoFormat, audio, audioTracks,
                                                p => SaveProgress = p);
            Warning?.Invoke((Loc.English ? $"Recording folder unavailable ({ex.Message}). Saved the clip to a backup folder: {published}" : $"Папка записей недоступна ({ex.Message}). Клип сохранён в запасную папку: {published}"));
            return published;
        }
    }

    /// <summary>Запасная папка на ДРУГОМ диске, где есть место; null — такой нет.</summary>
    private static string? RescueDirectory(string failedPath, long neededBytes)
    {
        string failedRoot;
        try { failedRoot = Path.GetPathRoot(Path.GetFullPath(failedPath)) ?? ""; }
        catch { failedRoot = ""; }

        var candidates = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Aura", "Rescued")
        };
        try
        {
            candidates.AddRange(DriveInfo.GetDrives()
                .Where(d => d.IsReady && d.DriveType == DriveType.Fixed)
                .OrderByDescending(d => d.AvailableFreeSpace)
                .Select(d => Path.Combine(d.RootDirectory.FullName, "Aura (запасная папка)")));
        }
        catch { }

        foreach (string dir in candidates)
        {
            string root;
            try { root = Path.GetPathRoot(dir) ?? ""; } catch { continue; }
            if (string.Equals(root, failedRoot, StringComparison.OrdinalIgnoreCase)) continue;
            if (DiskSpace.FreeBytes(root) is long free && free < neededBytes) continue;
            try
            {
                Directory.CreateDirectory(dir);
                return dir;
            }
            catch { }
        }
        return null;
    }

    private static Mp4VideoCodec ContainerCodec(VideoCodec codec) => codec switch
    {
        VideoCodec.HEVC => Mp4VideoCodec.Hevc,
        VideoCodec.AV1 => Mp4VideoCodec.Av1,
        _ => Mp4VideoCodec.H264
    };

    /// <summary>Снимок и его место в арене: отпускаются вместе и ровно один раз.</summary>
    private sealed class SnapshotLease(ReplayVideoBuffer owner, long token, VideoSnapshot snapshot) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { owner.ReleaseSnapshot(token); }
            finally { snapshot.Dispose(); }
        }
    }

    private string ReserveFilePath(string game, string fallbackPrefix, DateTime capturedAt)
    {
        var s = _settings.Current;
        lock (_pathSync)
        {
            string path = FileNaming.BuildPath(s.SaveRootPath, s.GroupByGame, s.FileNameTemplate, game,
                capturedAt, $"{s.VerticalResolution}p{s.Fps}", fallbackPrefix,
                candidate => File.Exists(candidate) || File.Exists(candidate + ".part") || _reservedPaths.Contains(candidate));
            _reservedPaths.Add(path);
            return path;
        }
    }

    private void ReleaseFilePath(string path)
    {
        lock (_pathSync) _reservedPaths.Remove(path);
    }
}
