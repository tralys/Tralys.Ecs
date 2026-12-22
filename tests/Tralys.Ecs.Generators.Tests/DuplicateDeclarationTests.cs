using Microsoft.CodeAnalysis;
using Tralys.Ecs.Generators.Analyzers;

namespace Tralys.Ecs.Generators.Tests;

public sealed class DuplicateDeclarationTests
{
    [Test]
    public async Task A_type_name_already_declared_by_a_referenced_assembly_is_an_error()
    {
        var library = GeneratorHarness.Compile(
            "Library",
            "namespace Shared; [Tralys.Ecs.Component] public partial struct Owned { public int V; }",
            []
        );
        using var image = new MemoryStream();
        var emitted = library.Emit(image);
        var reference = MetadataReference.CreateFromImage(image.ToArray());

        var (_, diagnostics) = await GeneratorHarness.Diagnose(
            "Consumer",
            "namespace Shared; [Tralys.Ecs.Component] public partial struct Owned { public int V; }",
            [reference],
            new DuplicateDeclarationAnalyzer()
        );

        await Assert.That(emitted.Success).IsTrue();
        await Assert.That(diagnostics.Select(d => d.Id)).Contains("TECS0002");
    }

    [Test]
    public async Task A_closed_generic_two_referenced_assemblies_declare_is_an_error()
    {
        MetadataReference Compiled(string name, string source, params MetadataReference[] uses) =>
            GeneratorHarness.Compile(name, source, uses).ToMetadataReference();
        const string closing = "[assembly: Tralys.Ecs.ComponentInstance<Shared.Cell<int>>]";
        var generic = Compiled(
            "Generic",
            "namespace Shared; [Tralys.Ecs.Component] public partial struct Cell<T> { public T V; }"
        );

        var (_, diagnostics) = await GeneratorHarness.Diagnose(
            "Consumer",
            "",
            [generic, Compiled("Left", closing, generic), Compiled("Right", closing, generic)],
            new DuplicateDeclarationAnalyzer()
        );

        await Assert.That(diagnostics.Select(d => d.Id)).IsEquivalentTo(["TECS0002"]);
    }
}
