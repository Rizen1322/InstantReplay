using Aura.Core.Settings;
using System.Net.Http;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Aura.Core.Interop;
using Aura.Core.Logging;

namespace Aura.Core.SystemIntegration;

/// <summary>
/// Найденное обновление. <see cref="DigestUrl"/> и <see cref="SignatureUrl"/> —
/// сопутствующие файлы релиза (<c>*.sha256</c> и <c>*.sig</c>), по которым установщик
/// проверяется перед запуском; null — такого файла в релизе нет.
/// </summary>
public sealed record UpdateInfo(
    string Version, string DownloadUrl, string ReleaseUrl,
    string? DigestUrl = null, string? SignatureUrl = null, string? VersionSignatureUrl = null);

/// <summary>
/// Проверенный установщик, который нельзя подменить: пока этот объект жив,
/// файл открыт с <see cref="FileShare.Read"/>, то есть запись, удаление и
/// переименование по его пути запрещены всем.
///
/// Владение обязано доживать до <c>Process.Start</c> включительно — именно
/// непрерывность владения, а не повторная проверка, закрывает окно между
/// «подпись сошлась» и «файл запущен». Освобождать сразу после запуска:
/// образ уже загружен, и дальше замок ничего не защищает.
/// </summary>
public sealed class VerifiedInstaller : IDisposable
{
    private readonly FileStream _held;

    internal VerifiedInstaller(string path, FileStream held)
    {
        Path = path;
        _held = held;
    }

    /// <summary>Путь к файлу под замком.</summary>
    public string Path { get; }

    /// <summary>
    /// Указывает ли путь на ТОТ ЖЕ файл, который мы держим открытым.
    ///
    /// ЗАЧЕМ. Замок запрещает трогать сам файл, но не КАТАЛОГ над ним: NTFS
    /// позволяет переименовать папку, внутри которой открыты файлы. Атака
    /// выглядит так — папку update переименовывают, создают новую с тем же
    /// именем и подложенным exe, и Process.Start по прежнему пути запускает
    /// чужую программу с правами администратора и без запроса UAC.
    ///
    /// Пара «серийный номер тома + идентификатор файла» переименование папки
    /// переживает, поэтому сверка по ней такую подмену и ловит.
    /// </summary>
    public bool StillPointsToVerifiedFile()
    {
        try
        {
            if (!TryGetIdentity(_held.SafeFileHandle.DangerousGetHandle(), out var held)) return false;

            using var byPath = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (!TryGetIdentity(byPath.SafeFileHandle.DangerousGetHandle(), out var actual)) return false;

            return held.VolumeSerialNumber == actual.VolumeSerialNumber
                && held.FileId.AsSpan().SequenceEqual(actual.FileId);
        }
        catch (Exception ex)
        {
            Log.Warn("Update", $"Не удалось сверить тождество установщика: {ex.Message}");
            return false;
        }
    }

    private static bool TryGetIdentity(IntPtr handle, out NativeMethods.FILE_ID_INFO info) =>
        NativeMethods.GetFileInformationByHandleEx(
            handle, NativeMethods.FileIdInfo, out info,
            (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.FILE_ID_INFO>());

    /// <summary>Размер проверенного файла в байтах.</summary>
    public long Length => _held.Length;

    public void Dispose() => _held.Dispose();
}

/// <summary>
/// Автообновление: проверка последнего релиза на GitHub (repo из настроек),
/// сравнение с версией сборки. Установка = открыть страницу релиза / скачать asset.
/// </summary>
public sealed class UpdateService
{
    private static readonly HttpClient Http = CreateHttpClient(allowAutoRedirect: true);
    private static readonly HttpClient NoRedirectHttp = CreateHttpClient(
        allowAutoRedirect: false,
        timeout: TimeSpan.FromSeconds(15));

    private static HttpClient CreateHttpClient(bool allowAutoRedirect, TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = allowAutoRedirect,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        var client = new HttpClient(handler);
        if (timeout is { } t) client.Timeout = t;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("InstantReplay-Updater");
        return client;
    }

    private readonly UpdateReleaseResolver _resolver;

    public UpdateService() : this(new UpdateReleaseResolver(NoRedirectHttp, Http)) { }

    internal UpdateService(UpdateReleaseResolver resolver) => _resolver = resolver;

    /// <summary>
    /// Официальный репозиторий проекта — единственный источник обновлений.
    /// Намеренно константа, а не настройка: обновление подменяет исполняемые файлы,
    /// и путь к ним не должен зависеть от того, что кто-то впишет в настройки.
    /// </summary>
    public const string Repo = "Rizen1322/InstantReplay";

    /// <summary>
    /// Найденное обновление — чтобы страница настроек показала его сразу, без
    /// повторной проверки. Раньше результат проверки терялся: карточка «Есть
    /// обновление» вела на страницу, где было написано «Обновлений не искали»,
    /// а кнопка установки оставалась скрытой — со стороны выглядело так, будто
    /// нажатие ничего не делает.
    /// </summary>
    public UpdateInfo? Available { get; private set; }

    private readonly object _checkSync = new();
    private Task<UpdateInfo?>? _noticeCheck;
    private long _checkId;
    private long _lastCompleted;

    public Task<UpdateInfo?> CheckAsync(string repo = Repo, bool manual = false) =>
        CheckAsync(repo, manual, background: false);

    // Автоматическая проверка обслуживает только карточку и уведомление.
    // Ошибка остаётся в журнале. Явная проверка должна показать причину в UI.
    internal Task<UpdateInfo?> CheckForNoticeAsync()
    {
        lock (_checkSync)
        {
            if (_noticeCheck is { IsCompleted: false }) return _noticeCheck;
            return _noticeCheck = CheckAsync(Repo, manual: false, background: true);
        }
    }

    private async Task<UpdateInfo?> CheckAsync(string repo, bool manual, bool background)
    {
        if (repo != Repo) throw new ArgumentException(Loc.Text("Источник обновлений должен быть официальным репозиторием.", "Updates must come from the official repository."), nameof(repo));
        try
        {
            long id = Interlocked.Increment(ref _checkId);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var release = await _resolver.ResolveLatestAsync(repo, CurrentVersion, timeout.Token, manual).ConfigureAwait(false);
            var found = release == null ? null : new UpdateInfo(release.Version.ToString(), release.DownloadUrl,
                release.ReleaseUrl, release.DigestUrl, release.SignatureUrl, release.VersionSignatureUrl);
            lock (_checkSync)
            {
                // Запоздалый ответ при старте не должен скрыть результат нажатия.
                if (id < _lastCompleted) return Available;
                _lastCompleted = id;
                Available = found;
                return found;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Update", $"Проверка обновлений не удалась: {ex.Message}");
            if (background) return null;
            throw;
        }
    }

    /// <summary>Версия текущей сборки — её же показываем в UI.</summary>
    public static Version CurrentVersion =>
        typeof(UpdateService).Assembly.GetName().Version ?? new Version(1, 0, 0);

    /// <summary>
    /// Скачивает установщик новой версии во временную папку и ПРОВЕРЯЕТ его.
    /// progress — доля 0..1 (или -1, если сервер не сообщил размер).
    ///
    /// Возвращает установщик, который прошёл проверку и УДЕРЖИВАЕТСЯ под замком до
    /// запуска (см. <see cref="VerifiedInstaller"/>). Непрошедший удаляется здесь же:
    /// запускать его будут с правами администратора, и оставлять такой файл на диске
    /// незачем.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public async Task<VerifiedInstaller> DownloadAsync(UpdateInfo update, IProgress<double>? progress, CancellationToken ct = default)
    {
        if (!UpdateVerification.IsTrustedHost(update.DownloadUrl))
            throw new InvalidOperationException(Loc.Text("Ссылка на обновление ведёт не на GitHub — загрузка отменена.", "Download canceled because the update link does not point to GitHub."));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        ct = timeout.Token;
        string dir = CreateDownloadDirectory();
        // Имя файла прежнее — под ним установщик лежит в релизе, и по нему
        // обновляются установленные версии 1.0.x
        string file = Path.Combine(dir, "InstantReplaySetup.exe");
        // Если прежний файл занят, не начинаем сетевой запрос и не пытаемся
        // удалить его повторно из обработчика ошибки текущей загрузки.
        DeleteInstaller(file);
        bool created = false;

        try
        {
            using (var response = await Http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();

                long total = response.Content.Headers.ContentLength ?? -1;
                if (total > 0) Aura.Core.Storage.DiskSpace.Require(dir, total, Loc.Text("обновления", "the update"));
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var target = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created = true;
                var buffer = new byte[128 * 1024];
                long read = 0;
                int n;
                while ((n = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, n), ct);
                    read += n;
                    progress?.Report(total > 0 ? read / (double)total : -1);
                }
            }

            string? digest = await TryGetTextAsync(update.DigestUrl, ct);
            byte[]? signature = DecodeSignature(await TryGetBytesAsync(update.SignatureUrl, ct));
            byte[]? versionSignature = DecodeSignature(await TryGetBytesAsync(update.VersionSignatureUrl, ct));
            // Проверяем ровно те байты, которые останутся под замком, и замок берём
            // до возврата: с этого момента подменить файл уже нельзя
            var installer = new VerifiedInstaller(file, UpdateVerification.OpenVerified(
                file, digest, signature, update.Version, versionSignature));
            Log.Info("Update", $"Установщик скачан и проверен: {file} ({installer.Length / (1024 * 1024)} МБ)");
            return installer;
        }
        catch (Exception failure)
        {
            if (created) DeleteInstaller(file, failure);
            throw;
        }
    }

    internal static void DeleteInstaller(string path, Exception? failure = null)
    {
        try { File.Delete(path); }
        catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
        {
            string message = Loc.Text("Не удалось удалить файл обновления: ", "Could not delete the update file: ") + path;
            if (failure is not null) message = failure.Message + Environment.NewLine + message;
            throw new IOException(message, failure is null ? cleanup : new AggregateException(failure, cleanup));
        }
    }

    /// <summary>
    /// Каталог для загрузки установщика.
    ///
    /// ЗАЧЕМ НЕ %TEMP%. У процесса с повышением <see cref="Path.GetTempPath"/> — это
    /// по-прежнему Temp текущего пользователя, куда пишет любой процесс среднего
    /// уровня целостности. Кладём в ProgramData и снимаем наследование прав, оставляя
    /// доступ только администраторам и SYSTEM. Замок на файле (<see cref="VerifiedInstaller"/>)
    /// защищает и без этого, но два барьера лучше одного.
    ///
    /// Если права выставить не удалось (запуск без повышения — манифест этого не
    /// допускает, но мало ли), честно откатываемся на %TEMP% и пишем в лог: обновление
    /// важнее идеального DACL, а подмену всё равно ловит замок.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static string CreateDownloadDirectory()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Aura", "update");

        try
        {
            // Укрепляем И родительскую папку: Create создаёт её с УНАСЛЕДОВАННЫМИ
            // правами, а отладочная сборка (asInvoker) могла создать %ProgramData%\Aura
            // от обычного пользователя. Владелец с неявными READ_CONTROL|WRITE_DAC
            // вернул бы себе запись, сколько ни правь DACL.
            string parent = Path.GetDirectoryName(dir)!;
            Harden(parent);
            Harden(dir);
            return dir;
        }
        catch (Exception ex)
        {
            string fallback = Path.Combine(Path.GetTempPath(), "AuraUpdate");
            Log.Warn("Update", $"Не удалось создать защищённый каталог обновления ({ex.Message}); " +
                               $"качаю в {fallback}. Там подмена каталога не исключена правами, " +
                               "её ловит сверка тождества файла перед запуском");
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    /// <summary>
    /// Оставить у каталога только администраторов и SYSTEM — и сделать владельцем
    /// администраторов.
    ///
    /// Одного DACL мало: владелец каталога всегда может переписать права на себя,
    /// а папка, созданная когда-то от обычного пользователя, так и остаётся в его
    /// владении. Поэтому выставляем и владельца.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void Harden(string path)
    {
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

        var security = new DirectorySecurity();
        security.SetOwner(admins);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

        var info = new DirectoryInfo(path);
        if (info.Exists) info.SetAccessControl(security);
        else info.Create(security);
    }

    /// <summary>Сопутствующий файл релиза; null — файла в релизе нет.</summary>
    private static async Task<string?> TryGetTextAsync(string? url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || !UpdateVerification.IsTrustedHost(url)) return null;
        try { return await Http.GetStringAsync(url!, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Log.Warn("Update", $"Не удалось прочитать {url}: {ex.Message}");
            throw new HttpRequestException((Loc.English ? $"Could not download the update verification file: {ex.Message}" : $"Не удалось скачать файл проверки обновления: {ex.Message}"), ex);
        }
    }

    private static async Task<byte[]?> TryGetBytesAsync(string? url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || !UpdateVerification.IsTrustedHost(url)) return null;
        try { return await Http.GetByteArrayAsync(url!, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Log.Warn("Update", $"Не удалось прочитать {url}: {ex.Message}");
            throw new HttpRequestException((Loc.English ? $"Could not download the update signature: {ex.Message}" : $"Не удалось скачать подпись обновления: {ex.Message}"), ex);
        }
    }

    /// <summary>
    /// Подпись кладём в релиз текстом base64 — так её видно глазами и не портят
    /// инструменты, считающие файл текстовым. Сырые байты тоже принимаем.
    /// </summary>
    private static byte[]? DecodeSignature(byte[]? raw)
    {
        if (raw is null || raw.Length == 0) return null;
        try { return Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(raw).Trim()); }
        catch (FormatException) { return raw; }
    }

    /// <summary>
    /// Запускает проверенный установщик. В норме он попросит Aura выйти и дождётся
    /// закрытия приложения. Если сам завершится раньше, оставляем Aura работающей.
    /// </summary>
    public static async Task LaunchInstallerAsync(VerifiedInstaller installer, string installRoot)
    {
        if (!installer.StillPointsToVerifiedFile())
            throw new InvalidOperationException(Loc.Text(
                "Путь к проверенному установщику изменился.", "The verified installer path has changed."));

        // CreateProcess, а не ShellExecute. У Aura есть package identity, и
        // ShellExecute из такого процесса запускает программу через проводник,
        // с его обычными правами, а не с правами Aura. Установщик тогда не мог
        // даже прочитать собственный файл (папка загрузки открыта только
        // администраторам) и молча падал: «Failed to resolve full path of the
        // current executable». CreateProcess передаёт ему права Aura как есть.
        var psi = new ProcessStartInfo(installer.Path)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(installer.Path)!
        };
        psi.ArgumentList.Add("/update");
        psi.ArgumentList.Add(installRoot);
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException(Loc.Text("процесс установщика не создан", "Could not start the installer"));
        // Файл должен оставаться заблокированным до успешного Process.Start.
        installer.Dispose();
        Log.Info("Update", $"Запущен установщик обновления для {installRoot}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException(Loc.Text(
                "Установщик не запросил выход Aura. Проверьте окно установщика.",
                "The installer did not request shutdown. Check the installer window."));
        }
        Log.Warn("Update", $"Установщик завершился до закрытия Aura, код {process.ExitCode}");
        throw new InvalidOperationException(Loc.Text(
            "Установщик завершился до закрытия Aura. Проверьте журнал установки.",
            "The installer exited before Aura closed. Check the installation log."));
    }

    /// <summary>
    /// Корень установки: ...\Aura\app\Aura.exe → ...\Aura.
    /// null — приложение запущено не из установленной папки (сборка из dist,
    /// распакованный архив): обновлять на месте нечего.
    ///
    /// Раньше в таком случае возвращалась сама папка exe, и установщик создавал
    /// ВНУТРИ неё ещё одну подпапку app — появлялась вложенная копия, которая
    /// никогда не обновлялась, а запись в реестре начинала указывать на неё.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static string? InstallRoot
    {
        get
        {
            // Установленная раскладка: <root>\app\Aura.exe
            string exeDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            if (string.Equals(Path.GetFileName(exeDir), "app", StringComparison.OrdinalIgnoreCase)
                && Directory.GetParent(exeDir) is { } parent)
                return parent.FullName;

            // Запуск не из установленной папки — берём путь установки из реестра,
            // но только если он выглядит настоящим (есть app\Aura.exe).
            // Смотрим и прежний ключ: после переезда с Instant Replay установка
            // может остаться в старой папке, а запись — под старым именем.
            foreach (string name in new[] { "Aura", "InstantReplay" })
                foreach (var hive in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
                    try
                    {
                        using var key = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + name);
                        if (key?.GetValue("InstallLocation") is string root && root.Length > 0
                            && File.Exists(Path.Combine(root, "app", "Aura.exe")))
                            return root;
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("Update", $"Не удалось прочитать расположение {name} в {hive.Name}: {ex.Message}");
                    }

            return null;
        }
    }
}
