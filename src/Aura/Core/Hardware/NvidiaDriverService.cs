using System.Net.Http;
using System.Text.Json;
using Aura.Core.Logging;
using Aura.Core.SystemIntegration;

namespace Aura.Core.Hardware;

public sealed record GpuInfo(string Name, string DriverVersion, string Vram);

public sealed record NvidiaDriverStatus(
    string InstalledVersion, string LatestVersion, bool UpdateAvailable, string DownloadUrl);

public enum DriverCheckIssue
{
    UnsupportedAdapter, ModelNotFound, InstalledVersionUnknown, NoCompatibleDriver,
    Network, Timeout, InvalidResponse
}

public sealed record DriverCheckResult(NvidiaDriverStatus? Driver, DriverCheckIssue? Issue)
{
    internal static DriverCheckResult Failed(DriverCheckIssue issue) => new(null, issue);
}

/// <summary>
/// Проверка драйвера NVIDIA через официальный GeForce driver lookup API
/// (gfwsl.geforce.com/services_toolkit). pfid карты определяется по имени GPU
/// через gpu-data.json из репозитория ZenitH-AT/nvidia-data (тот же источник,
/// что использует NVCleanstall/TinyNvidiaUpdateChecker).
/// </summary>
public sealed class NvidiaDriverService
{
    private static readonly HttpClient Http = new()
    {
        // Общий таймаут щедрый; на каждый запрос ставим свой через CancellationToken.
        Timeout = TimeSpan.FromSeconds(60),
        DefaultRequestHeaders =
        {
            // Обычный браузерный UA: с кастомным NVIDIA-эндпоинт иногда рвёт соединение
            { "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Aura/1.0" }
        }
    };

    private readonly HttpClient _client;
    private readonly TimeSpan _retryDelay;

    public NvidiaDriverService() : this(Http, TimeSpan.FromMilliseconds(1200)) { }

    internal NvidiaDriverService(HttpClient client, TimeSpan retryDelay)
    {
        _client = client;
        _retryDelay = retryDelay;
    }

    private const string GpuDataUrl = "https://raw.githubusercontent.com/ZenitH-AT/nvidia-data/main/gpu-data.json";

    public async Task<DriverCheckResult> CheckAsync(GpuInfo gpu, CancellationToken cancellation = default)
    {
        if (!gpu.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
            return DriverCheckResult.Failed(DriverCheckIssue.UnsupportedAdapter);

        string installed = WmiToGeforceVersion(gpu.DriverVersion);
        if (!TryDriverVersion(installed, out var current))
            return DriverCheckResult.Failed(DriverCheckIssue.InstalledVersionUnknown);
        try
        {
            using var models = await GetJsonWithRetryAsync(GpuDataUrl, 3, cancellation).ConfigureAwait(false);
            if (ResolvePfid(models.RootElement, gpu.Name) is not { } pfid)
                return DriverCheckResult.Failed(DriverCheckIssue.ModelNotFound);

            // 2) osID по версии ОС (без отдельного запроса — os-data только добавляет
            //    точку отказа). Win11 = build >= 22000.
            int osId = Environment.OSVersion.Version.Build >= 22000 ? 135 : 57;

            string url = "https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php" +
                         $"?func=DriverManualLookup&pfid={pfid}&osID={osId}&languageCode=1033" +
                         "&dch=1&upCRD=0&qnf=0&sort1=0&numberOfResults=1";
            using var response = await GetJsonWithRetryAsync(url, 4, cancellation).ConfigureAwait(false);
            return ReadDriver(response.RootElement, installed, current);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            Log.Warn("Nvidia", $"Проверка драйвера: {ex.Message}");
            return DriverCheckResult.Failed(ex switch
            {
                HttpRequestException => DriverCheckIssue.Network,
                OperationCanceledException => DriverCheckIssue.Timeout,
                _ => DriverCheckIssue.InvalidResponse
            });
        }
    }

    private static bool TryDriverVersion(string text, out Version version)
    {
        if (Version.TryParse(text, out var parsed) && parsed.Major > 0 && parsed.Build == -1)
        {
            version = parsed;
            return true;
        }
        version = new Version();
        return false;
    }

    private static DriverCheckResult ReadDriver(JsonElement root, string installed, Version current)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("IDS", out var ids) ||
            ids.ValueKind != JsonValueKind.Array)
            return DriverCheckResult.Failed(DriverCheckIssue.InvalidResponse);
        if (ids.GetArrayLength() == 0) return DriverCheckResult.Failed(DriverCheckIssue.NoCompatibleDriver);

        if (ids[0].ValueKind != JsonValueKind.Object || !ids[0].TryGetProperty("downloadInfo", out var info) ||
            info.ValueKind != JsonValueKind.Object || !info.TryGetProperty("Version", out var version) ||
            version.ValueKind != JsonValueKind.String || version.GetString() is not { } latest ||
            !TryDriverVersion(latest, out var available))
            return DriverCheckResult.Failed(DriverCheckIssue.InvalidResponse);
        bool update = available > current;
        string download = info.TryGetProperty("DownloadURL", out var url) && url.ValueKind == JsonValueKind.String
            ? url.GetString() ?? "" : "";
        if (update && !TrustedUrl.IsNvidiaDriver(download))
            return DriverCheckResult.Failed(DriverCheckIssue.InvalidResponse);
        return new(new NvidiaDriverStatus(installed, latest, update, download), null);
    }

    private static int? ResolvePfid(JsonElement models, string gpuName)
    {
        if (models.ValueKind != JsonValueKind.Object) throw new JsonException("Некорректный список моделей.");
        string name = gpuName.Replace("NVIDIA", "", StringComparison.OrdinalIgnoreCase).Trim();
        bool notebook = name.EndsWith(" Laptop GPU", StringComparison.OrdinalIgnoreCase);
        string family = notebook ? "notebook" : "desktop";
        // У настольной и мобильной карт бывает одно базовое имя, но разные
        // идентификаторы. Не ищем подстроку RTX 3070 в неизвестной RTX 3070 Ti.
        var types = models.EnumerateObject().Where(type => type.Value.ValueKind == JsonValueKind.Object)
            .OrderByDescending(type => type.Name.Equals(family, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (types.Length == 0) throw new JsonException("Пустой список моделей.");
        string[] names = notebook ? [name, name[..^" Laptop GPU".Length]] : [name];
        foreach (var candidate in names)
            foreach (var type in types)
                foreach (var entry in type.Value.EnumerateObject())
                {
                    if (!entry.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)) continue;
                    int? id = entry.Value.ValueKind switch
                    {
                        JsonValueKind.Number when entry.Value.TryGetInt32(out int n) => n,
                        JsonValueKind.String when int.TryParse(entry.Value.GetString(), out int n) => n,
                        JsonValueKind.Object => ReadFlexibleInt(entry.Value, "id"),
                        _ => null
                    };
                    if (id is not > 0) throw new JsonException("Некорректный номер модели.");
                    return id;
                }
        return null;
    }

    private async Task<JsonDocument> GetJsonWithRetryAsync(string url, int attempts, CancellationToken cancellation)
    {
        for (int attempt = 1; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                string body = await _client.GetStringAsync(url, timeout.Token).ConfigureAwait(false);
                return JsonDocument.Parse(body);
            }
            catch (Exception ex) when (attempt < attempts && !cancellation.IsCancellationRequested &&
                                       ex is HttpRequestException or OperationCanceledException or JsonException)
            {
                // На временный сбой повторяем запрос. Последнюю ошибку сохраняем
                // со своим типом, чтобы отличить тайм-аут от неожиданного ответа.
                await Task.Delay(_retryDelay, cancellation).ConfigureAwait(false);
            }
        }
    }

    /// <summary>WMI-версия "32.0.15.6603" → GeForce-версия "566.03" (последние 5 цифр).</summary>
    public static string WmiToGeforceVersion(string wmiVersion)
    {
        string digits = new(wmiVersion.Where(char.IsDigit).ToArray());
        if (digits.Length < 5) return wmiVersion;
        string last5 = digits[^5..];
        return $"{last5[..3]}.{last5[3..]}";
    }

    /// <summary>id/series в nvidia-data встречаются и числом, и строкой — читаем оба варианта.</summary>
    private static int? ReadFlexibleInt(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt32(out int n) => n,
            JsonValueKind.String when int.TryParse(v.GetString(), out int n) => n,
            _ => null
        };
    }
}
