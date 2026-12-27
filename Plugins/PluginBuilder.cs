using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.Loader;
using Kinora.Plugins;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace KINORA.Server;

/// <summary>A problem to show to the administrator as it is.</summary>
sealed class PluginException(string message) : Exception(message);

sealed record PluginSetting(string Key, string Label, string Help, string Default, string Kind);
/// <summary>Read from the attributes, without running any code of the plugin. File is relative to the folder of the plugin.</summary>
sealed record PluginInfo(string Name, string Version, string Author, string Description, List<PluginSetting> Settings, string File, string Type);

/// <summary>Turns a folder with C# sources or ready DLLs into something that can be loaded. The compiler is part of the server, no SDK is needed.</summary>
static class PluginBuilder
{
    const string Usings = """
        global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Net.Http;
        global using System.Net.Http.Json; global using System.Threading; global using System.Threading.Tasks; global using Kinora.Plugins;
        """;
    /// <summary>Folders in which nothing of the author is looked for.</summary>
    static readonly string[] Own = ["bin", "obj", "data"];

    /// <summary>Assemblies of the server and of .NET: name → file, or null when it is packed inside the single-file server.</summary>
    static readonly Lazy<Dictionary<string, string?>> Shared = new(() =>
    {
        var all = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) all[Path.GetFileNameWithoutExtension(path)] = File.Exists(path) ? path : null;
        var queue = new Queue<Assembly>([typeof(PluginBuilder).Assembly]);
        while (queue.TryDequeue(out var assembly))
        {
            if (assembly != typeof(PluginBuilder).Assembly || !all.ContainsKey(assembly.GetName().Name!)) all.TryAdd(assembly.GetName().Name!, null);
            foreach (var name in assembly.GetReferencedAssemblies().Where(n => !all.ContainsKey(n.Name!)))
                try { queue.Enqueue(Assembly.Load(name)); all.TryAdd(name.Name!, null); } catch (Exception e) when (e is IOException or BadImageFormatException) { /* optional */ }
        }
        return all;
    });

    public static bool IsShared(string? name) => name != null && Shared.Value.ContainsKey(name);

    static unsafe MetadataReference? Reference(string name, string? file)
    {
        if (file != null) return MetadataReference.CreateFromFile(file);
        try { return Assembly.Load(name).TryGetRawMetadata(out var blob, out var length) ? AssemblyMetadata.Create(ModuleMetadata.CreateFromMetadata((IntPtr)blob, length)).GetReference() : null; }
        catch (Exception e) when (e is IOException or BadImageFormatException) { return null; }
    }

    static IEnumerable<string> Files(string folder, string pattern) => Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories)
        .Where(f => Path.GetRelativePath(folder, f).Split('/', '\\') is var parts && !Own.Contains(parts[0], StringComparer.OrdinalIgnoreCase) && !parts.Any(p => p.StartsWith('.')))
        .Order(StringComparer.Ordinal);

    public static List<string> Sources(string folder) => Files(folder, "*.cs").ToList();
    public static List<string> Libraries(string folder) => Files(folder, "*.dll").Where(f => ManagedName(f) is { } name && !IsShared(name)).ToList();
    static string? ManagedName(string file) { try { return AssemblyName.GetAssemblyName(file).Name; } catch (Exception e) when (e is BadImageFormatException or IOException) { return null; } }

    public static PluginInfo Prepare(string folder, CancellationToken cancel)
    {
        var sources = Sources(folder);
        var libraries = Libraries(folder);
        if (sources.Count == 0 && libraries.Count == 0) throw new PluginException("Nie ma tu pluginu: brakuje plików .cs i .dll.");
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        var trees = sources.Count == 0 ? [] : sources.Select(f => { using var s = File.OpenRead(f); return CSharpSyntaxTree.ParseText(SourceText.From(s), parse, Path.GetRelativePath(folder, f).Replace('\\', '/'), cancel); })
            .Append(CSharpSyntaxTree.ParseText(Usings, parse, "usings", System.Text.Encoding.UTF8, cancel)).ToList();
        var own = libraries.Select(f => (File: f, Reference: (MetadataReference)MetadataReference.CreateFromImage(File.ReadAllBytes(f)))).ToList();
        // The name differs every time, so a new build never meets the previous one.
        var compilation = CSharpCompilation.Create("plugin-" + Guid.NewGuid().ToString("N"), trees, Shared.Value.Select(x => Reference(x.Key, x.Value)).OfType<MetadataReference>().Concat(own.Select(x => x.Reference)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, nullableContextOptions: NullableContextOptions.Enable));

        if (sources.Count > 0)
        {
            using var output = new MemoryStream();
            var result = compilation.Emit(output, cancellationToken: cancel);
            if (!result.Success)
            {
                var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                throw new PluginException("Nie udało się zbudować pluginu.\n" + string.Join("\n", errors.Take(5).Select(d => d.Location.IsInSource ? $"{d.Location.SourceTree!.FilePath}, wiersz {d.Location.GetLineSpan().StartLinePosition.Line + 1}: {d.GetMessage()}" : d.GetMessage())) + (errors.Count > 5 ? $"\nI jeszcze błędów: {errors.Count - 5}." : ""));
            }
            var info = Describe([(Path.Combine("bin", "plugin.dll"), compilation.Assembly)]);
            Directory.CreateDirectory(Path.Combine(folder, "bin"));
            File.WriteAllBytes(Path.Combine(folder, info.File), output.ToArray());
            return info;
        }
        return Describe(own.Select(x => (Path.GetRelativePath(folder, x.File), compilation.GetAssemblyOrModuleSymbol(x.Reference) as IAssemblySymbol)));
    }

    static PluginInfo Describe(IEnumerable<(string File, IAssemblySymbol? Assembly)> assemblies)
    {
        var found = assemblies.Where(a => a.Assembly != null).SelectMany(a => Types(a.Assembly!.GlobalNamespace).Where(IsPlugin).Select(t => (a.File, Type: t))).ToList();
        if (found.Count == 0) throw new PluginException("Nie ma tu pluginu Kinory: żadna klasa nie dziedziczy po KinoraPlugin.");
        if (found.Count > 1) throw new PluginException("Jest tu kilka pluginów, a może być jeden: " + string.Join(", ", found.Select(x => x.Type.Name)) + ".");
        var (file, type) = found[0];
        var main = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == typeof(PluginAttribute).FullName)
            ?? throw new PluginException($"Klasa {type.Name} nie ma atrybutu [Plugin(\"Nazwa\", \"1.0\")].");
        var name = Argument(main, 0).Trim();
        if (name.Length is 0 or > 60) throw new PluginException("Nazwa pluginu musi mieć od 1 do 60 znaków.");
        var settings = type.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == typeof(SettingAttribute).FullName)
            .Select(a => new PluginSetting(Argument(a, 0), Argument(a, 1), Named(a, "Help"), Named(a, "Default"), ((SettingKind)(a.NamedArguments.FirstOrDefault(n => n.Key == "Kind").Value.Value as int? ?? 0)).ToString().ToLowerInvariant())).DistinctBy(s => s.Key).ToList();
        return new(name, Argument(main, 1), Named(main, "Author"), Named(main, "Description"), settings, file, type.OriginalDefinition.ToDisplayString(MetadataName));
    }

    static readonly SymbolDisplayFormat MetadataName = new(typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces);
    static string Argument(AttributeData a, int n) => a.ConstructorArguments.ElementAtOrDefault(n) is { Kind: not TypedConstantKind.Error } c ? c.Value as string ?? "" : "";
    static string Named(AttributeData a, string key) => a.NamedArguments.FirstOrDefault(n => n.Key == key).Value.Value as string ?? "";
    static IEnumerable<INamedTypeSymbol> Types(INamespaceSymbol space) => space.GetTypeMembers().Concat(space.GetNamespaceMembers().SelectMany(Types));
    static bool IsPlugin(INamedTypeSymbol type)
    {
        if (type.IsAbstract || type.TypeKind != TypeKind.Class) return false;
        for (var b = type.BaseType; b != null; b = b.BaseType) if (b.ToDisplayString() == typeof(KinoraPlugin).FullName) return true;
        return false;
    }
}

/// <summary>Loads from memory, so the files can be replaced at any time. .NET and the server are always the running ones.</summary>
sealed class PluginContext(string folder) : AssemblyLoadContext(Path.GetFileName(folder), isCollectible: true)
{
    readonly Dictionary<string, string> _libraries = PluginBuilder.Libraries(folder).GroupBy(f => AssemblyName.GetAssemblyName(f).Name!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    public Assembly LoadFile(string path) => LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));
    protected override Assembly? Load(AssemblyName name) => PluginBuilder.IsShared(name.Name) ? Default.LoadFromAssemblyName(new AssemblyName(name.Name!))
        : _libraries.TryGetValue(name.Name ?? "", out var file) ? LoadFile(file) : null;
}
