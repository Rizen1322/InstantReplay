using System.Diagnostics;
using System.Runtime.InteropServices;
using Aura.Core.SystemIntegration;
using InstantReplaySetup;
using Microsoft.Win32;

namespace AuraUninstall;

internal static class Program
{
    private const string AppName = "Aura";
    private const string OldAppName = "Instant Replay";
    private const string ProcessName = "Aura";
    private const string OldProcessName = "InstantReplay";

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";


    private const uint MbOk = 0;
    private const uint MbOkCancel = 1;

    private const uint MbIconWarning = 0x30;
    private const int IdOk = 1;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint type);

    [STAThread]
    private static int Main(string[] args)
    {
        // Права администратора просим сами, а не манифестом (см. app.manifest)
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
            if (!new System.Security.Principal.WindowsPrincipal(identity)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            {
                try
                {
                    var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
                    foreach (string arg in args) psi.ArgumentList.Add(arg);
                    using var elevated = Process.Start(psi);
                    if (elevated is null) return 3;
                    elevated.WaitForExit();
                    return elevated.ExitCode;
                }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    return 1;   // отказ в окне UAC
                }
            }

        bool silent = args.Any(arg => arg.Equals("/silent", StringComparison.OrdinalIgnoreCase) ||
                                      arg.Equals("--silent", StringComparison.OrdinalIgnoreCase));
        if (!UninstallLayout.TryResolveInstallRoot(Environment.ProcessPath, out string root) ||
            !UninstallLayout.IsSafeInstallRoot(root, Environment.ProcessPath))
        {
            const string error = "Не удалось определить безопасную папку установки.";
            InstallRemoval.Log(error);
            if (!silent) MessageBoxW(0, error, "Aura", MbOk | MbIconWarning);
            return 2;
        }

        if (!silent && MessageBoxW(
                0,
                "Удалить Aura?\n\nЗаписи и настройки останутся на месте.",
                "Удаление Aura",
                MbOkCancel | MbIconWarning) != IdOk)
            return 1;

        try
        {
            using var exclusive = InstallOperation.AcquireExclusive();
            string app = Path.Combine(root, "app");
            InstalledFiles.Inspect(app);
            InstallShutdown.Close([root]);
            InstallShutdown.EnsureClosed([root]);
            string? pending = null;
            InstallRemoval.Apply(root, Environment.ProcessPath, () =>
            {
                DeleteShortcuts();
                DeleteLegacyRunEntries();
                DeleteScheduledTasks();
                InstallComponents.RemoveIdentityPackage(InstallComponents.RunPowerShell);
                DeleteBundledFfmpeg(root);
            }, () => InstallRemoval.Unregister(root), file =>
            {
                InstallRemoval.ScheduleCleanup(file, silent);
                pending = file;
            });
            // Здесь 0 подтверждает передачу последнего шага. Помощник ждёт выхода
            // именно этого процесса и пишет окончательный результат в setup.log.
            if (pending is not null) InstallRemoval.Log($"Очистка передана помощнику. Файл {pending}");
            return 0;
        }
        catch (Exception ex)
        {
            InstallRemoval.Log($"Ошибка удаления Aura: {ex.Message}");
            if (!silent) MessageBoxW(0, $"Не удалось удалить Aura:\n\n{ex.Message}", "Aura", MbOk | MbIconWarning);
            return 3;
        }
    }

    private static void DeleteBundledFfmpeg(string root)
    {
        string standardRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Aura");
        if (!Path.TrimEndingDirectorySeparator(root).Equals(standardRoot, StringComparison.OrdinalIgnoreCase)) return;
        string folder = Path.Combine(root, "ffmpeg");
        if (!Directory.Exists(folder) || UninstallLayout.HasReparsePoint(folder)) return;
        // Установщик FFmpeg кладёт сюда только исполняемый файл. Остальное может
        // принадлежать пользователю, включая записи и скриншоты.
        TryDelete(Path.Combine(folder, "ffmpeg.exe"));
        try { Directory.Delete(folder, recursive: false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            InstallRemoval.Log($"Папка ffmpeg оставлена на диске: {ex.Message}");
        }
    }

    private static void DeleteShortcuts()
    {
        foreach (string name in new[] { AppName, OldAppName })
        {
            TryDelete(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                "Programs",
                $"{name}.lnk"));
            TryDelete(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                "Programs",
                $"{name}.lnk"));
            TryDelete(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                $"{name}.lnk"));
        }
    }

    private static void DeleteLegacyRunEntries()
    {
        using RegistryKey? run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        run?.DeleteValue(ProcessName, throwOnMissingValue: false);
        run?.DeleteValue(OldProcessName, throwOnMissingValue: false);
    }

    private static void DeleteScheduledTasks()
    {
        using var current = System.Security.Principal.WindowsIdentity.GetCurrent();
        string sid = current.User?.Value ?? throw new IOException("Не удалось определить пользователя задачи автозапуска.");
        InstallComponents.RemoveStartupTask(sid, InstallComponents.RunPowerShell);
    }

    private static void TryDelete(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }
}
