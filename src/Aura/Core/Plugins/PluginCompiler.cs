using Microsoft.CodeAnalysis;
using Aura.Core.Settings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Aura.Core.Plugins;

internal static class PluginCompiler
{
    // Только встроенные библиотеки .NET, WPF и SDK. Никаких проектов, MSBuild-целей,
    // генераторов кода или загрузки пользовательских сборок на этапе компиляции.
    private static readonly Lazy<MetadataReference[]> References = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Where(path => Path.GetFileNameWithoutExtension(path) is
            "Aura.PluginSdk" or "PresentationCore" or "PresentationFramework" or "WindowsBase" or
            "Microsoft.CSharp" or "Microsoft.Win32.Registry" or "mscorlib" or "netstandard" or "System"
            || Path.GetFileName(path).StartsWith("System.", StringComparison.OrdinalIgnoreCase))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray());

    private const string Imports = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Aura.PluginSdk;
        """;

    public static byte[] Read(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 1024 * 1024) throw new InvalidDataException(Loc.Text("Плагин превышает 1 МБ.", "Source exceeds 1 MB."));
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    internal static PluginPackage Compile(string name, byte[] source, CancellationToken token)
    {
        var tree = CSharpSyntaxTree.ParseText(SourceText.From(source, source.Length,
            encoding: System.Text.Encoding.UTF8, throwIfBinaryDetected: true), path: name, cancellationToken: token);
        var compilation = CSharpCompilation.Create("AuraPlugin_" + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(source))[..16],
            [CSharpSyntaxTree.ParseText(Imports), tree], References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release, deterministic: true,
                nullableContextOptions: NullableContextOptions.Enable));
        using var result = new MemoryStream();
        var output = compilation.Emit(result, cancellationToken: token);
        if (!output.Success)
            throw new InvalidDataException(string.Join(Environment.NewLine, output.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error).Take(8)));
        var contract = compilation.GetTypeByMetadataName("Aura.PluginSdk.IAuraPlugin")!;
        var plugins = compilation.Assembly.GlobalNamespace.GetNamespaceTypes()
            .Where(t => t.TypeKind == TypeKind.Class && !t.IsAbstract && !t.IsGenericType
                && t.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public && t.AllInterfaces.Contains(contract, SymbolEqualityComparer.Default)
                && t.InstanceConstructors.Any(c => c.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public && c.Parameters.Length == 0));
        if (plugins.Count() != 1)
            throw new InvalidDataException(Loc.Text("Нужен один открытый класс IAuraPlugin с конструктором без параметров.", "Provide one public IAuraPlugin class with a parameterless constructor."));
        return new PluginPackage(name, result.ToArray(), source);
    }

    private static IEnumerable<INamedTypeSymbol> GetNamespaceTypes(this INamespaceSymbol ns) =>
        ns.GetTypeMembers().Concat(ns.GetNamespaceMembers().SelectMany(GetNamespaceTypes));
}
