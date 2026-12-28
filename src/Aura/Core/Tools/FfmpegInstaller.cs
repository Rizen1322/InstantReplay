using Aura.Core.Settings;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using Aura.Core.Logging;

namespace Aura.Core.Tools;

/// <summary>
/// Автоматическая загрузка и установка полной LGPL-сборки FFmpeg (с поддержкой GIF)
/// в защищённую папку Program Files\Aura\ffmpeg с проверкой SHA-256.
/// </summary>
public static class FfmpegInstaller
{
    public const string ArchiveName = "ffmpeg-master-latest-win64-lgpl.zip";

    public const string DownloadUrl =
        "https://github.com/BtbN/FFmpeg-Builds/releases/latest/download/" + ArchiveName;

    public const string ChecksumsUrl =
        "https://github.com/BtbN/FFmpeg-Builds/releases/latest/download/checksums.sha256";

    public static string InstallDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Aura", "ffmpeg");

    public static string InstalledPath => Path.Combine(InstallDirectory, "ffmpeg.exe");

    public static bool IsInstalled => ExecutableTrust.IsProtected(InstalledPath);

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(10)
    };

    public static async Task<string> InstallAsync(
        IProgress<string>? status = null,
        CancellationToken ct = default)
    {
        string dir = InstallDirectory;
        Directory.CreateDirectory(dir);

        string tempZip = Path.Combine(dir, $".aura-ffmpeg-{Guid.NewGuid():N}.zip");
        string tempExe = Path.Combine(dir, $".aura-ffmpeg-{Guid.NewGuid():N}.exe");
        string target = InstalledPath;

        try
        {
            status?.Report(Loc.Text("Проверяю контрольную сумму FFmpeg…", "Checking FFmpeg checksum…"));
            string? expectedSha256 = await FetchExpectedSha256Async(ct);

            Log.Info("Ffmpeg", $"Скачиваю полный FFmpeg: {DownloadUrl}");
            status?.Report(Loc.Text("Скачиваю FFmpeg…", "Downloading FFmpeg…"));

            using var response = await Http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            long total = response.Content.Headers.ContentLength ?? -1;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var remote = await response.Content.ReadAsStreamAsync(ct))
            await using (var local = new FileStream(tempZip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long received = 0;
                int lastPercent = -1;
                while (true)
                {
                    int read = await remote.ReadAsync(buffer, ct);
                    if (read == 0) break;
                    hasher.AppendData(buffer, 0, read);
                    await local.WriteAsync(buffer.AsMemory(0, read), ct);
                    received += read;
                    if (total > 0)
                    {
                        int percent = (int)Math.Clamp(received * 100 / total, 0, 100);
                        if (percent != lastPercent)
                        {
                            lastPercent = percent;
                            status?.Report((Loc.English ? $"Downloading FFmpeg… {percent}%" : $"Скачиваю FFmpeg… {percent}%"));
                        }
                    }
                    else if (received / (5 * 1024 * 1024) != lastPercent)
                    {
                        lastPercent = (int)(received / (5 * 1024 * 1024));
                        status?.Report((Loc.English ? $"Downloading FFmpeg… {received / (1024 * 1024)} MB" : $"Скачиваю FFmpeg… {received / (1024 * 1024)} МБ"));
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            if (expectedSha256 is not null)
            {
                string actualSha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException((Loc.English ? $"FFmpeg archive checksum mismatch ({actualSha256[..12]} != {expectedSha256[..12]})." : $"Контрольная сумма архива FFmpeg не совпала ({actualSha256[..12]} != {expectedSha256[..12]})."));
                Log.Info("Ffmpeg", $"SHA-256 архива FFmpeg подтверждён: {actualSha256}");
            }

            status?.Report(Loc.Text("Распаковываю FFmpeg…", "Extracting FFmpeg…"));

            using (var archive = ZipFile.OpenRead(tempZip))
            {
                var entry = archive.Entries.FirstOrDefault(e =>
                    e.FullName.EndsWith("/bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ||
                    e.FullName.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase));
                if (entry is null)
                    throw new InvalidOperationException(Loc.Text("В архиве FFmpeg не найден ffmpeg.exe.", "ffmpeg.exe not found in the archive."));

                await using var src = entry.Open();
                await using var dst = new FileStream(tempExe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await src.CopyToAsync(dst, ct);
            }

            ct.ThrowIfCancellationRequested();
            if (!new FileInfo(tempExe).Exists || new FileInfo(tempExe).Length < 1024 * 1024)
                throw new InvalidOperationException(Loc.Text("Распакованный ffmpeg.exe повреждён или пуст.", "The extracted ffmpeg.exe is damaged or empty."));

            File.Move(tempExe, target, overwrite: true);

            if (!ExecutableTrust.IsProtected(target))
                throw new InvalidOperationException(Loc.Text("Папка установки FFmpeg не защищена от записи обычными пользователями.", "The FFmpeg installation folder allows write access for standard users."));

            if (!Ffmpeg.SupportsGif(target))
                throw new InvalidOperationException(Loc.Text("Установленный FFmpeg не поддерживает экспорт в GIF.", "This FFmpeg installation cannot export GIFs."));

            Log.Info("Ffmpeg", $"Полный FFmpeg установлен: {target}");
            return target;
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            try { if (File.Exists(tempExe)) File.Delete(tempExe); } catch { }
        }
    }

    internal static string? ParseSha256(string checksumsText, string fileName)
    {
        foreach (string rawLine in checksumsText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length < 66) continue;
            string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            string hash = parts[0].Trim();
            string name = parts[^1].Trim().TrimStart('*');
            if (hash.Length == 64 &&
                hash.All(Uri.IsHexDigit) &&
                string.Equals(Path.GetFileName(name), fileName, StringComparison.OrdinalIgnoreCase))
            {
                return hash.ToLowerInvariant();
            }
        }
        return null;
    }

    private static async Task<string?> FetchExpectedSha256Async(CancellationToken ct)
    {
        try
        {
            string text = await Http.GetStringAsync(ChecksumsUrl, ct);
            return ParseSha256(text, ArchiveName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn("Ffmpeg", $"Не удалось получить checksums.sha256: {ex.Message}");
            return null;
        }
    }
}
