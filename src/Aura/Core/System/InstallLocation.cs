using System.IO;

namespace Aura.Core.SystemIntegration;

internal static class InstallLocation
{
    // Быстрая проверка уже сохранённого пути в UI. Установщик дополнительно
    // разрешит ссылки в фоне, чтобы не ждать недоступный сетевой диск в окне.
    public static bool IsInside(string candidate, string application)
    {
        string folder = Path.GetFullPath(candidate);
        string app = Path.TrimEndingDirectorySeparator(Path.GetFullPath(application));
        return folder.Equals(app, StringComparison.OrdinalIgnoreCase) ||
               folder.StartsWith(app + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsProgramFolder(string candidate, string application, bool includeOtherInstalls = true)
    {
        string current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(application));
        // Проверяем также путь через junction или символьную ссылку.
        var chain = new Stack<string>();
        var directory = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate)));
        while (directory.Parent is { } parent)
        {
            chain.Push(directory.Name);
            directory = parent;
        }
        while (chain.TryPop(out string? name))
        {
            directory = new DirectoryInfo(Path.Combine(directory.FullName, name));
            if (IsManaged(directory)) return true;
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0 &&
                directory.ResolveLinkTarget(returnFinalTarget: true) is DirectoryInfo resolved)
            {
                directory = resolved;
                for (var target = directory; target is not null; target = target.Parent)
                    if (IsManaged(target)) return true;
            }
        }
        return false;

        bool IsManaged(DirectoryInfo path) =>
            path.FullName.Equals(current, StringComparison.OrdinalIgnoreCase) ||
            (includeOtherInstalls && path.Name.Equals("app", StringComparison.OrdinalIgnoreCase) && path.Parent is { } root &&
             File.Exists(Path.Combine(root.FullName, ".aura-install-root")));
    }
}
