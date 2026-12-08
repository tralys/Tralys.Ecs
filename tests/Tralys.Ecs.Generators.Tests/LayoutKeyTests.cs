using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace Tralys.Ecs.Generators.Tests;

public sealed class LayoutKeyTests
{
    const string Prelude = """
        using Tralys.Ecs;
        namespace App;

        """;

    static ulong LayoutOf(string source, params MetadataReference[] references)
    {
        var compilation = GeneratorHarness.Compile(
            "Layout",
            Prelude + source,
            references,
            out var diagnostics
        );
        if (diagnostics.Any(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error))
            throw new InvalidOperationException(string.Join("; ", diagnostics));
        var module = compilation
            .SyntaxTrees.Select(t => t.ToString())
            .First(t => t.Contains("class EcsModule"));
        return ulong.Parse(
            Regex.Match(module, @"__EcsInfo\(\s*""App\.Probe"",\s*\d+,\s*(\d+)UL").Groups[1].Value
        );
    }

    [Test]
    public async Task A_layout_change_below_the_top_level_fields_changes_the_hash()
    {
        (string Before, string After)[] changes =
        [
            (
                "public struct Leash { public int Length; public Entity Holder; } [Component] public partial struct Probe { public Leash Leash; }",
                "public struct Leash { public Entity Holder; public int Length; } [Component] public partial struct Probe { public Leash Leash; }"
            ),
            (
                "[Component] public partial struct Probe { public float Value { get; set; } public int Gear { get; set; } }",
                "[Component] public partial struct Probe { public int Gear { get; set; } public float Value { get; set; } }"
            ),
            (
                "public struct Waypoint { public int X; public int Y; } [Component] public partial struct Probe { public BufferHandle<Waypoint> Path; }",
                "public struct Waypoint { public short X; public short Y; } [Component] public partial struct Probe { public BufferHandle<Waypoint> Path; }"
            ),
            (
                "[Component] public partial struct Probe { public Entity Who; }",
                "[Component] public partial struct Probe { [Capture(CapturePolicy.Skip)] public Entity Who; }"
            ),
            (
                "[Component] public unsafe partial struct Probe { public fixed int Data[4]; }",
                "[Component] public unsafe partial struct Probe { public fixed float Data[4]; }"
            ),
            (
                "[Component] public partial struct Probe { public byte Flag; public long Value; }",
                "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1)] [Component] public partial struct Probe { public byte Flag; public long Value; }"
            ),
            (
                "[Component] public partial struct Probe { public System.Guid Id; }",
                "[Component] public partial struct Probe { public System.Int128 Id; }"
            ),
        ];

        var unchanged = changes
            .Where(c => LayoutOf(c.Before) == LayoutOf(c.After))
            .Select(c => c.After);

        await Assert.That(unchanged).IsEmpty();
    }

    [Test]
    public async Task An_entity_in_an_auto_property_is_reached_through_its_backing_field()
    {
        var compilation = GeneratorHarness.Compile(
            "Layout",
            Prelude + "[Component] public partial struct Probe { public Entity Who { get; set; } }",
            [],
            out var diagnostics
        );
        var probe = compilation
            .SyntaxTrees.Select(t => t.ToString())
            .First(t => t.Contains("__EcsEntityRefs()"));
        var start = probe.IndexOf("__EcsEntityRefs()", StringComparison.Ordinal);
        var refs = probe.Substring(
            start,
            probe.IndexOf("__EcsBufferHandles()", StringComparison.Ordinal) - start
        );

        await Assert
            .That(
                diagnostics
                    .Concat(compilation.GetDiagnostics())
                    .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            )
            .IsEmpty();
        await Assert.That(refs).Contains("<Who>k__BackingField");
    }

    [Test]
    public async Task A_buffer_handle_in_a_private_nested_field_is_out_of_reach()
    {
        GeneratorHarness.Compile(
            "Layout",
            Prelude
                + "public struct Route { BufferHandle<int> stops; public int At; } [Component] public partial struct Probe { public Route Route; }",
            [],
            out var diagnostics
        );

        await Assert.That(diagnostics.Select(d => d.Id)).Contains("TECS0008");
    }

    [Test]
    public async Task Spelling_out_the_default_layout_keeps_the_hash()
    {
        var implicitLayout = LayoutOf(
            "[Component] public partial struct Probe { public byte Flag; public long Value; }"
        );
        var spelledOut = LayoutOf(
            "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] [Component] public partial struct Probe { public byte Flag; public long Value; }"
        );

        await Assert.That(spelledOut).IsEqualTo(implicitLayout);
    }

    [Test]
    public async Task Spelling_out_the_default_capture_policy_keeps_the_hash()
    {
        var implicitPolicy = LayoutOf(
            "[Component] public partial struct Probe { public int Value; }"
        );
        var spelledOut = LayoutOf(
            "[Component] public partial struct Probe { [Capture(CapturePolicy.Copy)] public int Value; }"
        );

        await Assert.That(spelledOut).IsEqualTo(implicitPolicy);
    }

    [Test]
    public async Task A_referenced_struct_keys_alike_as_a_project_or_a_compiled_reference()
    {
        var library = GeneratorHarness.Compile(
            "Leashes",
            "namespace Lib; public struct Leash { public int Length; }",
            []
        );
        using var image = new MemoryStream();
        await Assert.That(library.Emit(image).Success).IsTrue();
        const string probe = "[Component] public partial struct Probe { public Lib.Leash Leash; }";

        var asProject = LayoutOf(probe, library.ToMetadataReference());
        var asCompiled = LayoutOf(probe, MetadataReference.CreateFromImage(image.ToArray()));

        await Assert.That(asCompiled).IsEqualTo(asProject);
    }
}
