using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Emit;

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
        return KeyOf(compilation);
    }

    static ulong KeyOf(Compilation compilation)
    {
        var module = compilation
            .SyntaxTrees.Select(t => t.ToString())
            .First(t => t.Contains("class EcsModule"));
        return ulong.Parse(
            Regex.Match(module, @"__EcsInfo\(\s*""App\.Probe"",\s*\d+,\s*(\d+)UL").Groups[1].Value
        );
    }

    static byte[] Image(Compilation compilation, EmitOptions? options = null)
    {
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image, options: options);
        if (!emitted.Success)
            throw new InvalidOperationException(string.Join("\n", emitted.Diagnostics));
        return image.ToArray();
    }

    sealed class Isolated(byte[] library) : AssemblyLoadContext
    {
        protected override Assembly? Load(AssemblyName name) =>
            name.Name == "Leashes" ? LoadFromStream(new MemoryStream(library)) : null;
    }

    sealed record Build(ulong Key, Func<byte[]> Write, Action<byte[]> Read);

    static Build WithLeash(string fields, string holder = "Lib.Leash")
    {
        var leashes = GeneratorHarness.Compile(
            "Leashes",
            "using System.Runtime.InteropServices; namespace Lib; [StructLayout(LayoutKind.Explicit)] public struct Leash { "
                + fields
                + " }",
            []
        );
        var library = Image(leashes);
        var reference = Image(
            leashes,
            new EmitOptions(metadataOnly: true, includePrivateMembers: false)
        );
        var app = GeneratorHarness.Compile(
            "Layout",
            Prelude
                + $"[Component] public partial struct Probe {{ public {holder} Leash; }}\n"
                + """
                public static class Images
                {
                    public static byte[] Write()
                    {
                        using var world = World.Create(Registry.Build(global::Layout.EcsModule.All));
                        var entity = world.Create();
                        world.Set(entity, new Probe());
                        using var stream = new System.IO.MemoryStream();
                        world.Capture([entity]).Write(stream);
                        return stream.ToArray();
                    }

                    public static void Read(byte[] image) =>
                        CaptureImage.Read(new System.IO.MemoryStream(image), Registry.Build(global::Layout.EcsModule.All));
                }
                """,
            [MetadataReference.CreateFromImage(reference)]
        );
        var methods = new Isolated(library)
            .LoadFromStream(new MemoryStream(Image(app)))
            .GetExportedTypes()
            .Single(t => t.Name == "Images")
            .GetMethods(BindingFlags.Public | BindingFlags.Static);
        return new(
            KeyOf(app),
            methods.Single(m => m.Name == "Write").CreateDelegate<Func<byte[]>>(),
            methods.Single(m => m.Name == "Read").CreateDelegate<Action<byte[]>>()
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
    public async Task A_buffer_handle_in_a_field_of_a_private_type_is_out_of_reach()
    {
        GeneratorHarness.Compile(
            "Layout",
            Prelude
                + "public struct Route { Stops stops; public int At; struct Stops { public BufferHandle<int> Handle; } } [Component] public partial struct Probe { public Route Route; }",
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

    [Test, Timeout(30_000)]
    public async Task A_type_naming_itself_in_many_fields_is_hashed(CancellationToken cancelled)
    {
        var fields = string.Join(
            " ",
            Enumerable.Range(0, 12).Select(i => $"public System.ArraySegment<Probe> F{i};")
        );

        var hashed = await Task.Run(
                () => LayoutOf($"[Component] public partial struct Probe {{ {fields} }}"),
                cancelled
            )
            .WaitAsync(cancelled);

        await Assert.That(hashed).IsNotEqualTo(0UL);
    }

    [Test]
    public async Task Naming_a_tuples_elements_keeps_the_hash()
    {
        var unnamed = LayoutOf(
            "[Component] public partial struct Probe { public (int, Entity) Slot; }"
        );
        var named = LayoutOf(
            "[Component] public partial struct Probe { public (int Kind, Entity Who) Slot; }"
        );

        await Assert.That(named).IsEqualTo(unnamed);
    }

    [Test]
    public async Task A_referenced_struct_keys_alike_as_a_project_or_a_compiled_reference()
    {
        var library = GeneratorHarness.Compile(
            "Leashes",
            "using System.Runtime.InteropServices; namespace Lib; [StructLayout(LayoutKind.Explicit)] public struct Leash { [FieldOffset(0)] public int Length; }",
            []
        );
        using var image = new MemoryStream();
        await Assert.That(library.Emit(image).Success).IsTrue();
        const string probe = "[Component] public partial struct Probe { public Lib.Leash Leash; }";

        var asProject = LayoutOf(probe, library.ToMetadataReference());
        var asCompiled = LayoutOf(probe, MetadataReference.CreateFromImage(image.ToArray()));

        await Assert.That(asCompiled).IsEqualTo(asProject);
    }

    [Test]
    public async Task A_private_field_named_like_a_reference_placeholder_is_measured()
    {
        var before = WithLeash("[FieldOffset(0)] int _dummy; [FieldOffset(4)] int slack;");
        var after = WithLeash("[FieldOffset(4)] int _dummy; [FieldOffset(4)] int slack;");
        var image = before.Write();

        await Assert.That(() => after.Read(image)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task A_field_only_the_reference_assembly_declares_is_skipped()
    {
        var guid = WithLeash("[FieldOffset(0)] System.Guid id;");

        await Assert.That(() => guid.Read(guid.Write())).ThrowsNothing();
    }

    [Test]
    public async Task A_referenced_struct_whose_explicit_offsets_moved_refuses_an_image_written_before()
    {
        var before = WithLeash("[FieldOffset(0)] int length; [FieldOffset(4)] float slack;");
        var after = WithLeash("[FieldOffset(4)] int length; [FieldOffset(0)] float slack;");
        var image = before.Write();
        before.Read(image);

        await Assert.That(after.Key).IsEqualTo(before.Key);
        await Assert.That(() => after.Read(image)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task A_buffer_element_whose_explicit_offsets_moved_refuses_an_image_written_before()
    {
        const string buffer = "BufferHandle<Lib.Leash>";
        var before = WithLeash(
            "[FieldOffset(0)] int length; [FieldOffset(4)] float slack;",
            buffer
        );
        var after = WithLeash("[FieldOffset(4)] int length; [FieldOffset(0)] float slack;", buffer);
        var image = before.Write();
        before.Read(image);

        await Assert.That(() => after.Read(image)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task An_entity_property_of_a_generic_struct_in_a_generic_component_reaches_its_instance()
    {
        var compilation = GeneratorHarness.Compile(
            "Layout",
            """
            using Tralys.Ecs;
            [assembly: ComponentInstance<App.Holder<int>>]
            namespace App;
            public struct Link<T> { public Entity Target { get; set; } public T Data; }
            [Component] public partial struct Holder<T> { public Link<T> Link; }
            """,
            [],
            out var diagnostics
        );
        var module = compilation
            .SyntaxTrees.Select(t => t.ToString())
            .First(t => t.Contains("class EcsModule"));

        await Assert.That(diagnostics.Select(d => d.Id)).DoesNotContain("TECS0008");
        await Assert
            .That(
                compilation
                    .GetDiagnostics()
                    .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            )
            .IsEmpty();
        await Assert.That(module).Contains("<Target>k__BackingField");
    }

    [Test]
    public async Task A_private_entity_field_of_a_generic_component_reaches_its_instance()
    {
        var compilation = GeneratorHarness.Compile(
            "Layout",
            """
            using Tralys.Ecs;
            [assembly: ComponentInstance<App.Sent<int>>]
            namespace App;
            [Component] public partial struct Sent<T> { Entity target; public T Payload; }
            """,
            [],
            out var diagnostics
        );
        var module = compilation
            .SyntaxTrees.Select(t => t.ToString())
            .First(t => t.Contains("class EcsModule"));

        await Assert.That(diagnostics.Select(d => d.Id)).DoesNotContain("TECS0008");
        await Assert
            .That(
                compilation
                    .GetDiagnostics()
                    .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            )
            .IsEmpty();
        await Assert.That(module).Contains("Name = \"target\"");
    }
}
