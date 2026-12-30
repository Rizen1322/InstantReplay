using System.Security.Cryptography;

namespace Aura.Core.Plugins;

internal sealed partial class PluginHost
{
    // SHA-256 исходных файлов из git, для каждой версии отдельно CRLF и LF.
    // Сравниваем точные байты, включая пробелы, комментарии и кодировку.
    private static readonly string[] LegacyKeyframeHashes =
    [
        // 54ddaa1
        "13484D9247D2605DD6B0EF22C47D4DB8FA5FBD33E9ADEBE7056BBB4F8B7D6960",
        "29B505912A231868871FC8EF2005DBBA2632F7579F1154020D6326AB829262C9",
        // 3577800
        "717FB29F53BDFC6859E77CEF9A5139582D1C368203A6F2FA59ECE8B36711241C",
        "BEED30B1544BC727F979C5B340D567586A4E87B63F246394C0FC4C29A3FAB77D"
    ];

    internal static void UpgradeKeyframe(string target, string template, ReadOnlySpan<string> knownHashes)
    {
        if ((File.GetAttributes(target) & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) != 0) return;
        // Не позволяем редактору писать в проверяемый файл до атомарной замены.
        using var current = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (current.Length > 1024 * 1024) return;
        string hash = Convert.ToHexString(SHA256.HashData(current));
        if (!knownHashes.Contains(hash)) return;

        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.Copy(template, temp, overwrite: false);
        try
        {
            // Редактор мог подменить файл через переименование во время копирования.
            if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) return;
            using var latest = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (latest.Length != current.Length || Convert.ToHexString(SHA256.HashData(latest)) != hash) return;
            File.Replace(temp, target, destinationBackupFileName: null);
        }
        finally { File.Delete(temp); }
    }
}
