using Aura.Core.Buffering;
using Aura.Core.Logging;
using Aura.Core.Saving.Mp4;
using Aura.Core.Settings;
using Aura.Core.Storage;

namespace Aura.Core.Saving;

/// <summary>
/// Сохранение повтора в MP4: снимок буфера (готовое видео и готовый AAC) просто
/// раскладывается в файл своим мультиплексором (<see cref="Mp4ProgressiveWriter"/>).
///
/// Здесь нет ни одного кодека и ни одного объекта Media Foundation: раньше звук
/// перекодировался в AAC прямо во время сохранения, писатель MF держал сэмплы,
/// арену приходилось закреплять, а темп подачи — сдерживать через
/// недокументированную статистику писателя. Теперь сохранение — это чтение
/// памяти и последовательная запись на диск.
/// </summary>
public static class ReplaySaver
{
    /// <summary>Какие дорожки кладём в файл при данном режиме и том, что есть в снимке.</summary>
    public static List<AudioTrackKind> TracksFor(AudioTrackMode mode, bool hasGame, bool hasMic)
    {
        bool wantGame = hasGame && mode is not AudioTrackMode.MicOnly;
        bool wantMic = hasMic && mode is not AudioTrackMode.GameOnly;
        if (!wantGame && !wantMic) return [];
        if (mode == AudioTrackMode.Separate && wantGame && wantMic)
            return [AudioTrackKind.Game, AudioTrackKind.Mic];
        return [!wantMic ? AudioTrackKind.Game
              : !wantGame ? AudioTrackKind.Mic
              : AudioTrackKind.Mixed];
    }

    /// <summary>
    /// Записать клип. Таблицы MP4 и точный размер файла рассчитываются заранее,
    /// файл «.part» создаётся с предварительным выделением места (PreallocationSize),
    /// заполняется последовательно, сбрасывается в кэш ОС и переименовывается только
    /// после успешной записи: незавершённый файл не носит имени клипа и не попадает
    /// в библиотеку. Возвращает путь опубликованного файла.
    ///
    /// Как и в OBS / ShadowPlay, принудительный FlushFileBuffers (Flush(true)) здесь
    /// не вызывается: под игрой на общем диске он блокировал поток на десятки секунд,
    /// удерживал снимок в арене до переполнения буфера и всё равно не защищал от
    /// потери данных при падении ОС так, чтобы платить за это простоями при каждом клипе.
    /// Запись в системный кэш + Flush() + закрытие дескриптора + переименование
    /// гарантируют целостность при падении процесса или нехватке места, и файл
    /// сразу доступен для чтения из кэша ОС, пока Lazy Writer сбрасывает его на SSD.
    /// </summary>
    public static string Save(
        string filePath,
        VideoSnapshot video,
        Mp4VideoFormat videoFormat,
        AudioSnapshot audio,
        IReadOnlyList<(AudioTrackKind Kind, Mp4AudioFormat Format)> audioTracks,
        Action<double>? progress = null)
    {
        if (video.Count == 0) throw new InvalidOperationException("Видеобуфер пуст");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        long baseTicks = video[0].PtsTicks;
        double clipSeconds = (video[video.Count - 1].PtsTicks - baseTicks) / 10_000_000.0;

        var inputs = new List<Mp4AudioInput>();
        int audioFrames = 0;
        foreach (var (kind, format) in audioTracks)
        {
            var track = audio[kind];
            if (track is null || track.Frames.Count == 0) continue;
            inputs.Add(new Mp4AudioInput(format, track.Frames, track.FirstPtsTicks - baseTicks));
            audioFrames += track.Frames.Count;
        }

        var prepared = Mp4ProgressiveWriter.Prepare(videoFormat, new SnapshotSource(video), inputs);
        long prepareMs = sw.ElapsedMilliseconds;

        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        string partPath = filePath + ".part";
        long fileBytes;
        long openMs, writeMs, bufferedFlushMs;
        bool opened = false, written = false;
        try
        {
            long openStart = sw.ElapsedMilliseconds;
            using (var file = OpenPartFile(partPath, prepared.TotalBytes))
            {
                opened = true;
                openMs = sw.ElapsedMilliseconds - openStart;
                long writeStart = sw.ElapsedMilliseconds;
                long last = writeStart, longest = 0;
                double slowAt = 0;
                fileBytes = prepared.WriteTo(file, fraction =>
                {
                    long now = sw.ElapsedMilliseconds;
                    if (now - last > longest) { longest = now - last; slowAt = fraction; }
                    last = now;
                    progress?.Invoke(fraction);
                });
                if (longest >= 250)
                    Log.Warn("Saver", $"Долгий участок записи: {longest} мс около {slowAt:P0} файла");
                writeMs = sw.ElapsedMilliseconds - writeStart;
                long bufferedFlushStart = sw.ElapsedMilliseconds;
                file.Flush();
                bufferedFlushMs = sw.ElapsedMilliseconds - bufferedFlushStart;
            }
            if (fileBytes != new FileInfo(partPath).Length)
                throw new InvalidDataException("Размер записанного клипа не соответствует таблицам MP4");
            written = true;
        }
        catch (IOException ex) when (DiskFull(ex))
        {
            throw new InsufficientDiskSpaceException(
                $"Клип не поместился на диск: закончилось место в {Path.GetPathRoot(filePath)}. " +
                "Освободите место или выберите другую папку записей.");
        }
        finally
        {
            if (opened && !written)
            {
                try { File.Delete(partPath); }
                catch (Exception ex) { Log.Warn("Saver", $"Не удалось убрать незавершённый файл: {ex.Message}"); }
            }
        }

        long publishStart = sw.ElapsedMilliseconds;
        string published = Publish(partPath, filePath);
        long ms = sw.ElapsedMilliseconds;
        string fps = clipSeconds > 0.5 ? $", реально {video.Count / clipSeconds:F1} fps" : "";
        Log.Info("Saver", $"Сохранено: {published} ({videoFormat.Width}x{videoFormat.Height}, {video.Count} кадров за {clipSeconds:F1} с{fps}, " +
                          $"звук: {inputs.Count} дорожк., {audioFrames} кадров AAC); " +
                          $"{fileBytes / (1024 * 1024)} МБ за {ms} мс" +
                          (ms > 0 ? $", {fileBytes / 1024.0 / 1024 / (ms / 1000.0):F0} МБ/с" : ""));
        Log.Info("Saver", $"Этапы: подготовка таблиц {prepareMs} мс, открытие+prealloc {openMs} мс, " +
                          $"запись в FileStream {writeMs} мс, Flush {bufferedFlushMs} мс, " +
                          $"публикация {ms - publishStart} мс");
        return published;
    }

    private static FileStream OpenPartFile(string partPath, long preallocationSize)
    {
        try
        {
            return new FileStream(partPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.Read,
                BufferSize = 1 << 20,
                Options = FileOptions.SequentialScan,
                PreallocationSize = preallocationSize,
            });
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) == 0x32 /* ERROR_NOT_SUPPORTED */)
        {
            return new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                                  1 << 20, FileOptions.SequentialScan);
        }
    }

    internal static bool DiskFull(IOException ex) =>
        (ex.HResult & 0xFFFF) is 0x70 /* ERROR_DISK_FULL */ or 0x27 /* ERROR_HANDLE_DISK_FULL */;

    private static string Publish(string partPath, string filePath)
    {
        try
        {
            File.Move(partPath, filePath);
            return filePath;
        }
        catch (Exception ex)
        {
            string recovered = FileNaming.NextAvailablePath(filePath, File.Exists);
            try
            {
                File.Move(partPath, recovered);
                Log.Warn("Saver", $"Имя клипа оказалось занято ({ex.Message}); сохранено как {recovered}");
                return recovered;
            }
            catch (Exception recoveryEx)
            {
                Log.Error("Saver", $"Клип записан, но не опубликован: {recoveryEx.Message}. " +
                                   $"Файл остался как {partPath}");
                throw new IOException(
                    $"Клип записан, но не опубликован. Готовый файл сохранён как «{partPath}».", recoveryEx);
            }
        }
    }

    /// <summary>Кадры снимка для мультиплексора: время от начала клипа.</summary>
    private sealed class SnapshotSource(VideoSnapshot snapshot) : IMp4VideoSource
    {
        private readonly long _base = snapshot[0].PtsTicks;

        public int Count => snapshot.Count;
        public ReadOnlySpan<byte> Data(int index) => snapshot[index].Span;
        public long Pts(int index) => snapshot[index].PtsTicks - _base;
        public long Dts(int index) => snapshot[index].DtsTicks - _base;
        public bool IsKeyframe(int index) => snapshot[index].IsKeyframe;
        public long LastDuration => Math.Max(1, snapshot[snapshot.Count - 1].DurationTicks);
    }
}
