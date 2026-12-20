using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cure.Tests;

internal static class RoslynHelpers
{
    /// <summary>Referensi framework saja; assembly tes dan pustaka pihak ketiga sengaja tidak ikut.</summary>
    public static readonly IReadOnlyList<MetadataReference> FrameworkReferences =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Where(p =>
        {
            var name = Path.GetFileNameWithoutExtension(p);
            return name.StartsWith("System.", StringComparison.Ordinal) || name is "System" or "netstandard" or "mscorlib"
                || name == "Microsoft.CSharp" || name == "Microsoft.Win32.Primitives";
        })
        .OrderBy(p => p, StringComparer.Ordinal)
        .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
        .ToList();

    public static CSharpCompilation Compile(string assemblyName, string source, params MetadataReference[] extra) =>
        CSharpCompilation.Create(assemblyName,
            new[] { CSharpSyntaxTree.ParseText(source, path: assemblyName + ".cs") },
            FrameworkReferences.Concat(extra),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    /// <summary>Mengompilasi pustaka dependensi ke memori dan mengembalikan referensinya.</summary>
    public static MetadataReference EmitLibrary(string assemblyName, string source)
    {
        var compilation = Compile(assemblyName, source);
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    public static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, params DiagnosticAnalyzer[] analyzers)
    {
        var compilation = Compile("Analyzed", source);
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, "sumber tes harus terkompilasi: " + string.Join("\n", errors));
        return await compilation.WithAnalyzers(ImmutableArray.Create(analyzers)).GetAnalyzerDiagnosticsAsync();
    }
}
