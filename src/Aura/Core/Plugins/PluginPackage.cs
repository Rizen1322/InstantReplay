using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Aura.PluginSdk;
using Aura.Core.Settings;

namespace Aura.Core.Plugins;

// Доверие относится ко всему набору DLL. Между проверкой и запуском не перечитываем файлы.
internal sealed class PluginPackage
{
    private readonly Dictionary<string, byte[]> _assemblies = new(StringComparer.OrdinalIgnoreCase);
    public string Id { get; }
    public string Hash { get; }

    internal static bool ValidId(string id) =>
        Regex.IsMatch(id, @"\A[A-Za-z][A-Za-z0-9_.-]{0,63}\z") && !id.EndsWith('.')
        && !Regex.IsMatch(id, @"\A(CON|AUX|PRN|NUL|COM[1-9]|LPT[1-9])(\.|$)", RegexOptions.IgnoreCase)
        && !id.Equals("Aura.PluginSdk", StringComparison.OrdinalIgnoreCase);

    internal PluginPackage(string fileName, byte[] compiled, byte[] source)
    {
        Id = fileName;
        _assemblies.Add(Id, compiled);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(SHA256.HashData(source));
        hash.AppendData(compiled);
        Hash = Convert.ToHexString(hash.GetHashAndReset());
    }

    public PluginPackage(string folder)
    {
        Id = Path.GetFileName(folder);
        if (!ValidId(Id)) throw new InvalidDataException(Loc.Text("Недопустимое имя папки плагина.", "Invalid plugin folder name."));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long remaining = 128L << 20;
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.dll").OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            string key = Path.GetFileNameWithoutExtension(file.Name);
            if (key.Equals("Aura.PluginSdk", StringComparison.OrdinalIgnoreCase)) continue;
            using var stream = file.OpenRead();
            if ((remaining -= stream.Length) < 0 || _assemblies.Count >= 128)
                throw new InvalidDataException(Loc.Text("Лимит пакета — 128 МБ и 128 сборок.", "Package limit exceeded (128 MB or 128 assemblies)."));
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            _assemblies.Add(key, bytes);
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(file.Name + "\0"));
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }
        if (!_assemblies.ContainsKey(Id)) throw new FileNotFoundException(Loc.Text($"Нужна сборка {Id}.dll", $"Missing assembly {Id}.dll"));
        Hash = Convert.ToHexString(hash.GetHashAndReset());
    }

    public sealed class Loader(PluginPackage package) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            var sdk = typeof(IAuraPlugin).Assembly;
            if (string.Equals(name.Name, sdk.GetName().Name, StringComparison.OrdinalIgnoreCase)) return sdk;
            return package._assemblies.TryGetValue(name.Name!, out var bytes)
                ? LoadFromStream(new MemoryStream(bytes, writable: false)) : null;
        }

        public IAuraPlugin Create()
        {
            var assembly = LoadFromStream(new MemoryStream(package._assemblies[package.Id], writable: false));
            var types = assembly.GetExportedTypes().Where(t => !t.IsAbstract && typeof(IAuraPlugin).IsAssignableFrom(t)).ToArray();
            if (types.Length != 1) throw new InvalidDataException(Loc.Text("Нужен один открытый класс IAuraPlugin.", "Provide one public IAuraPlugin class."));
            return (IAuraPlugin)Activator.CreateInstance(types[0])!;
        }
    }
}
