using System.Runtime.InteropServices;
using Aura.Core.Settings;

namespace Aura.Core.Storage;

/// <summary>На диске для записей не хватает места — запись не начинается.</summary>
public sealed class InsufficientDiskSpaceException(string message) : IOException(message);

/// <summary>
/// Свободное место на диске папки записей и проверка «хватит ли на запись».
///
/// GetDiskFreeSpaceEx, а не DriveInfo: DriveInfo не понимает сетевые пути
/// (\\server\share) и точки монтирования, а папку записей нередко переносят именно
/// туда. Функция принимает любую существующую папку и учитывает квоты пользователя.
/// </summary>
public static partial class DiskSpace
{
    /// <summary>Запас сверх расчётного размера: файловой системе и системе тоже нужно место.</summary>
    public const long SafetyMarginBytes = 256L << 20;

    /// <summary>Минимум для обычной записи в файл: хотя бы пара минут на высоком битрейте.</summary>
    public const long RecordingMinimumBytes = 1L << 30;

    /// <summary>Свободно байт для текущего пользователя; null — узнать не удалось.</summary>
    public static long? FreeBytes(string path)
    {
        try
        {
            string? dir = ExistingDirectory(path);
            if (dir is null || !GetDiskFreeSpaceExW(dir, out ulong available, out _, out _)) return null;
            return (long)Math.Min(available, long.MaxValue);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ExistingDirectory(string path)
    {
        string? dir = Path.GetFullPath(path);
        while (dir is not null && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
        return dir is null || Path.EndsInDirectorySeparator(dir) ? dir : dir + Path.DirectorySeparatorChar;
    }

    internal static unsafe string VolumeId(string path)
    {
        string full = Path.GetFullPath(path);
        string? directory = ExistingDirectory(full);
        if (directory != null && OperatingSystem.IsWindows())
        {
            // Один и тот же том может быть смонтирован как буква диска и как папка.
            char[] mount = new char[Math.Max(directory.Length + 2, 261)];
            fixed (char* at = mount)
                if (GetVolumePathNameW(directory, at, (uint)mount.Length))
                {
                    char* name = stackalloc char[64];
                    return GetVolumeNameForVolumeMountPointW(at, name, 64) ? new string(name) : new string(at);
                }
        }
        return Path.GetPathRoot(full) ?? full;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumePathNameW(string path, char* result, uint length);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumeNameForVolumeMountPointW(char* mount, char* result, uint length);

    internal const long ReplayTableBytesPerSecond = 16_384;

    /// <summary>Оценка до захвата по верхней границе битрейта и двум секундам на GOP.</summary>
    public static long ReplayClipBytes(long bitrateBps, int seconds, bool constantBitrate = false)
    {
        const long audioAndTables = 3 * 24_000 + ReplayTableBytesPerSecond;
        long clipSeconds = Math.Max(1L, seconds) + 2;
        long video = Math.Max(1L, bitrateBps) / 8 * (constantBitrate ? 1 : 2);
        return checked((video + audioAndTables) * clipSeconds);
    }

    internal static long ReplayClipBytes(AppSettings settings, int seconds, BitrateMode? mode = null) =>
        ReplayClipBytes(settings.BitrateBps, seconds,
            (mode ?? settings.BitrateMode) == BitrateMode.Economy || settings.Codec == VideoCodec.AV1);

    // При смене режима без замены кольца проверяем только подорожавший клип.
    // Используем фактическое окно после возможного перехода с диска в RAM.
    internal static void RequireReplayModeChange(AppSettings settings, BitrateMode oldMode, int seconds,
        long previousBytes, Func<string, long?>? free = null)
    {
        long clip = ReplayClipBytes(settings, seconds);
        if (clip <= ReplayClipBytes(settings, seconds, oldMode)) return;
        RequireReplay(settings.SaveRootPath, checked(clip + previousBytes), null, 0, free: free);
    }

    // У старых частей может быть другой битрейт. Учитываем их фактические
    // пакеты, пока на томе остаётся и файл уже закреплённого буфера.
    internal static void RequireFormatChange(string clip, long newClipBytes, long previousBytes,
        string arena, long arenaBytes, Func<string, string>? volume = null, Func<string, long?>? free = null)
    {
        free ??= FreeBytes;
        long? CheckedFree(string path) => free(path) ?? throw new IOException(
            Loc.Text("Не удалось определить свободное место для смены формата.",
                     "Could not check free disk space for the format change."));
        RequireReplay(clip, checked(newClipBytes + previousBytes), arena, arenaBytes, volume, CheckedFree);
    }

    internal static void RequireReplay(string clip, long clipBytes, string? arena, long additionalArenaBytes,
        Func<string, string>? volume = null, Func<string, long?>? free = null)
    {
        volume ??= VolumeId;
        free ??= FreeBytes;
        if (arena != null && additionalArenaBytes > 0)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(volume(clip), volume(arena)))
            {
                long both = checked(clipBytes + additionalArenaBytes);
                string purpose = Loc.Text("буфера и сохранения повтора", "the replay buffer and clip");
                Check(clip, free(clip), both, purpose);
                Check(arena, free(arena), both, purpose);
                return;
            }
            Check(arena, free(arena), additionalArenaBytes, Loc.Text("буфера повтора на диске", "the on-disk buffer"));
        }
        Check(clip, free(clip), clipBytes, Loc.Text("сохранения повтора", "the replay clip"));
    }

    /// <summary>
    /// Бросить <see cref="InsufficientDiskSpaceException"/>, если свободно меньше
    /// <paramref name="neededBytes"/> плюс запас. Если свободное место узнать не
    /// удалось (сетевой диск без ответа), запись НЕ блокируем: ложный отказ хуже.
    /// </summary>
    public static void Require(string path, long neededBytes, string what) =>
        Check(path, FreeBytes(path), neededBytes, what);

    private static void Check(string path, long? free, long neededBytes, string what)
    {
        if (free is not long available) return;

        long required = checked(neededBytes + SafetyMarginBytes);
        if (available >= required) return;

        string root;
        try { root = Path.GetPathRoot(Path.GetFullPath(path)) ?? path; }
        catch { root = path; }
        if (Loc.English)
            throw new InsufficientDiskSpaceException(
                $"Not enough space on {root.TrimEnd('\\')}. {ByteSize.Format(available)} available, " +
                $"{ByteSize.Format(required)} needed for {what}. Free up space or choose a different folder in Files.");
        throw new InsufficientDiskSpaceException(
            $"Нет места на диске {root.TrimEnd('\\')}: свободно {ByteSize.Format(available)}, " +
            $"для {what} нужно {ByteSize.Format(required)}. Освободите место или выберите " +
            "другую папку записей на вкладке «Файлы».");
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceExW(string directory,
        out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);
}
