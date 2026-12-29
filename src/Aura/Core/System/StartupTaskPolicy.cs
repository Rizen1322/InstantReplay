using System.IO;
using System.Xml.Linq;

namespace Aura.Core.SystemIntegration;

internal interface IStartupTaskStore
{
    string Read(string name);
    void Register(string name, string xml);
    void Delete(string name);
}

/// <summary>Сравнение и миграция задач без обращения к реальному Планировщику.</summary>
internal static class StartupTaskPolicy
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    internal static string Name(string sid) => $"Aura-{sid}";

    internal static string Definition(string user, string exePath)
    {
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{System.Security.SecurityElement.Escape(user)}</UserId></LogonTrigger></Triggers>
              <Principals><Principal id="Author">
                <UserId>{System.Security.SecurityElement.Escape(user)}</UserId>
                <LogonType>InteractiveToken</LogonType>
                <RunLevel>HighestAvailable</RunLevel>
              </Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
              </Settings>
              <Actions Context="Author"><Exec>
                <Command>"{System.Security.SecurityElement.Escape(exePath)}"</Command>
                <Arguments>--autostart</Arguments>
                <WorkingDirectory>{System.Security.SecurityElement.Escape(Path.GetDirectoryName(exePath))}</WorkingDirectory>
              </Exec></Actions>
            </Task>
            """;
    }

    private static XElement? Single(XElement? parent, string kind)
    {
        if (parent is null) return null;
        var elements = parent.Elements().Take(2).ToArray();
        return elements.Length == 1 && elements[0].Name == Ns + kind ? elements[0] : null;
    }

    private static XElement? Exec(XElement? root) => Single(root?.Element(Ns + "Actions"), "Exec");

    private static bool OwnedBy(XElement? root, Func<string, bool> currentUser)
    {
        var principal = Single(root?.Element(Ns + "Principals"), "Principal");
        var trigger = Single(root?.Element(Ns + "Triggers"), "LogonTrigger");
        return principal?.Element(Ns + "UserId")?.Value is { Length: > 0 } user && currentUser(user)
            && trigger?.Element(Ns + "UserId")?.Value is { Length: > 0 } triggerUser && currentUser(triggerUser);
    }

    private static bool Matches(XElement? root, string exePath, Func<string, bool> currentUser)
    {
        if (!OwnedBy(root, currentUser)) return false;
        var exec = Exec(root);
        var settings = root!.Element(Ns + "Settings");
        var trigger = Single(root.Element(Ns + "Triggers"), "LogonTrigger");
        var principal = Single(root.Element(Ns + "Principals"), "Principal");
        return string.Equals(exec?.Element(Ns + "Command")?.Value.Trim('"'), exePath, StringComparison.OrdinalIgnoreCase)
            && exec?.Element(Ns + "Arguments")?.Value == "--autostart"
            && settings?.Element(Ns + "Priority")?.Value == "4"
            && settings.Element(Ns + "Enabled")?.Value != "false"
            && trigger?.Element(Ns + "Enabled")?.Value != "false"
            && principal?.Element(Ns + "RunLevel")?.Value == "HighestAvailable";
    }

    private static XElement? Read(IStartupTaskStore store, string name)
    {
        var xml = store.Read(name);
        return xml.Length == 0 ? null : XElement.Parse(xml);
    }

    internal static bool IsEnabled(IStartupTaskStore store, string sid, string exePath, Func<string, bool> currentUser)
        => Matches(Read(store, Name(sid)), exePath, currentUser);

    /// <returns>Старая задача этого пользователя запускала приложение свёрнутым.</returns>
    internal static bool Apply(IStartupTaskStore store, string sid, string exePath, bool enabled, Func<string, bool> currentUser)
    {
        string name = Name(sid);
        var current = Read(store, name);
        if (current is not null && !OwnedBy(current, currentUser))
            throw new InvalidOperationException("Задача автозапуска относится к другой учётной записи.");
        if (enabled && !Matches(current, exePath, currentUser))
            store.Register(name, Definition(sid, exePath));
        if (!enabled && current is not null) store.Delete(name);
        var verified = Read(store, name);
        if (enabled ? !Matches(verified, exePath, currentUser) : verified is not null)
            throw new InvalidOperationException("Планировщик не подтвердил изменение автозапуска.");

        bool minimized = false;
        foreach (var legacy in new[] { "Aura", "InstantReplay" })
        {
            var task = Read(store, legacy);
            if (!OwnedBy(task, currentUser)) continue;
            var exec = Exec(task);
            var file = Path.GetFileName(exec?.Element(Ns + "Command")?.Value.Trim('"'));
            if (!string.Equals(file, "Aura.exe", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(file, "InstantReplay.exe", StringComparison.OrdinalIgnoreCase)) continue;
            minimized |= exec?.Element(Ns + "Arguments")?.Value == "--minimized";
            store.Delete(legacy);
            if (Read(store, legacy) is not null) throw new InvalidOperationException("Прежняя задача автозапуска не удалена.");
        }
        return minimized;
    }
}
