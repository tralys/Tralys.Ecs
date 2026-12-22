using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Tralys.Ecs.Generators.Tests;

static class GeneratorHarness
{
    static readonly ImmutableArray<MetadataReference> References =
    [
        .. File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "harness.references"))
            .Select(path => MetadataReference.CreateFromFile(path)),
    ];

    public static Compilation Compile(string name, string source, MetadataReference[] extra) =>
        Compile(name, source, extra, out _);

    public static Compilation Compile(
        string name,
        string source,
        MetadataReference[] extra,
        out ImmutableArray<Diagnostic> diagnostics,
        LanguageVersion version = LanguageVersion.Default
    )
    {
        var options = new CSharpParseOptions(version);
        var compilation = CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(source, options)],
            [.. References, .. extra],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        CSharpGeneratorDriver
            .Create([new EcsGenerator().AsSourceGenerator()], parseOptions: options)
            .RunGeneratorsAndUpdateCompilation(compilation, out var generated, out diagnostics);
        return generated;
    }

    public static async Task<Diagnosed> Diagnose(
        string name,
        string source,
        MetadataReference[] extra,
        params DiagnosticAnalyzer[] analyzers
    )
    {
        var compilation = Compile(name, source, extra, out var generated);
        Compiles(compilation);
        if (analyzers.Length == 0)
            return new(compilation, generated);
        var analyzed = await compilation
            .WithAnalyzers([.. analyzers])
            .GetAnalyzerDiagnosticsAsync();
        return new(compilation, [.. generated, .. analyzed]);
    }

    public static void Compiles(Compilation compilation)
    {
        var errors = compilation
            .GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException(
                $"The snippet does not compile:\n{string.Join("\n", errors)}"
            );
    }
}

sealed record Diagnosed(Compilation Compilation, ImmutableArray<Diagnostic> Diagnostics)
{
    public ImmutableArray<string> Ids => [.. Diagnostics.Select(d => d.Id)];
}
