using Aura.Core.Settings;
using System.Runtime.Versioning;

using Microsoft.Win32;
using Aura.Core.Logging;

namespace Aura.Core.SystemIntegration;

/// <summary>
/// Автозапуск вместе с Windows.
///
/// Приложение работает от администратора (нужно для хоткеев поверх игр с анти-читом),
/// а такой процесс НЕЛЬЗЯ запустить из HKCU\...\Run — Windows молча его пропускает
/// при входе. Поэтому автозапуск делаем через Планировщик задач с наивысшими правами
/// (RunLevel=Highest): он стартует при входе в систему БЕЗ запроса UAC.
///
/// Заодно подчищаем старую запись в Run (осталась от прежних версий) — иначе была бы
/// вторая, неработающая попытка автозапуска.
/// </summary>
public static class StartupManager
{
    private static string ExePath => Environment.ProcessPath ?? "";
    internal static bool? Actual { get; private set; }
    internal static string? Error { get; private set; }

    /// <summary>Возвращает только подтверждённое состояние. Не прячем ошибки за сохранённым желанием.</summary>
    [SupportedOSPlatform("windows")]
    internal static bool Reconcile(bool wanted)
    {
        WindowsStartupTask? task = null;
        try
        {
            HardenInstallDirectory();
#if DEBUG
            if (wanted) throw new InvalidOperationException(Loc.Text("Автозапуск доступен только для установленной Aura.", "Startup is available for installed Aura only."));
#endif
            task = new WindowsStartupTask();
            bool minimized = task.Apply(wanted, ExePath);
            Actual = wanted;
            Error = null;
            RemoveLegacyRunEntry();
            return minimized;
        }
        catch (Exception ex)
        {
            Actual = null;
            try { Actual = task?.IsEnabled(ExePath); }
            catch (Exception readError) { Log.Warn("Startup", $"Проверка автозапуска: {readError.Message}"); }
            Error = ex.Message;
            Log.Warn("Startup", $"Автозапуск: {Error}");
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RemoveLegacyRunEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            key?.DeleteValue("Aura", throwOnMissingValue: false);
            key?.DeleteValue("InstantReplay", throwOnMissingValue: false);
        }
        catch (Exception ex) { Log.Warn("Startup", $"Удаление старого автозапуска: {ex.Message}"); }
    }

    /// <summary>
    /// Папка установки, куда может писать обычный пользователь, превращает задачу
    /// с наивысшими правами в дыру: любая программа подменит Aura.exe или подложит
    /// рядом DLL и получит права администратора при входе, без запроса UAC.
    /// Установщик теперь ставит в Program Files и сам закрывает права, а здесь
    /// вторая линия: старые установки закрываются при первом же запуске.
    /// Трогаем только настоящую раскладку установки: &lt;корень&gt;\app\Aura.exe и метка.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void HardenInstallDirectory()
    {
        try
        {
            string app = Path.GetDirectoryName(ExePath)!;
            string? root = Path.GetDirectoryName(app);
            if (root is null || !Path.GetFileName(app).Equals("app", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(Path.Combine(root, ".aura-install-root"))) return;
            if (!WritableByUsers(root)) return;

            var security = new System.Security.AccessControl.DirectorySecurity();
            security.SetOwner(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null));
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var inherit = System.Security.AccessControl.InheritanceFlags.ContainerInherit |
                          System.Security.AccessControl.InheritanceFlags.ObjectInherit;
            void Add(string sid, System.Security.AccessControl.FileSystemRights rights) =>
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(sid), rights, inherit,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow));
            Add("S-1-5-18", System.Security.AccessControl.FileSystemRights.FullControl);        // SYSTEM
            Add("S-1-5-32-544", System.Security.AccessControl.FileSystemRights.FullControl);    // Администраторы
            Add("S-1-5-32-545", System.Security.AccessControl.FileSystemRights.ReadAndExecute); // Пользователи
            Add("S-1-15-2-1", System.Security.AccessControl.FileSystemRights.ReadAndExecute);   // Пакеты приложений
            new DirectoryInfo(root).SetAccessControl(security);
            Log.Info("Startup", $"Права на папку установки закрыты от записи: {root}");
        }
        catch (Exception ex) { Log.Warn("Startup", $"Права на папку установки: {ex.Message}"); }
    }

    /// <summary>Может ли в папку писать кто-то, кроме администраторов и системы.</summary>
    [SupportedOSPlatform("windows")]
    private static bool WritableByUsers(string directory)
    {
        var acl = new DirectoryInfo(directory).GetAccessControl();
        string owner = acl.GetOwner(typeof(System.Security.Principal.SecurityIdentifier))!.Value;
        if (owner is not ("S-1-5-18" or "S-1-5-32-544" or "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"))
            return true;
        var rules = acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier));
        const System.Security.AccessControl.FileSystemRights write =
            System.Security.AccessControl.FileSystemRights.WriteData |
            System.Security.AccessControl.FileSystemRights.AppendData |
            System.Security.AccessControl.FileSystemRights.Delete |
            System.Security.AccessControl.FileSystemRights.ChangePermissions |
            System.Security.AccessControl.FileSystemRights.TakeOwnership;
        foreach (System.Security.AccessControl.FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType != System.Security.AccessControl.AccessControlType.Allow) continue;
            // «Только для наследования» (CREATOR OWNER) к самой папке не относится
            if ((rule.PropagationFlags & System.Security.AccessControl.PropagationFlags.InheritOnly) != 0) continue;
            string sid = rule.IdentityReference.Value;
            if (sid is "S-1-5-18" or "S-1-5-32-544" or "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464") continue;
            if ((rule.FileSystemRights & write) != 0) return true;
        }
        return false;
    }

}
