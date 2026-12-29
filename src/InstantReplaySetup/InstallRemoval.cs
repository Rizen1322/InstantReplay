using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace InstantReplaySetup;

/// <summary>Одинаковый порядок для установщика и компактного деинсталлятора.</summary>
internal static class InstallRemoval
{
    private const StringComparison Same = StringComparison.OrdinalIgnoreCase;
    private const string Marker = ".aura-install-root";

    internal static void Apply(string root, string? process, Action removeComponents,
        Action unregister, Action<string> scheduleCleanup)
    {
        string app = Path.Combine(root, "app");
        string marker = Path.Combine(root, Marker);
        if (!File.Exists(marker) || File.Exists(Path.Combine(root, ".aura-install-pending")))
            throw new IOException("Сначала завершите установку Aura.");
        string legacy = Path.Combine(root, "Uninstall.exe");
        string compact = Path.Combine(app, "AuraUninstall.exe");
        string? self = compact.Equals(process, Same) ? compact : legacy.Equals(process, Same) ? legacy : null;
        var files = InstalledFiles.Inspect(app);
        files.EnsureDeletable(self, File.Exists(legacy) ? [marker, legacy] : [marker]);
        // До подтверждения удаления сохраняем как минимум рабочий деинсталлятор,
        // метку и запись в «Установленных программах». При отказе остаётся путь повтора.
        string? retry = self ?? (File.Exists(compact) ? compact : File.Exists(legacy) ? legacy : null);
        if (retry is not null && (File.GetAttributes(retry) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Деинсталлятор не должен быть ссылкой.");
        string temporary = Path.Combine(root, ".aura-cleanup-" + Guid.NewGuid().ToString("N") + ".tmp");
        bool moved = false;
        try
        {
            if (retry is not null)
            {
                File.Move(retry, temporary, overwrite: false);
                moved = true;
                if (self is not null) scheduleCleanup(temporary);
            }
            files.Delete(retry);
            if (Directory.Exists(app)) Directory.Delete(app, recursive: false);
            if (retry != legacy) File.Delete(legacy);
            removeComponents();
            unregister();
            File.Delete(marker);
        }
        catch (Exception failure)
        {
            if (moved)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(retry!)!);
                    File.Move(temporary, retry!, overwrite: false);
                }
                catch (Exception restore)
                {
                    throw new IOException($"Не удалось восстановить деинсталлятор. Файл сохранён в {temporary}. " +
                        $"Причина отказа: {failure.Message}", new AggregateException(failure, restore));
                }
            }
            throw;
        }
        if (self is not null) return;
        if (moved) File.Delete(temporary);
        if (!Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root, recursive: false);
    }

    [SupportedOSPlatform("windows")]
    internal static void Unregister(string root)
    {
        const string prefix = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\";
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            foreach (string product in new[] { "InstantReplay", "Aura" })
            {
                string path = prefix + product;
                using var key = hive.OpenSubKey(path);
                if (key?.GetValue("InstallLocation") is string location &&
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(location))
                        .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), Same))
                    hive.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
            }
    }

    internal static void Log(string message)
    {
        try
        {
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Aura");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "setup.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceError("Не удалось записать результат удаления: {0}. {1}", message, ex.Message);
        }
    }

    // Удаление установленного пути и регистрации синхронное. В фоне остаётся только
    // собственный загруженный образ под одноразовым именем. Показ результата —
    // после реального выхода родителя и проверки удаления этого файла.
    [SupportedOSPlatform("windows")]
    internal static void ScheduleCleanup(string temporary, bool silent)
    {
        string readyName = @"Local\Aura.Cleanup." + Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, readyName);
        string script = CleanupScript(new FileInfo(temporary), Environment.ProcessId, readyName, silent);
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        using var cleanup = Process.Start(new ProcessStartInfo(
            "powershell.exe", $"-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        }) ?? throw new IOException("Не удалось запустить очистку деинсталлятора.");
        var timer = Stopwatch.StartNew();
        while (!ready.WaitOne(100))
            if (cleanup.HasExited || timer.Elapsed > TimeSpan.FromSeconds(15))
                throw new IOException("Процесс очистки не подтвердил готовность. Повторите удаление.");
    }

    internal static string CleanupScript(FileInfo file, int pid, string readyName, bool silent) => $$"""
        $ErrorActionPreference = 'Stop'
        $file = '{{file.FullName.Replace("'", "''")}}'
        $root = [IO.Path]::GetDirectoryName($file)
        $parent = Get-Process -Id {{pid}} -ErrorAction Stop
        $null = $parent.Handle
        $ready = [Threading.EventWaitHandle]::OpenExisting('{{readyName}}')
        $null = $ready.Set()
        $ready.Dispose()
        $show = {{(silent ? "$false" : "$true")}}
        try {
            $parent.WaitForExit()
            if ($parent.ExitCode -ne 0) {
                $show = $false
                throw ('Предыдущая операция удаления завершилась с кодом ' + $parent.ExitCode)
            }
            if ([IO.File]::Exists((Join-Path $root '.aura-install-root'))) { throw 'Папка всё ещё зарегистрирована.' }
            $item = Get-Item -LiteralPath $file -Force
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                ($item.Directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                $item.Length -ne {{file.Length}} -or $item.LastWriteTimeUtc.Ticks -ne {{file.LastWriteTimeUtc.Ticks}}) {
                throw 'Временный файл изменился.'
            }
            for ($n = 0; $n -lt 50; $n++) {
                try { [IO.File]::Delete($file); break }
                catch { if ($n -eq 49) { throw }; Start-Sleep -Milliseconds 200 }
            }
            if ([IO.File]::Exists($file)) { throw 'Не удалось удалить временный файл.' }
            if ([IO.Directory]::GetFileSystemEntries($root).Length -eq 0) { [IO.Directory]::Delete($root, $false) }
            $message = 'Aura удалена. Записи и настройки сохранены.'
            $result = 0
        } catch {
            $message = "Очистка не завершена. $file " + $_.Exception.Message
            $result = 1
        } finally { $parent.Dispose() }
        try {
            $logs = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Aura'
            $null = [IO.Directory]::CreateDirectory($logs)
            $stamp = [DateTime]::Now.ToString('yyyy-MM-dd HH:mm:ss')
            [IO.File]::AppendAllText((Join-Path $logs 'setup.log'), "$stamp Помощник, код $result. $message Файл $file" + [Environment]::NewLine)
        } catch { $message += ' Записать журнал не удалось.' }
        if ($show) {
            Add-Type -AssemblyName System.Windows.Forms
            $null = [Windows.Forms.MessageBox]::Show($message, 'Aura')
        }
        exit $result
        """;
}
