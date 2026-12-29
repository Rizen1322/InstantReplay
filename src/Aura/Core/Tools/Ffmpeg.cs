using Aura.Core.Settings;
using System.Diagnostics;
using Aura.Core.Logging;
using Aura.Core.Storage;

namespace Aura.Core.Tools;

/// <summary>
/// Пережатие клипа под лимит вложения (Discord и подобное).
///
/// ffmpeg используется как необязательный движок для сжатия и быстрого монтажа
/// без перекодирования. Внешний интерфейс при этом не запускается.
/// </summary>
public static class Ffmpeg
{
    /// <summary>Найти ffmpeg.exe: рядом с LosslessCut, в PATH или там, где указали.</summary>
    public static string? Find(string? saved, string? losslessCutPath)
    {
        if (!string.IsNullOrWhiteSpace(saved) &&
            string.Equals(Path.GetFileName(saved), "ffmpeg.exe", StringComparison.OrdinalIgnoreCase) &&
            ExecutableTrust.IsProtected(saved)) return Path.GetFullPath(saved);

        // Полный FFmpeg, автоматически установленный Aura в Program Files, важнее минимального комплектного.
        if (FfmpegInstaller.IsInstalled) return FfmpegInstaller.InstalledPath;

        string bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (ExecutableTrust.IsProtected(bundled)) return bundled;

        // LosslessCut носит ffmpeg с собой — в своей папке или в resources\
        if (!string.IsNullOrWhiteSpace(losslessCutPath))
        {
            string? dir = Path.GetDirectoryName(losslessCutPath);
            if (dir is not null)
                foreach (string candidate in new[]
                         {
                             Path.Combine(dir, "ffmpeg.exe"),
                             Path.Combine(dir, "resources", "ffmpeg.exe"),
                             Path.Combine(dir, "resources", "app.asar.unpacked", "node_modules", "ffmpeg-static", "ffmpeg.exe"),
                         })
                    if (ExecutableTrust.IsProtected(candidate)) return Path.GetFullPath(candidate);
        }

        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            if (dir.Length == 0) continue;
            try
            {
                string candidate = Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (ExecutableTrust.IsProtected(candidate)) return Path.GetFullPath(candidate);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                Log.Info("Ffmpeg", $"Пропущен недоступный каталог PATH: {ex.Message}");
            }
        }

        foreach (string candidate in TypicalLocations())
            if (ExecutableTrust.IsProtected(candidate)) return Path.GetFullPath(candidate);

        return null;
    }

    private static IEnumerable<string> TypicalLocations()
    {
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet", "Links", "ffmpeg.exe");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "ffmpeg", "bin", "ffmpeg.exe");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "ffmpeg", "ffmpeg.exe");
        yield return Path.Combine(Environment.GetEnvironmentVariable("ChocolateyInstall") ?? @"C:\ProgramData\chocolatey",
            "bin", "ffmpeg.exe");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "scoop", "shims", "ffmpeg.exe");
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string[]> EncoderCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string[]> DecoderCache = new(StringComparer.OrdinalIgnoreCase);

    private static string[] EncodersOf(string ffmpeg) => CodecsOf(ffmpeg, "-encoders", EncoderCache);
    private static string[] DecodersOf(string ffmpeg) => CodecsOf(ffmpeg, "-decoders", DecoderCache);

    // У процесса свой срок завершения. Потеря прав на Kill или зависшая труба
    // не должны блокировать отмену экспорта и скрывать первоначальную ошибку.
    internal static async Task StopAsync(Process process, Task? readers = null)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) { Log.Warn("Ffmpeg", $"Не удалось прервать FFmpeg: {ex.Message}"); }
        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            if (readers is not null) await readers.WaitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (grace.IsCancellationRequested)
        {
            Log.Warn("Ffmpeg", "За 3 с не дождались завершения FFmpeg и закрытия его потоков.");
        }
        catch (Exception ex) { Log.Warn("Ffmpeg", $"Сбой при завершении FFmpeg: {ex.Message}"); }
    }

    private static string[] CodecsOf(string ffmpeg, string option, System.Collections.Concurrent.ConcurrentDictionary<string, string[]> cache)
    {
        ffmpeg = Path.GetFullPath(ffmpeg);
        try
        {
            ffmpeg = ExecutableTrust.RequireProtected(ffmpeg);
            var file = new FileInfo(ffmpeg);
            string key = $"{ffmpeg}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
            if (cache.TryGetValue(key, out var cached) && cached.Length > 0) return cached;
            var psi = new ProcessStartInfo(ffmpeg)
            {
                WorkingDirectory = Path.GetDirectoryName(ffmpeg),
                Environment = { ["PATH"] = Path.GetDirectoryName(ffmpeg) + Path.PathSeparator + System.Environment.SystemDirectory },
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add(option);
            using var process = Process.Start(psi) ?? throw new InvalidOperationException(Loc.Text("не удалось запустить ffmpeg", "Could not start FFmpeg"));
            // Читаем оба потока сразу и параллельно. Синхронный ReadToEnd до
            // WaitForExit встаёт намертво, если ffmpeg заполнил буфер трубы и
            // ждёт, пока мы его вычитаем, — классическая взаимная блокировка.
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                StopAsync(process, Task.WhenAll(stdout, stderr)).GetAwaiter().GetResult();
                // Половина списка энкодеров хуже, чем никакого: пусть сработает
                // общий catch с логом, а не выбор энкодера по обрывку ответа.
                throw new TimeoutException(Loc.Text("ffmpeg не ответил за 5 секунд", "FFmpeg did not respond within 5 seconds"));
            }
            // WaitForExit(int) не ждёт асинхронных чтений — строки берём из задач.
            string output = string.Join("\n", Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult());
            if (process.ExitCode != 0)
                throw new InvalidDataException($"ffmpeg {option}: {process.ExitCode}, {string.Join(" ", output.Split('\n').TakeLast(3)).Trim()}");
            string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length > 0) cache[key] = lines;
            return lines;
        }
        catch (Exception ex)
        {
            Log.Info("Ffmpeg", $"Не удалось прочитать список ({option}): " + ex.Message);
            return [];
        }
    }

    internal static bool SupportsRawVideoOutput(string ffmpeg) =>
        CodecsOf(ffmpeg, "-muxers", new()).Any(line =>
            line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, "rawvideo", ..]);

    public static bool SupportsGif(string ffmpeg)
    {
        bool hasMuxer = CodecsOf(ffmpeg, "-muxers", new()).Any(line =>
            line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, "gif", ..]);
        if (!hasMuxer) return false;
        var filters = CodecsOf(ffmpeg, "-filters", new());
        bool hasPaletteGen = filters.Any(line =>
            line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, "palettegen", ..]);
        bool hasPaletteUse = filters.Any(line =>
            line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, "paletteuse", ..]);
        return hasPaletteGen && hasPaletteUse;
    }

    public static async Task<string> ExportGifAsync(
        string ffmpeg, string input, TimeSpan duration, int maxSeconds = 15, int maxWidth = 640, int fps = 15, CancellationToken ct = default)
    {
        if (duration <= TimeSpan.Zero) throw new InvalidOperationException(Loc.Text("не удалось определить длительность клипа", "Could not determine clip duration"));
        if (!SupportsGif(ffmpeg))
            throw new InvalidOperationException(Loc.Text("В этом ffmpeg нет поддержки GIF (palettegen/paletteuse). Выберите полную сборку ffmpeg.exe в Program Files.", "This version of FFmpeg lacks GIF support (palettegen/paletteuse). Choose a full build of ffmpeg.exe in Program Files."));

        double length = Math.Min(duration.TotalSeconds, Math.Max(1, maxSeconds));
        string desiredOutput = Path.Combine(
            Path.GetDirectoryName(input)!,
            Path.GetFileNameWithoutExtension(input) + ".gif");
        string output = FileNaming.NextAvailablePath(desiredOutput);
        string partPath = Path.Combine(
            Path.GetDirectoryName(output)!,
            ".aura-gif-" + Guid.NewGuid().ToString("N") + ".gif");

        var psi = new ProcessStartInfo(ExecutableTrust.RequireProtected(ffmpeg))
        {
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(ffmpeg)),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(input);
        psi.ArgumentList.Add("-t"); psi.ArgumentList.Add(Seconds(TimeSpan.FromSeconds(length)));
        psi.ArgumentList.Add("-vf");
        psi.ArgumentList.Add($"fps={fps},scale='min({maxWidth},iw)':-1:flags=lanczos,split[s0][s1];[s0]palettegen=max_colors=128[p];[s1][p]paletteuse=dither=bayer");
        psi.ArgumentList.Add("-loop"); psi.ArgumentList.Add("0");
        psi.ArgumentList.Add(partPath);

        Log.Info("Ffmpeg", $"Экспорт GIF {Path.GetFileName(input)}: {length:F1} с, до {maxWidth}px, {fps} fps");
        try
        {
            using var process = Process.Start(psi) ?? throw new InvalidOperationException(Loc.Text("не удалось запустить ffmpeg", "Could not start FFmpeg"));
            string errors;
            try
            {
                errors = await process.StandardError.ReadToEndAsync(ct);
                await process.WaitForExitAsync(ct);
            }
            catch
            {
                await StopAsync(process).ConfigureAwait(false);
                throw;
            }

            if (process.ExitCode != 0)
            {
                string tail = string.Join(" ", errors.Split('\n').TakeLast(4)).Trim();
                throw new InvalidOperationException((Loc.English ? $"FFmpeg error: {tail}" : $"ffmpeg вернул ошибку: {tail}"));
            }
            if (!File.Exists(partPath) || new FileInfo(partPath).Length == 0)
                throw new InvalidOperationException(Loc.Text("ffmpeg создал пустой GIF", "FFmpeg created an empty GIF"));

            if (File.Exists(output)) output = FileNaming.NextAvailablePath(desiredOutput);
            ct.ThrowIfCancellationRequested();
            File.Move(partPath, output);
            return output;
        }
        catch
        {
            VideoAssembly.DeleteTemporary(partPath);
            throw;
        }
    }

    private static readonly string[] H264Order = ["h264_nvenc", "h264_qsv", "h264_amf", "libx264"];

    internal static string[] H264Candidates(IEnumerable<string> lines, bool softwareOnly = false)
    {
        var listed = lines.Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(fields => fields.Length >= 2 && fields[0].StartsWith('V'))
            .Select(fields => fields[1]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return H264Order.Where(name => (!softwareOnly || name == "libx264") && listed.Contains(name)).ToArray();
    }

    internal static string[] VideoEncoders(string ffmpeg, bool softwareOnly = false) =>
        H264Candidates(EncodersOf(ffmpeg), softwareOnly);

    public static string SelectVideoEncoder(string ffmpeg) => VideoEncoders(ffmpeg).FirstOrDefault()
        ?? throw new NotSupportedException(Loc.Text("В FFmpeg нет кодировщика H.264.", "FFmpeg has no H.264 encoder."));

    public static string SelectSoftwareEncoder(string ffmpeg) => VideoEncoders(ffmpeg, softwareOnly: true).FirstOrDefault()
        ?? throw new NotSupportedException(Loc.Text("В FFmpeg нет программного кодировщика H.264.", "FFmpeg has no software H.264 encoder."));

    public static bool CanDecode(string ffmpeg, string? fourcc)
    {
        string[]? names = fourcc?.ToLowerInvariant() switch
        {
            "av01" => ["av1", "libdav1d", "libaom-av1", "av1_cuvid", "av1_qsv"],
            "hevc" or "hvc1" or "hev1" or "h265" => ["hevc", "hevc_cuvid", "hevc_qsv"],
            "h264" or "avc1" or "avc3" or "x264" => ["h264", "h264_cuvid", "h264_qsv"],
            "vp09" or "vp90" => ["vp9", "libvpx-vp9", "vp9_cuvid"],
            "vp08" or "vp80" => ["vp8", "libvpx"],
            _ => null
        };
        if (names is null) return true;
        var decoders = DecodersOf(ffmpeg);
        if (decoders.Length == 0) return true;
        // Строка списка: " VFS..D h264    H.264 / AVC ..." — имя второй колонкой.
        return decoders.Select(line => line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Any(parts => parts.Length >= 2 && parts[0].StartsWith('V') && names.Contains(parts[1], StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Пережать клип так, чтобы файл влез в лимит.
    ///
    /// Работает тем же конвейером, что и сохранение монтажа: аппаратный H.264
    /// (NVENC/QSV/AMF) с запасным программным энкодером, сведение всех звуковых
    /// дорожек и запасной путь через Windows/VLC, если ffmpeg не читает исходник
    /// (например, AV1). Раньше здесь был жёстко прописан libx264, которого нет в
    /// минимальной LGPL-сборке, — сжатие падало с «Encoder not found».
    /// Битрейт считается от длительности, разрешение опускается при нехватке.
    /// </summary>
    public static async Task<string> CompressAsync(
        string ffmpeg, string input, TimeSpan duration, int targetMegabytes, CancellationToken ct = default)
    {
        if (duration <= TimeSpan.Zero) throw new InvalidOperationException(Loc.Text("не удалось определить длительность клипа", "Could not determine clip duration"));

        string suffix = Loc.English ? $" ({targetMegabytes} MB)" : $" ({targetMegabytes} МБ)";
        string output = FileNaming.NextAvailablePath(Path.ChangeExtension(input, ".mp4"), suffix: suffix);

        var info = await VideoAssembly.ReadInfoAsync(input, ct);
        TimeSpan end = info.Duration > TimeSpan.Zero ? info.Duration : duration;
        Log.Info("Ffmpeg", $"Сжатие {Path.GetFileName(input)} до {targetMegabytes} МБ: {end.TotalSeconds:F1} с, " +
                           $"{info.Width}×{info.Height}, кодек {info.VideoCodec ?? "?"}, звуковых дорожек {info.AudioTracks}");
        return await VideoAssembly.RenderAsync([new VideoSegment(input, TimeSpan.Zero, end)], output, ffmpeg,
            targetMegabytes, progress: null, ct);
    }

    /// <summary>
    /// Вырезать диапазон без перекодирования видео с начала файла либо
    /// точно с ключевого кадра. Одна выбранная
    /// аудиодорожка тоже копируется; режим «вместе» сводит дорожки в AAC.
    /// </summary>
    public static async Task<string> TrimLosslessAsync(
        string ffmpeg, string input, TimeSpan start, TimeSpan end,
        int audioTrackIndex = -1, int audioTrackCount = 1, CancellationToken ct = default)
    {
        VideoEditor.ValidateRange(start, end);
        byte[]? moov;
        using (var source = File.OpenRead(input)) moov = Saving.Mp4.Mp4Keyframes.ReadTopLevel(source, "moov");
        if (moov is not null) Saving.Mp4.Mp4Keyframes.RequireSimpleEdits(moov);
        if (start > TimeSpan.Zero &&
            (moov is null || !Saving.Mp4.Mp4Keyframes.FromMoov(moov).Any(k => Math.Abs(k - start.TotalSeconds) < 1e-6)))
            throw new NotSupportedException(Loc.Text("Начало не совпадает с ключевым кадром. Выберите точный экспорт.",
                                                      "The selection does not start at a keyframe. Choose precise export."));
        string output = VideoEditor.CreateOutputPath(input);
        string partPath = Path.Combine(
            Path.GetDirectoryName(output)!,
            ".aura-edit-" + Guid.NewGuid().ToString("N") + ".part.mp4");

        var psi = new ProcessStartInfo(ExecutableTrust.RequireProtected(ffmpeg))
        {
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(ffmpeg)),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        psi.ArgumentList.Add("-n");
        psi.ArgumentList.Add("-hide_banner");
        // ffmpeg по умолчанию слушает stdin (клавиша «q» и прочее). У процесса без
        // консоли stdin — унаследованный дескриптор приложения, и чтение из него
        // может встать намертво: ffmpeg ждёт ввода, мы ждём ffmpeg.
        psi.ArgumentList.Add("-nostdin");
        // -ss до входа в режиме stream-copy возвращает предыдущую группу
        // кадров. Для точного произвольного начала используется общий рендер.
        psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(input);
        if (start > TimeSpan.Zero)
        {
            psi.ArgumentList.Add("-ss"); psi.ArgumentList.Add(Seconds(start));
        }
        psi.ArgumentList.Add("-t"); psi.ArgumentList.Add(Seconds(end - start));

        bool mixAudio = audioTrackIndex < 0 && audioTrackCount > 1;
        if (mixAudio)
        {
            string inputs = string.Concat(Enumerable.Range(0, audioTrackCount).Select(i => $"[0:a:{i}]"));
            psi.ArgumentList.Add("-filter_complex");
            psi.ArgumentList.Add(MixFilter(inputs, audioTrackCount));
            psi.ArgumentList.Add("-map"); psi.ArgumentList.Add("0:v:0");
            psi.ArgumentList.Add("-map"); psi.ArgumentList.Add("[aout]");
            psi.ArgumentList.Add("-c:v"); psi.ArgumentList.Add("copy");
            // Сведение дорожек математически требует нового аудиопотока. Видео —
            // самая тяжёлая часть — по-прежнему копируется бит-в-бит.
            psi.ArgumentList.Add("-c:a"); psi.ArgumentList.Add("aac");
            psi.ArgumentList.Add("-b:a"); psi.ArgumentList.Add("256k");
        }
        else
        {
            int selected = Math.Max(0, audioTrackIndex);
            psi.ArgumentList.Add("-map"); psi.ArgumentList.Add("0:v:0");
            psi.ArgumentList.Add("-map"); psi.ArgumentList.Add($"0:a:{selected}?");
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("copy");
        }
        psi.ArgumentList.Add("-map_metadata"); psi.ArgumentList.Add("0");
        psi.ArgumentList.Add("-map_chapters"); psi.ArgumentList.Add("0");
        psi.ArgumentList.Add("-movflags"); psi.ArgumentList.Add("+faststart");
        psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("mp4");
        psi.ArgumentList.Add(partPath);

        Log.Info("Editor", $"Быстрый экспорт {Path.GetFileName(input)}: {start} — {end}, audio={audioTrackIndex}");
        try
        {
            using var process = Process.Start(psi) ?? throw new InvalidOperationException(Loc.Text("не удалось запустить ffmpeg", "Could not start FFmpeg"));
            string errors;
            try
            {
                errors = await process.StandardError.ReadToEndAsync(ct);
                await process.WaitForExitAsync(ct);
            }
            catch
            {
                await StopAsync(process).ConfigureAwait(false);
                throw;
            }

            if (process.ExitCode != 0)
            {
                string tail = string.Join(" ", errors.Split('\n').TakeLast(4)).Trim();
                throw new InvalidOperationException((Loc.English ? $"FFmpeg error: {tail}" : $"ffmpeg вернул ошибку: {tail}"));
            }
            if (!File.Exists(partPath) || new FileInfo(partPath).Length == 0)
                throw new InvalidOperationException(Loc.Text("ffmpeg создал пустой файл", "FFmpeg created an empty file"));

            if (File.Exists(output)) output = VideoEditor.CreateOutputPath(input);
            ct.ThrowIfCancellationRequested();
            File.Move(partPath, output);
            return output;
        }
        catch
        {
            VideoAssembly.DeleteTemporary(partPath);
            throw;
        }
    }

    /// <summary>Свести все дорожки стороннего видео в один m4a для предпросмотра в редакторе.</summary>
    public static async Task MixAudioAsync(string ffmpeg, string input, string output, int tracks, CancellationToken ct)
    {
        if (tracks < 2) throw new ArgumentOutOfRangeException(nameof(tracks));
        if (File.Exists(output)) throw new IOException(Loc.Text("Звуковой файл уже существует.", "Audio file already exists."));
        string part = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, $".aura-audio-{Guid.NewGuid():N}.m4a");
        ffmpeg = ExecutableTrust.RequireProtected(ffmpeg);
        var psi = new ProcessStartInfo(ffmpeg)
        {
            WorkingDirectory = Path.GetDirectoryName(ffmpeg), UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8,
            Environment = { ["PATH"] = Path.GetDirectoryName(ffmpeg) + Path.PathSeparator + System.Environment.SystemDirectory }
        };
        // В комплектной сборке отсутствует muxer ipod. Обычный MP4 также
        // поддерживает единственную дорожку AAC с расширением .m4a.
        string labels = string.Concat(Enumerable.Range(0, tracks).Select(i => $"[0:a:{i}]"));
        foreach (string arg in new[] { "-nostdin", "-hide_banner", "-n", "-i", input, "-filter_complex", MixFilter(labels, tracks),
                     "-map", "[aout]", "-vn", "-ac", "2", "-ar", "48000", "-c:a", "aac", "-b:a", "192k", "-f", "mp4", part })
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException(Loc.Text("Не удалось запустить ffmpeg.", "Could not start FFmpeg."));
        Task<string> errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(ct);
            string error = await errors;
            if (process.ExitCode != 0) throw new InvalidOperationException(string.Join(" ", error.Split('\n').TakeLast(4)));
            ct.ThrowIfCancellationRequested();
            File.Move(part, output);
        }
        catch
        {
            await StopAsync(process, errors).ConfigureAwait(false);
            throw;
        }
        finally { VideoAssembly.DeleteTemporary(part); }
    }

    /// <summary>
    /// Сведение дорожек в одну без потери громкости, но и без перегруза.
    ///
    /// amix с normalize=0 просто складывает дорожки. Запись Aura держит каждую
    /// дорожку у самого потолка (лимитер при захвате), поэтому громкий момент игры
    /// плюс голос в микрофон давали в сумме до +3 дБ сверх нуля: при воспроизведении
    /// всё выше срезалось, и в редакторе хрипели и игра, и голос, хотя в самом файле
    /// дорожки чистые. Лимитер после сведения мягко прижимает только такие пики.
    /// </summary>
    internal static string MixFilter(string inputs, int trackCount)
    {
        string[] labels = inputs.Split(']', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length != trackCount || trackCount < 1) throw new ArgumentException(nameof(inputs));
        // amix не восполняет паузу в начале второй дорожки. Каждая дорожка
        // получает собственную шкалу с тишиной до первого PTS и в разрывах.
        string synchronize = VideoSyncTiming.BuildFfmpegAudioPostFilter(1, 0);
        var graph = new System.Text.StringBuilder();
        for (int i = 0; i < labels.Length; i++) graph.Append($"{labels[i]}]{synchronize}[sync{i}];");
        for (int i = 0; i < labels.Length; i++) graph.Append($"[sync{i}]");
        return graph.Append($"amix=inputs={trackCount}:duration=longest:normalize=0,")
            .Append(VideoSyncTiming.MixLimiter).Append("[aout]").ToString();
    }

    private static string Seconds(TimeSpan value) =>
        value.TotalSeconds.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
}
