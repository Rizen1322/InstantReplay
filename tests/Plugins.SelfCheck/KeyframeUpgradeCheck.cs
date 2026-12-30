using System.IO;
using System.Security.Cryptography;
using Aura.Core.Plugins;
using Aura.Core.Settings;

internal static partial class Program
{
    private static void TestKeyframeUpgrade()
    {
        string target = Path.Combine(PluginHost.Root, PluginHost.DefaultFile);
        string template = Path.Combine(AppContext.BaseDirectory, "PluginTemplate", PluginHost.DefaultFile);
        string data = Path.Combine(SettingsManager.Dir, "PluginData", PluginHost.DefaultFile);
        string marker = Path.Combine(data, ".installed");
        string settings = Path.Combine(data, "keyframe.json");
        Check(SettingsManager.Dir == Environment.GetEnvironmentVariable("AURA_DATA_DIR") &&
              !File.Exists(target) && !Directory.Exists(data), "Expected an empty, isolated Keyframe profile");

        PluginHost.InstallKeyframe();
        byte[] expected = File.ReadAllBytes(template);
        Check(File.Exists(marker) && expected.SequenceEqual(File.ReadAllBytes(target)), "Missing bundled Keyframe");
        File.WriteAllText(settings, "{\"Hold\":75}");

        // A synthetic previous release keeps this check independent of Git history in a shallow checkout.
        byte[] previous = "// old bundled source\r\n"u8.ToArray();
        string hash = Convert.ToHexString(SHA256.HashData(previous));
        File.WriteAllBytes(target, previous);
        PluginHost.UpgradeKeyframe(target, template, [hash]);
        Check(expected.SequenceEqual(File.ReadAllBytes(target)), "Unmodified source did not upgrade");
        Check(!Directory.EnumerateFiles(PluginHost.Root, "Keyframe.cs.*.tmp").Any(), "Staging file left behind");

        File.WriteAllBytes(target, previous);
        File.AppendAllText(target, " ");
        var edited = File.ReadAllBytes(target);
        PluginHost.UpgradeKeyframe(target, template, [hash]);
        PluginHost.InstallKeyframe();
        Check(edited.SequenceEqual(File.ReadAllBytes(target)), "Edited Keyframe was replaced");
        File.Delete(target);
        PluginHost.InstallKeyframe();
        Check(!File.Exists(target), "Removed Keyframe was reinstalled");
        Check(File.ReadAllText(settings) == "{\"Hold\":75}", "Plugin settings changed");
        File.Delete(settings);
        File.Delete(marker);
        Directory.Delete(data);
        Console.WriteLine("PASS: Keyframe upgrade, local edits, deletion and settings");
    }
}
