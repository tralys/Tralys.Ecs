using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Tralys.Ecs.Generators.Analyzers;

namespace Tralys.Ecs.Generators.Tests;

public sealed class DeclarationTests
{
    [Test]
    public async Task An_enableable_sparse_tag_is_an_error()
    {
        var diagnostics = await Analyze(
            "namespace App; [Tralys.Ecs.Tag, Tralys.Ecs.Enableable, Tralys.Ecs.Storage(Tralys.Ecs.StorageKind.Sparse)] public partial struct Stunned;"
        );

        await Assert.That(diagnostics).Contains("TECS0042");
    }

    [Test]
    public async Task A_row_key_outside_a_rows_type_is_an_error()
    {
        var diagnostics = await Analyze(
            "namespace App; [Tralys.Ecs.Component] public partial struct Slot { [Tralys.Ecs.RowKey] public int Kind; }"
        );

        await Assert.That(diagnostics).Contains("TECS0042");
    }

    [Test]
    public async Task A_file_local_component_is_an_error()
    {
        GeneratorHarness.Compile(
            "Declarations",
            "namespace App; [Tralys.Ecs.Component] file partial struct Speed { public float Value; }",
            [],
            out var diagnostics
        );

        await Assert.That(diagnostics.Select(d => d.Id)).Contains("TECS0042");
    }

    [Test]
    public async Task Nested_types_whose_accessor_classes_share_a_name_are_both_errors()
    {
        GeneratorHarness.Compile(
            "Declarations",
            """
            namespace App;
            public partial class A { [Tralys.Ecs.Component, Tralys.Ecs.UniqueIndex(nameof(Id))] public partial struct B_C { public int Id; } }
            public partial class A_B { [Tralys.Ecs.Component, Tralys.Ecs.UniqueIndex(nameof(Id))] public partial struct C { public int Id; } }
            public partial class A_D { [Tralys.Ecs.Component, Tralys.Ecs.UniqueIndex(nameof(Key))] public partial struct C { public int Key; } }
            """,
            [],
            out var diagnostics
        );

        await Assert
            .That(diagnostics.Where(d => d.Id == "TECS0042").Select(d => d.GetMessage()))
            .IsEquivalentTo([
                "'App.A.B_C' generates the accessor class 'A_B_CIndexes', as 'App.A_B.C' does; rename one of them",
                "'App.A_B.C' generates the accessor class 'A_B_CIndexes', as 'App.A.B_C' does; rename one of them",
            ]);
    }

    [Test]
    public async Task An_ordered_tuple_key_holding_an_incomparable_item_is_an_error()
    {
        GeneratorHarness.Compile(
            "Declarations",
            """
            namespace App;
            [Tralys.Ecs.Component, Tralys.Ecs.OrderedIndex(KeyFrom = nameof(DueOf))]
            public partial struct Due
            {
                public double At;
                public Tralys.Ecs.Entity By;
                static (double, Tralys.Ecs.Entity) DueOf(in Due due) => (due.At, due.By);
            }
            """,
            [],
            out var diagnostics
        );

        await Assert.That(diagnostics.Select(d => d.Id)).Contains("TECS0006");
    }

    [Test]
    public async Task Tracked_is_an_error_only_on_a_type_with_nothing_to_stamp()
    {
        var diagnostics = await Analyze(
            """
            namespace App;
            [Tralys.Ecs.Relation, Tralys.Ecs.Tracked] public partial struct Follows;
            [Tralys.Ecs.Tag, Tralys.Ecs.Tracked] public partial struct Plain;
            [Tralys.Ecs.Tag, Tralys.Ecs.Enableable, Tralys.Ecs.Tracked] public partial struct Stunned;
            [Tralys.Ecs.Component, Tralys.Ecs.Tracked] public partial struct Health { public int Value; }
            """
        );

        await Assert.That(diagnostics.Count(id => id == "TECS0042")).IsEqualTo(2);
    }

    [Test]
    public async Task Entities_inside_a_buffer_of_another_element_type_are_an_error()
    {
        GeneratorHarness.Compile(
            "Declarations",
            """
            namespace App;
            public struct Pair { public Tralys.Ecs.Entity Target; public int Weight; }
            public struct Inner { public Tralys.Ecs.BufferHandle<Pair> Pairs; }
            [Tralys.Ecs.Component] public partial struct Threat { public Inner Inner; }
            """,
            [],
            out var diagnostics
        );

        await Assert.That(diagnostics.Select(d => d.Id)).Contains("TECS0005");
    }

    [Test]
    public async Task Entities_in_a_managed_collection_inside_a_struct_field_are_an_error()
    {
        var diagnostics = await Analyze(
            """
            namespace App;
            public struct Inner { public System.Collections.Generic.List<Tralys.Ecs.Entity> Targets; }
            [Tralys.Ecs.Component] public partial struct Threat { public Inner Inner; }
            """
        );

        await Assert.That(diagnostics).Contains("TECS0005");
    }

    [Test]
    public async Task Entities_in_a_class_field_are_an_error_but_a_world_handle_is_not()
    {
        GeneratorHarness.Compile(
            // The runtime grants this name its internals, so the world's own entity fields are in view.
            "Tralys.Ecs.Tests",
            """
            namespace App;
            public class Crew { public Tralys.Ecs.Entity Leader; }
            public sealed class Squad : Crew { public Squad Next; }
            [Tralys.Ecs.Component] public partial struct Unit { public Squad Squad; }
            [Tralys.Ecs.Component] public partial struct Portal { public Tralys.Ecs.World Target; }
            """,
            [],
            out var diagnostics
        );

        await Assert
            .That(diagnostics.Where(d => d.Id == "TECS0005").Select(d => d.GetMessage()))
            .IsEquivalentTo([
                "Field 'App.Unit.Squad' of 'App.Unit' holds entities in 'App.Squad', where entity-reference offsets cannot reach them; keep them in a BufferHandle<Entity> or a relation",
            ]);
    }

    static async Task<IEnumerable<string>> Analyze(string source) =>
        (
            await GeneratorHarness.Diagnose(
                "Declarations",
                source,
                [],
                new ComponentShapeAnalyzer()
            )
        ).Ids;

    [Test]
    public async Task PropagateChanges_on_a_rows_or_relation_type_is_an_error()
    {
        var diagnostics = await Analyze(
            """
            namespace App;
            [Tralys.Ecs.Rows, Tralys.Ecs.PropagateChanges(ToAncestors = true)] public partial struct Slot { [Tralys.Ecs.RowKey] public int Kind; }
            [Tralys.Ecs.Relation, Tralys.Ecs.PropagateChanges(ToAncestors = true)] public partial struct Follows;
            [Tralys.Ecs.Component, Tralys.Ecs.PropagateChanges(ToAncestors = true)] public partial struct Health { public int Value; }
            """
        );

        await Assert.That(diagnostics.Count(id => id == "TECS0042")).IsEqualTo(2);
    }

    [Test]
    public async Task A_component_option_on_a_type_that_ignores_it_is_an_error()
    {
        var diagnostics = await Analyze(
            """
            namespace App;
            [Tralys.Ecs.Relation, Tralys.Ecs.Enableable] public partial struct Follows;
            [Tralys.Ecs.Rows, Tralys.Ecs.Storage(Tralys.Ecs.StorageKind.Sparse)] public partial struct Slot { [Tralys.Ecs.RowKey] public int Kind; }
            [Tralys.Ecs.Tag, Tralys.Ecs.ReplaceOnly] public partial struct Marked;
            [Tralys.Ecs.Component, Tralys.Ecs.ReplaceOnly, Tralys.Ecs.Singleton] public partial struct Health { public int Value; }
            """
        );

        await Assert.That(diagnostics.Count(id => id == "TECS0042")).IsEqualTo(3);
    }

    [Test]
    public async Task Nested_types_whose_index_accessors_share_a_name_are_both_errors()
    {
        GeneratorHarness.Compile(
            "Declarations",
            """
            namespace App;
            public partial class Red { [Tralys.Ecs.Component, Tralys.Ecs.UniqueIndex(nameof(Id))] public partial struct Team { public int Id; } }
            public partial class Blue { [Tralys.Ecs.Component, Tralys.Ecs.UniqueIndex(nameof(Id))] public partial struct Team { public int Id; } }
            """,
            [],
            out var diagnostics
        );

        await Assert.That(diagnostics.Count(d => d.Id == "TECS0042")).IsEqualTo(2);
    }

    [Test]
    public async Task A_bundle_holding_one_type_twice_is_an_error()
    {
        GeneratorHarness.Compile(
            "Declarations",
            """
            namespace App;
            [Tralys.Ecs.Component] public partial struct Line { public int Page; }
            [Tralys.Ecs.Bundle] public partial struct Talk { public Line Opening; public Line Reply; }
            """,
            [],
            out var diagnostics
        );

        await Assert.That(diagnostics.Select(d => d.Id)).Contains("TECS0042");
    }

    [Test]
    public async Task A_tag_with_an_instance_field_is_an_error()
    {
        GeneratorHarness.Compile(
            "Declarations",
            "namespace App; [Tralys.Ecs.Tag] public partial struct Team { public int Id; }",
            [],
            out var diagnostics
        );

        await Assert.That(diagnostics.Select(d => d.Id)).Contains("TECS0042");
    }

    [Test]
    public async Task A_static_lookup_on_a_system_is_an_error_and_an_instance_one_is_not()
    {
        GeneratorHarness.Compile(
            "Declarations",
            """
            namespace App;
            using Tralys.Ecs;
            [Component] public partial struct Hp { public int Value; }
            [System] public sealed partial class Shared : SystemBase
            {
                static Lookup<Hp> shared = default;
                protected override void OnRun(in RunContext context) { }
            }
            [System] public sealed partial class Owned : SystemBase
            {
                Lookup<Hp> owned;
                protected override void OnRun(in RunContext context) { }
            }
            """,
            [],
            out var diagnostics
        );
        var refused = diagnostics
            .Where(d => d.Id == "TECS0042")
            .Select(d => d.GetMessage())
            .ToList();

        await Assert.That(refused.Count).IsEqualTo(1);
        await Assert.That(refused[0]).Contains("'shared'");
    }

    [Test]
    public async Task A_lookup_auto_property_binds_through_its_setter_and_a_get_only_one_is_readonly()
    {
        var bound = GeneratorHarness.Compile(
            "Declarations",
            """
            namespace App;
            using Tralys.Ecs;
            [Component] public partial struct Hp { public int Value; }
            [System] public sealed partial class Healer : SystemBase
            {
                Lookup<Hp> Healths { get; set; }
                protected override void OnRun(in RunContext context) { }
            }
            public sealed partial class Medic
            {
                RefLookup<Hp> Wounds { get; set; }
                [Query] void Heal(ref Hp hp) { }
            }
            """,
            []
        );
        GeneratorHarness.Compile(
            "Declarations",
            """
            namespace App;
            using Tralys.Ecs;
            [Component] public partial struct Hp { public int Value; }
            [System] public sealed partial class Healer : SystemBase
            {
                Lookup<Hp> Healths { get; }
                protected override void OnRun(in RunContext context) { }
            }
            """,
            [],
            out var diagnostics
        );
        var generated = string.Concat(bound.SyntaxTrees.Skip(1).Select(t => t.ToString()));
        var refused = diagnostics
            .Where(d => d.Id == "TECS0023")
            .Select(d => d.GetMessage())
            .ToList();

        GeneratorHarness.Compiles(bound);
        await Assert.That(generated).Contains("this.Healths = new(");
        await Assert.That(generated).Contains("this.Wounds = new(");
        await Assert.That(refused.Count).IsEqualTo(1);
        await Assert.That(refused[0]).Contains("'Healths'");
    }

    [Test]
    public async Task A_category_bit_outside_0_to_63_is_an_error()
    {
        var diagnostics = await Analyze(
            """
            namespace App;
            [Tralys.Ecs.ComponentCategory(Bit = 64), System.AttributeUsage(System.AttributeTargets.Struct)]
            public sealed class SavedAttribute : System.Attribute;
            """
        );

        await Assert.That(diagnostics).Contains("TECS0042");
    }

    [Test]
    public async Task A_row_key_of_a_type_the_module_cannot_see_is_an_error()
    {
        GeneratorHarness.Compile(
            "Declarations",
            """
            namespace App;
            [Tralys.Ecs.Rows] public partial struct Item { enum Slot { Head } [Tralys.Ecs.RowKey] Slot slot; }
            """,
            [],
            out var diagnostics
        );

        await Assert.That(diagnostics.Select(d => d.Id)).Contains("TECS0042");
    }

    [Test]
    public async Task A_second_or_a_static_row_key_is_an_error()
    {
        GeneratorHarness.Compile(
            "Declarations",
            """
            namespace App;
            [Tralys.Ecs.Rows] public partial struct Pair { [Tralys.Ecs.RowKey] public int First; [Tralys.Ecs.RowKey] public int Second; }
            [Tralys.Ecs.Rows] public partial struct Shared { [Tralys.Ecs.RowKey] public static int Key; public int Value; }
            """,
            [],
            out var diagnostics
        );

        await Assert.That(diagnostics.Count(d => d.Id == "TECS0042")).IsEqualTo(2);
    }

    [Test]
    public async Task A_closed_presence_mask_instance_with_a_float_key_is_an_error()
    {
        GeneratorHarness.Compile(
            "Declarations",
            """
            [assembly: Tralys.Ecs.ComponentInstance<App.Slots<float>>]
            namespace App;
            [Tralys.Ecs.Rows(PresenceMask = true)] public partial struct Slots<T> where T : struct { [Tralys.Ecs.RowKey] public T Key; }
            """,
            [],
            out var diagnostics
        );

        await Assert.That(diagnostics.Select(d => d.Id)).Contains("TECS0040");
    }

    [Test]
    public async Task An_instance_of_a_definition_whose_info_another_generator_shaped_is_an_error()
    {
        var library = GeneratorHarness.Compile(
            "Lib",
            """
            namespace Lib;
            [Tralys.Ecs.Component] public struct Box<T>
            {
                public T Value;
                public static Tralys.Ecs.Generated.ComponentInfo __EcsInfo(string name, int schemaVersion, ulong layoutHash) => null!;
            }
            """,
            []
        );
        GeneratorHarness.Compile(
            "Declarations",
            "[assembly: Tralys.Ecs.ComponentInstance<Lib.Box<int>>]",
            [library.ToMetadataReference()],
            out var diagnostics
        );

        await Assert.That(diagnostics.Select(d => d.Id)).Contains("TECS0057");
    }

    [Test]
    public async Task An_instance_takes_its_definitions_schema_version_unless_it_sets_one()
    {
        var compilation = GeneratorHarness.Compile(
            "Declarations",
            """
            [assembly: Tralys.Ecs.ComponentInstance<App.Sent<int>>]
            [assembly: Tralys.Ecs.ComponentInstance<App.Sent<long>>(SchemaVersion = 1)]
            namespace App;
            [Tralys.Ecs.Component(SchemaVersion = 2)] public partial struct Sent<T> { public T Payload; }
            """,
            []
        );
        var module = compilation
            .SyntaxTrees.Select(t => t.ToString())
            .First(t => t.Contains("class EcsModule"));

        await Assert
            .That(
                Regex
                    .Matches(module, @"""App\.Sent<(\w+)>"",\s*(\d+),")
                    .Select(m => m.Groups[1].Value + "=" + m.Groups[2].Value)
            )
            .IsEquivalentTo(["int=2", "long=1"]);
    }

    [Test]
    public async Task Only_a_marker_interface_written_on_a_declared_type_is_an_error()
    {
        var (_, diagnostics) = await GeneratorHarness.Diagnose(
            "Declarations",
            """
            namespace App;
            public interface IStat : Tralys.Ecs.IComponent;
            [Tralys.Ecs.Component, Tralys.Ecs.Tracked] public partial struct Health { public int Value; }
            [Tralys.Ecs.Component] public partial struct Mana : Tralys.Ecs.ITracked { public int Value; }
            """,
            [],
            new ComponentShapeAnalyzer()
        );

        await Assert
            .That(
                diagnostics
                    .Where(d => d.Id == "TECS0004")
                    .Select(d =>
                        d.Location.SourceTree?.GetText().ToString(d.Location.SourceSpan) ?? ""
                    )
            )
            .IsEquivalentTo(["Tralys.Ecs.ITracked"]);
    }

    [Test]
    public async Task A_static_auto_property_beside_an_entity_field_compiles()
    {
        var errors = Errors(
            "Declarations",
            """
            namespace App;
            [Tralys.Ecs.Component] public partial struct Link { public Tralys.Ecs.Entity Target; public static Link None { get; } = default; }
            """
        );

        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task A_bundle_field_named_writer_compiles()
    {
        var errors = Errors(
            "Declarations",
            """
            namespace App;
            [Tralys.Ecs.Component] public partial struct Speed { public float Value; }
            [Tralys.Ecs.Bundle] public partial struct Launch { public Speed writer; }
            """
        );

        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task Types_methods_namespaces_and_an_assembly_named_by_keywords_compile()
    {
        var errors = Errors(
            "App.base",
            """
            namespace App.@event;
            public partial class @class
            {
                [Tralys.Ecs.Component, Tralys.Ecs.UniqueIndex(nameof(Id))] public partial struct @struct { public int Id; }
            }
            [Tralys.Ecs.Rows] public partial struct @base { [Tralys.Ecs.RowKey] public int Slot; }
            [Tralys.Ecs.Tag] public partial struct @readonly;
            [Tralys.Ecs.Bundle] public partial struct @fixed { public @readonly Flag; }
            [Tralys.Ecs.View, Tralys.Ecs.Part<@class.@struct>] public readonly partial struct @checked;
            public static partial class @static
            {
                [Tralys.Ecs.Query] static void Touch(in @class.@struct value) { }
                [Tralys.Ecs.Collect(Act = nameof(@do))] static bool @lock(in @class.@struct value) => true;
                static void @do(Tralys.Ecs.Entity entity) { }
            }
            """
        );

        await Assert.That(errors).IsEmpty();
    }

    static List<string> Errors(string assembly, string source)
    {
        var compilation = GeneratorHarness.Compile(assembly, source, [], out var generated);
        return
        [
            .. generated
                .Concat(compilation.GetDiagnostics())
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => d.ToString()),
        ];
    }
}
