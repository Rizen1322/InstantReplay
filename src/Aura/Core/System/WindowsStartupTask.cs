using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Aura.Core.Tools;
using Microsoft.Win32.SafeHandles;

namespace Aura.Core.SystemIntegration;

[SupportedOSPlatform("windows")]
internal sealed class WindowsStartupTask : IStartupTaskStore
{
    private readonly string _sid = InteractiveSid();

    internal bool Apply(bool enabled, string exePath)
    {
        if (enabled && !ExecutableTrust.IsProtected(exePath))
            throw new InvalidOperationException("Для автозапуска нужна защищённая папка установки Aura.");
        return StartupTaskPolicy.Apply(this, _sid, exePath, enabled, IsCurrentUser);
    }

    internal bool IsEnabled(string path) => StartupTaskPolicy.IsEnabled(this, _sid, path, IsCurrentUser);

    private bool IsCurrentUser(string account)
    {
        if (account.StartsWith("S-", StringComparison.OrdinalIgnoreCase))
            return account.Equals(_sid, StringComparison.OrdinalIgnoreCase);
        try { return new NTAccount(account).Translate(typeof(SecurityIdentifier)).Value == _sid; }
        catch (IdentityNotMappedException) { return false; }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    private static string InteractiveSid()
    {
        using var current = WindowsIdentity.GetCurrent();
        IntPtr shell = GetShellWindow();
        if (shell == IntPtr.Zero) throw new InvalidOperationException("Оболочка Windows пока недоступна.");
        GetWindowThreadProcessId(shell, out uint pid);
        using var process = System.Diagnostics.Process.GetProcessById((int)pid);
        if (!OpenProcessToken(process.Handle, 8, out var token))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        using (token)
        using (var interactive = new WindowsIdentity(token.DangerousGetHandle()))
            if (current.User is null || current.User != interactive.User)
                throw new InvalidOperationException("Запустите Aura под своей учётной записью Windows.");
        return current.User.Value;
    }

    public void Register(string name, string xml) => WithTaskFolder(folder =>
    {
        object task = folder.RegisterTask(name, xml, 6, null, null, 3, null);
        Marshal.FinalReleaseComObject(task);
        return true;
    });

    public void Delete(string name) => WithTaskFolder(folder => { folder.DeleteTask(name, 0); return true; });

    // COM avoids writable task files and console encoding/pipe timeouts.
    [SupportedOSPlatform("windows")]
    private static T WithTaskFolder<T>(Func<dynamic, T> action)
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        object? folder = null;
        try
        {
            service.Connect();
            folder = service.GetFolder(@"\");
            return action(folder);
        }
        finally
        {
            if (folder is not null) Marshal.FinalReleaseComObject(folder);
            Marshal.FinalReleaseComObject(service);
        }
    }

    [SupportedOSPlatform("windows")]
    public string Read(string name) => WithTaskFolder(folder =>
    {
        object? task = null;
        try { task = folder.GetTask(name); return (string)((dynamic)task).Xml; }
        catch (System.IO.FileNotFoundException) { return ""; }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80070002)) { return ""; }
        finally { if (task is not null) Marshal.FinalReleaseComObject(task); }
    });
}
