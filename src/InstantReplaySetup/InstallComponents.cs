using System.Diagnostics;
using System.IO;
using System.Text;
using Aura.Core.SystemIntegration;

namespace InstantReplaySetup;

// Обе точки входа проверяют фактическое снятие регистрации. Отсутствие
// компонента при повторном удалении штатно, ошибка запроса останавливает его.
internal static class InstallComponents
{
    internal const string IdentityPackageName = "Rizen1322.Aura";

    internal static void RemoveIdentityPackage(Func<string, (int Code, string Output)> run) =>
        Remove("пакет identity", run, "",
            $"Get-AppxPackage -Name '{IdentityPackageName}' -ErrorAction Stop",
            "$component | Remove-AppxPackage -ErrorAction Stop");

    internal static void RemoveStartupTask(string sid, Func<string, (int Code, string Output)> run)
    {
        string name = StartupTaskPolicy.Name(sid);
        Remove("задачу автозапуска", run,
            $$"""
            $service = New-Object -ComObject 'Schedule.Service'
            $service.Connect()
            $tasks = $service.GetFolder('\')
            $name = '{{name.Replace("'", "''")}}'
            """,
            """
            try { $tasks.GetTask($name) }
            catch {
                # HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND).
                if ($_.Exception.GetBaseException().HResult -ne -2147024894) { throw }
            }
            """,
            "$tasks.DeleteTask($name, 0)");
    }

    private static void Remove(string title, Func<string, (int Code, string Output)> run,
        string initialize, string query, string delete)
    {
        string script = "$ErrorActionPreference = 'Stop'\n" + initialize + "\n" + VerifiedRemovalScript(query, delete);
        var (code, output) = run(script);
        if (code != 0) throw new IOException($"Не удалось удалить {title} (код {code}). {output}");
    }

    internal static string VerifiedRemovalScript(string query, string delete) => $$"""
            function Get-AuraComponent {
                {{query}}
            }
            $component = Get-AuraComponent
            if ($null -ne $component) {
                {{delete}}
                if ($null -ne (Get-AuraComponent)) { throw 'Компонент остался зарегистрированным.' }
            }
            """;

    internal static (int Code, string Output) RunPowerShell(string script)
    {
        try
        {
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var psi = new ProcessStartInfo("powershell.exe",
                $"-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p is null) return (-1, "процесс не запустился");

            // Оба потока читаем сразу и параллельно: синхронный ReadToEnd до
            // WaitForExit встаёт намертво, если powershell заполнил буфер трубы и
            // ждёт, пока мы его вычитаем. Раньше установка могла зависнуть на
            // регистрации пакета identity.
            Task<string> stdout = p.StandardOutput.ReadToEndAsync();
            Task<string> stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(60000)) return PowerShellTimeout(p, stdout, stderr);
            // Даже после выхода процесса открытый дескриптор в его потомке
            // может удерживать канал. Не ждём такой вывод бессрочно.
            if (!Task.WaitAll([stdout, stderr], 2000)) return (-1, "Не удалось дочитать ответ PowerShell.");
            string output = (stdout.Result + stderr.Result).Trim();
            return (p.ExitCode, output.Replace("\r\n", " "));
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    private static (int Code, string Output) PowerShellTimeout(Process process, Task<string> stdout, Task<string> stderr)
    {
        var errors = new List<string> { "PowerShell не завершился за 60 секунд" };
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(2000)) errors.Add("не удалось дождаться остановки");
        }
        catch (Exception ex) { errors.Add("ошибка остановки: " + ex.Message); }
        try
        {
            if (!Task.WaitAll([stdout, stderr], 2000)) errors.Add("не получен ответ");
        }
        catch (AggregateException ex) { errors.Add("ошибка чтения: " + ex.GetBaseException().Message); }
        return (-1, string.Join(", ", errors));
    }
}
