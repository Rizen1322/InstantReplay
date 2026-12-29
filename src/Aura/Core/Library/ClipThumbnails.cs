using System.Security.Cryptography;
using System.Windows.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;
using Aura.Core.Logging;
using Aura.Core.Settings;

namespace Aura.Core.Library;

/// <summary>
/// Миниатюры и метаданные (длительность, разрешение) для карточек библиотеки.
///
/// Кадр берём у системного поставщика миниатюр (та же картинка, что показывает
/// проводник) — это дешевле, чем поднимать свой декодер ради одного кадра.
///
/// Два правила, выстраданных на коллекции из полутора сотен клипов:
///
/// 1. ВСЯ работа с диском и системой — в фоновом потоке. Раньше продолжения
///    возвращались в UI-поток, и прокрутка панорамы намертво вешала окно: каждый
///    видимый клип тянул за собой обращение к shell, чтение кэша и декодирование.
///    В UI-поток возвращаемся только чтобы создать BitmapImage.
///
/// 2. В кэше храним JPEG, а не то, что отдала система. Системный поставщик отдаёт
///    несжатый BMP — 600+ КБ на кадр; на 150 клипов это сотни мегабайт чтения и
///    декодирования. JPEG того же размера весит ~40 КБ.
/// </summary>
public static class ClipThumbnails
{
    private static readonly string CacheDir = Path.Combine(SettingsManager.Dir, "thumbs");
    private static SettingsManager? _settings;
    private static long _nextCacheWarning;

    // Недоступный диск вызывает одну и ту же ошибку у всей ленты. Превью
    // остаётся пригодным для показа и при отказе дискового кэша.
    private static void WarnCache(string operation, Exception error)
    {
        long now = Environment.TickCount64, next = Volatile.Read(ref _nextCacheWarning);
        if (now < next || Interlocked.CompareExchange(ref _nextCacheWarning, now + 60_000, next) != next) return;
        Log.Warn("Library", $"Кэш миниатюр, {operation}: {error.Message}");
    }

    internal static void Configure(SettingsManager settings) => _settings = settings;

    private static bool CacheEnabled => _settings is { } settings &&
        ThumbnailCacheFiles.IsSeparate(CacheDir, settings.Current);

    private static IEnumerable<FileInfo> CacheEntries() => _settings is { } settings
        ? ThumbnailCacheFiles.Enumerate(CacheDir, settings.Current) : [];

    /// <summary>Ширина миниатюры в кэше: с запасом под карточку 288 px и HiDPI.</summary>
    private const uint ThumbWidth = 420;

    /// <summary>
    /// Не больше двух одновременных обращений к системе: поставщик миниатюр для видео
    /// сам по себе не бесплатный, а сетка при быстрой прокрутке просит десятки штук.
    /// </summary>
    private static readonly SemaphoreSlim Gate = new(2);

    /// <summary>
    /// Сколько запросов ждёт очереди. При быстрой прокрутке заявок набегает больше,
    /// чем есть смысла выполнять: экран уже уехал. Лишние отбрасываем — карточка
    /// попросит кадр заново, когда снова окажется в поле зрения.
    /// </summary>
    private static int _pending;
    private const int MaxPending = 16;

    /// <summary>Чем закончилась попытка получить кадр.</summary>
    public enum ThumbResult
    {
        /// <summary>Уже запрашивали для этого файла или очередь переполнена.</summary>
        Skipped,
        /// <summary>Кадр получен.</summary>
        Ok,
        /// <summary>Система вернула иконку файла вместо кадра — обычно нет декодера (HEVC).</summary>
        NoDecoder,
        Failed
    }

    /// <summary>Результат фоновой части: байты картинки и метаданные.</summary>
    private sealed record Payload(byte[]? Image, TimeSpan? Duration, string? Resolution, bool NoDecoder);

    /// <summary>
    /// Догрузить миниатюру и метаданные элемента. Вызывать из UI-потока: тяжёлая часть
    /// уедет в фон сама, а вернувшись, метод создаст BitmapImage там, где положено.
    /// Ошибки не пробрасываются — карточка просто останется с заглушкой.
    /// </summary>
    public static async Task<ThumbResult> LoadAsync(ClipItem item)
    {
        if (item.ThumbRequested) return ThumbResult.Skipped;

        // Очередь переполнена — не помечаем элемент запрошенным, попросит позже
        if (Volatile.Read(ref _pending) >= MaxPending) return ThumbResult.Skipped;

        item.ThumbRequested = true;
        Interlocked.Increment(ref _pending);

        Payload payload;
        try
        {
            payload = await FetchSharedAsync(item);
        }
        catch (Exception ex)
        {
            Log.Warn("Library", $"Миниатюра «{item.FileName}»: {ex.Message}");
            return ThumbResult.Failed;
        }
        finally
        {
            Interlocked.Decrement(ref _pending);
        }

        if (payload.Duration is not null) item.Duration = payload.Duration;
        if (payload.Resolution is not null) item.Resolution = payload.Resolution;

        if (payload.Image is null || payload.Image.Length == 0)
            return payload.NoDecoder ? ThumbResult.NoDecoder : ThumbResult.Failed;

        try
        {
            // WPF-картинку можно собрать и заморозить прямо здесь: замороженная
            // BitmapImage безопасна для любого потока, ждать UI не нужно.
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = (int)ThumbWidth;
            image.StreamSource = new MemoryStream(payload.Image);
            image.EndInit();
            image.Freeze();
            item.Thumbnail = image;
            return ThumbResult.Ok;
        }
        catch (Exception ex)
        {
            Log.Warn("Library", $"Миниатюра «{item.FileName}»: {ex.Message}");
            return ThumbResult.Failed;
        }
    }

    /// <summary>
    /// Запросы кадра одного файла в полёте. Главный экран и «Клипы» держат свои
    /// карточки одного и того же клипа, и раньше обе шли за кадром одновременно:
    /// одна писала .thumb, пока вторая его читала, и в лог летело «файл занят
    /// другим процессом». Теперь второй запрос ждёт первый.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<Payload>> InFlight = new();

    private static async Task<(TimeSpan? Duration, string? Resolution)> ReadPropertiesAsync(
        StorageFile file, bool image, CancellationToken ct)
    {
        if (image)
        {
            var props = await file.Properties.GetImagePropertiesAsync().AsTask(ct).ConfigureAwait(false);
            return (null, props.Width > 0 ? $"{props.Width}×{props.Height}" : null);
        }
        var video = await file.Properties.GetVideoPropertiesAsync().AsTask(ct).ConfigureAwait(false);
        return (video.Duration > TimeSpan.Zero ? video.Duration : null, video.Width > 0 ? $"{video.Width}×{video.Height}" : null);
    }

    // Вне экрана фильтрам нужны только свойства файла. Не создаём миниатюру
    // и не занимаем очередь видимых карточек декодированием JPEG.
    internal static async Task<(TimeSpan? Duration, string? Resolution)> ReadMetadataAsync(ClipItem item, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(item.FullPath).AsTask(ct).ConfigureAwait(false);
            return await ReadPropertiesAsync(file, item.IsScreenshot || item.IsGif, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Info("Library", $"Метаданные «{item.FileName}»: {ex.Message}");
            return default;
        }
        finally { Gate.Release(); }
    }

    private static async Task<Payload> FetchSharedAsync(ClipItem item)
    {
        string key = CacheKey(item);
        var task = InFlight.GetOrAdd(key, _ => Task.Run(() => FetchAsync(item, key)));
        try { return await task.ConfigureAwait(false); }
        finally { InFlight.TryRemove(new KeyValuePair<string, Task<Payload>>(key, task)); }
    }

    /// <summary>Фоновая часть: кэш или система. UI-потока здесь нет вообще.</summary>
    private static async Task<Payload> FetchAsync(ClipItem item, string key)
    {
        string thumbFile = Path.Combine(CacheDir, key + ".thumb");
        string metaFile = Path.Combine(CacheDir, key + ".meta");

        TimeSpan? duration = null;
        string? resolution = null;

        if (CacheEnabled && File.Exists(thumbFile) && await ReadSharedAsync(thumbFile).ConfigureAwait(false) is { } cached)
        {
            if (File.Exists(metaFile) && await ReadSharedAsync(metaFile).ConfigureAwait(false) is { } meta)
                ParseMeta(System.Text.Encoding.UTF8.GetString(meta), ref duration, ref resolution);
            return new Payload(cached, duration, resolution, false);
        }

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(item.FullPath).AsTask().ConfigureAwait(false);

            bool isVisualImage = item.IsScreenshot || item.IsGif;
            try { (duration, resolution) = await ReadPropertiesAsync(file, isVisualImage, default).ConfigureAwait(false); }
            catch (Exception ex) { Log.Info("Library", $"Метаданные «{item.FileName}»: {ex.Message}"); }

            byte[]? bytes = null;
            bool noDecoder = false;

            using (var thumb = await file.GetThumbnailAsync(
                       isVisualImage ? ThumbnailMode.PicturesView : ThumbnailMode.VideosView,
                       ThumbWidth, ThumbnailOptions.ResizeThumbnail).AsTask().ConfigureAwait(false))
            {
                // ThumbnailType.Icon — generic-иконка файла: система не смогла декодировать
                // видео (у HEVC такое бывает без «HEVC Video Extensions»). В сетке иконка
                // смотрится хуже нашей заглушки, поэтому не берём её, но запоминаем причину.
                if (thumb is not null && thumb.Size > 0 && thumb.Type == ThumbnailType.Image)
                    bytes = await ToJpegAsync(thumb).ConfigureAwait(false);
                else if (!isVisualImage)
                    noDecoder = true;
            }

            if (CacheEnabled)
            {
                if (bytes is not null) await WriteAtomicAsync(thumbFile, bytes).ConfigureAwait(false);
                await WriteAtomicAsync(metaFile, System.Text.Encoding.UTF8.GetBytes(BuildMeta(duration, resolution)))
                    .ConfigureAwait(false);
            }

            return new Payload(bytes, duration, resolution, noDecoder);
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Прочитать файл кэша, не мешая чужой записи. null — файл занят или пропал:
    /// тогда кадр просто возьмём у системы ещё раз.
    /// </summary>
    private static async Task<byte[]?> ReadSharedAsync(string path)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
                var buffer = new byte[stream.Length];
                int read = 0;
                while (read < buffer.Length)
                {
                    int n = await stream.ReadAsync(buffer.AsMemory(read)).ConfigureAwait(false);
                    if (n == 0) break;
                    read += n;
                }
                return read == buffer.Length ? buffer : null;
            }
            catch (FileNotFoundException) { return null; }
            catch (IOException) when (attempt < 2) { await Task.Delay(40).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                WarnCache("чтение", ex);
                return null;
            }
        }
        return null;
    }

    /// <summary>
    /// Записать файл кэша целиком или никак: сначала во временный, потом заменить.
    /// Читатель никогда не увидит наполовину записанный кадр.
    /// </summary>
    private static async Task WriteAtomicAsync(string path, byte[] data)
    {
        string temp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(temp, data).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WarnCache("сохранение", ex);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                WarnCache("удаление временного файла", ex);
            }
        }
    }

    /// <summary>Пережать кадр в JPEG: системный поставщик отдаёт несжатый BMP.</summary>
    private static async Task<byte[]> ToJpegAsync(IRandomAccessStream source)
    {
        source.Seek(0);
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(source).AsTask().ConfigureAwait(false);
        var pixels = await decoder.GetPixelDataAsync().AsTask().ConfigureAwait(false);

        using var output = new InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
            Windows.Graphics.Imaging.BitmapEncoder.JpegEncoderId, output).AsTask().ConfigureAwait(false);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            decoder.PixelWidth, decoder.PixelHeight,
            decoder.DpiX, decoder.DpiY, pixels.DetachPixelData());
        await encoder.FlushAsync().AsTask().ConfigureAwait(false);

        output.Seek(0);
        using var reader = output.AsStreamForRead();
        using var buffer = new MemoryStream();
        await reader.CopyToAsync(buffer).ConfigureAwait(false);
        return buffer.ToArray();
    }

    /// <summary>На диске удаляются только собственные ключи превью. Устаревшие
    /// файлы неизвестных форматов и все записи остаются нетронутыми.</summary>
    private static void RemoveWhere(Func<FileInfo, bool> predicate)
    {
        try
        {
            int removed = 0;
            foreach (var file in CacheEntries())
            {
                if (!predicate(file)) continue;
                try { file.Delete(); removed++; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    WarnCache("удаление миниатюры", ex);
                }
            }
            if (removed > 0) Log.Info("Library", $"Кэш миниатюр: убрано {removed} файлов");
        }
        catch (Exception ex) { Log.Warn("Library", $"Чистка кэша миниатюр: {ex.Message}"); }
    }

    public static void PruneCache(TimeSpan olderThan)
    {
        var cutoff = DateTime.UtcNow - olderThan;
        RemoveWhere(file => file.LastWriteTimeUtc < cutoff);
    }

    public static void PruneOrphans(IEnumerable<ClipItem> live)
    {
        var alive = live.Select(CacheKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        RemoveWhere(file => !alive.Contains(Path.GetFileNameWithoutExtension(file.Name)));
    }

    /// <summary>Сколько весит кэш миниатюр. Для строки «Очистить кэш превью».</summary>
    public static long CacheBytes()
    {
        try
        {
            return CacheEntries().Sum(file => file.Length);
        }
        catch (Exception ex) { WarnCache("подсчёт размера", ex); return 0; }
    }

    /// <summary>
    /// Выбросить кэш целиком. Кадры соберутся заново при следующем открытии
    /// панорамы — платой будет одна медленная прокрутка, а не потерянные данные.
    /// </summary>
    public static void ClearCache() => RemoveWhere(_ => true);

    /// <summary>Забыть кэш конкретного файла (переименование, удаление).</summary>
    public static void Forget(ClipItem item)
    {
        try
        {
            if (!CacheEnabled) return;
            string key = CacheKey(item);
            foreach (var ext in new[] { ".thumb", ".meta" })
            {
                string path = Path.Combine(CacheDir, key + ext);
                if (File.Exists(path) && !File.GetAttributes(path).HasFlag(System.IO.FileAttributes.ReparsePoint))
                    File.Delete(path);
            }
        }
        catch (Exception ex) { WarnCache("удаление метаданных", ex); }
    }

    /// <summary>
    /// Быстро подгрузить кэшированные метаданные (длительность и разрешение) из .meta
    /// до отрисовки, чтобы фильтры и поиск работали по всей коллекции, не дожидаясь скролла.
    /// </summary>
    public static void PreloadCachedMeta(IEnumerable<ClipItem> items)
    {
        if (!CacheEnabled || !Directory.Exists(CacheDir)) return;
        foreach (var item in items)
        {
            if (item.Duration is not null && item.Resolution is not null) continue;
            try
            {
                string metaFile = Path.Combine(CacheDir, CacheKey(item) + ".meta");
                if (!File.Exists(metaFile)) continue;
                using var stream = new FileStream(metaFile, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
                TimeSpan? duration = null;
                string? resolution = null;
                ParseMeta(reader.ReadToEnd(), ref duration, ref resolution);
                if (item.Duration is null && duration is not null) item.Duration = duration;
                if (item.Resolution is null && resolution is not null) item.Resolution = resolution;
            }
            catch (FileNotFoundException) { continue; } // Параллельная очистка.
            catch (Exception ex) { WarnCache("чтение метаданных", ex); }
        }
    }

    private static string CacheKey(ClipItem item)
    {
        // System.Text.Encoding явно: в проекте есть свой Core.Encoding (энкодер видео)
        byte[] hash = SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(item.FullPath.ToLowerInvariant()));
        return $"{Convert.ToHexString(hash)[..16]}_{item.Created.Ticks:x}_{item.SizeBytes:x}";
    }

    private static string BuildMeta(TimeSpan? duration, string? resolution) =>
        $"{(long)(duration?.TotalMilliseconds ?? 0)}|{resolution ?? ""}";

    private static void ParseMeta(string text, ref TimeSpan? duration, ref string? resolution)
    {
        var parts = text.Split('|');
        if (parts.Length > 0 && long.TryParse(parts[0], out long ms) && ms > 0)
            duration = TimeSpan.FromMilliseconds(ms);
        if (parts.Length > 1 && parts[1].Length > 0)
            resolution = parts[1];
    }
}
