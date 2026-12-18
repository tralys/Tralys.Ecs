using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Tralys.Ecs.Generators.Analyzers;

namespace Tralys.Ecs.Generators.Tests;

public sealed class WorldReachTests
{
    const string Prelude = """
        using Tralys.Ecs;
        namespace App;
        [Component] public partial struct Score { public int Value; }
        [Tag] public partial struct Marked;

        """;

    [Test]
    public async Task A_call_through_an_unsealed_class_or_record_with_nothing_written_to_override_is_not_a_move()
    {
        var library = await Reference(
            "WoundLib",
            """
            namespace Lib;
            public record Wound(int Amount) { public Tralys.Ecs.Entity Source; }
            """,
            new EmitOptions()
        );

        var stale = await Stale(
            """
            public class Record { public string Name = ""; public void Touch() => Name += "."; }
            public sealed class Archive(Record record) { public void Save() => record.Touch(); }
            public record Damage(int Amount);
            public record Blow(int Amount) { public virtual int Land() => Amount; }

            public static class Uses
            {
                static int Deal(Damage damage, Lib.Wound wound) => damage.Amount + wound.Amount;

                static int Strike(Blow blow) => blow.Amount;

                public static int Archived(World world, Entity entity, Archive archive)
                {
                    ref readonly var archived = ref world.Get<Score>(entity);
                    archive.Save();
                    return archived.Value;
                }

                public static int Damaged(World world, Entity entity)
                {
                    ref readonly var damaged = ref world.Get<Score>(entity);
                    var dealt = Deal(new Damage(3), new Lib.Wound(2));
                    return damaged.Value + dealt;
                }

                public static int Struck(World world, Entity entity)
                {
                    ref readonly var struck = ref world.Get<Score>(entity);
                    var dealt = Strike(new Blow(3));
                    return struck.Value + dealt;
                }
            }
            """,
            library
        );

        await Assert.That(stale).IsEquivalentTo(["struck"]);
    }

    [Test]
    public async Task An_auto_property_setter_from_a_reference_assembly_is_not_a_move_and_a_written_one_is()
    {
        var library = await Reference(
            "LedgerLib",
            """
            using Tralys.Ecs;
            namespace Lib;
            public sealed class Ledger
            {
                public World? World;
                public int Count { get; set; }
                public int Total { get => Count; set => World!.Create(); }
            }
            """,
            new EmitOptions(metadataOnly: true, includePrivateMembers: false)
        );

        var stale = await Stale(
            """
            public static class Uses
            {
                public static int Counted(World world, Entity entity, Lib.Ledger ledger)
                {
                    ref readonly var counted = ref world.Get<Score>(entity);
                    ledger.Count = 1;
                    return counted.Value;
                }

                public static int Totalled(World world, Entity entity, Lib.Ledger ledger)
                {
                    ref readonly var totalled = ref world.Get<Score>(entity);
                    ledger.Total = 1;
                    return totalled.Value;
                }
            }
            """,
            library
        );

        await Assert.That(stale).IsEquivalentTo(["totalled"]);
    }

    [Test]
    public async Task A_program_class_sees_the_private_state_of_its_referenced_base_as_that_base_does()
    {
        var library = await Reference(
            "StationLib",
            """
            using Tralys.Ecs;
            namespace Lib;
            public class Station { World? world; public void Bind(World bound) => world = bound; }
            public class Slot<T> { T? value; public void Fill(T filled) => value = filled; }
            """,
            new EmitOptions()
        );

        var stale = await Stale(
            """
            public sealed class Depot : Lib.Station { public void Ship() { } }
            public sealed class Bay : Lib.Slot<World> { public void Clear() { } }

            public static class Uses
            {
                public static int Shipped(World world, Entity entity, Depot depot)
                {
                    ref readonly var shipped = ref world.Get<Score>(entity);
                    depot.Ship();
                    return shipped.Value;
                }

                public static int Cleared(World world, Entity entity, Bay bay)
                {
                    ref readonly var cleared = ref world.Get<Score>(entity);
                    bay.Clear();
                    return cleared.Value;
                }
            }
            """,
            library
        );

        await Assert.That(stale).IsEquivalentTo(["shipped", "cleared"]);
    }

    [Test]
    public async Task A_walk_only_borrow_handed_in_and_a_ref_taken_from_it_are_never_stale()
    {
        var stale = await Stale(
            """
            public static class Uses
            {
                public static void Written(
                    World world,
                    Entity entity,
                    OptionalRef<Score> stored,
                    TrackedSpan<Score> column,
                    ColumnEdit<Score> row,
                    SparseTerm<Score> sparse,
                    SparseEdit<Score> entry
                )
                {
                    ref readonly var held = ref world.Get<Score>(entity);
                    ref var taken = ref stored.Value;
                    ref readonly var first = ref column[0];
                    ref var edited = ref row.Value;
                    var found = sparse.Find(entity);
                    world.Add<Marked>(entity);
                    stored.Value.Value = held.Value;
                    taken.Value = column[1].Value + first.Value + found.Value.Value;
                    edited.Value = row.Value.Value + entry.Value.Value;
                }
            }
            """
        );

        await Assert.That(stale).IsEquivalentTo(["held"]);
    }

    [Test]
    public async Task A_borrow_named_only_by_its_using_declaration_is_stale_at_its_dispose()
    {
        var stale = await Stale(
            """
            public static class Uses
            {
                public static void Touch(World world, Entity entity)
                {
                    using var edit = world.Edit<Score>(entity);
                    world.Add<Marked>(entity);
                }
            }
            """
        );

        await Assert.That(stale).IsEquivalentTo(["edit"]);
    }

    [Test]
    public async Task A_local_function_reaching_a_world_through_other_local_functions_is_a_move_named_by_its_path()
    {
        var (_, diagnostics) = await GeneratorHarness.Diagnose(
            "Reach",
            Prelude
                + """
                public static class Uses
                {
                    public static int Nested(World world, Entity entity, Entity other)
                    {
                        ref readonly var nested = ref world.Get<Score>(entity);
                        Outer();
                        return nested.Value;

                        void Outer() => Middle();
                        void Middle() => Inner();
                        void Inner() => world.Remove<Score>(other);
                    }
                }
                """,
            [],
            new RefAcrossStructuralCallAnalyzer()
        );

        await Assert
            .That(diagnostics.Select(d => d.GetMessage()))
            .HasSingleItem()
            .And.Contains(message =>
                message.StartsWith("'nested'", StringComparison.Ordinal)
                && message.Contains("through Middle → Inner → world", StringComparison.Ordinal)
            );
    }

    [Test]
    public async Task A_world_handed_on_as_an_object_is_a_move()
    {
        var stale = await Stale(
            """
            public static class Uses
            {
                static void Kill(object context, Entity entity) => ((World)context).Remove<Score>(entity);

                public static int Boxed(World world, Entity entity, Entity other)
                {
                    ref readonly var boxed = ref world.Get<Score>(entity);
                    Kill(world, other);
                    return boxed.Value;
                }
            }
            """
        );

        await Assert.That(stale).IsEquivalentTo(["boxed"]);
    }

    [Test]
    public async Task Hand_written_code_naming_the_generated_plumbing_is_an_error_once_per_use_and_generated_code_or_a_doc_comment_is_not()
    {
        var (_, diagnostics) = await GeneratorHarness.Diagnose(
            "Plumbed",
            Prelude
                + """
                public sealed partial class Scores
                {
                    [Query]
                    internal static void Bump(ref Score score, OptionalRef<Score> other) => score.Value++;

                    /// <summary>Made as <see cref="Tralys.Ecs.Generated.Plumbing"/> would.</summary>
                    public static OptionalRef<Score> Forged(ref Score score) =>
                        Tralys.Ecs.Generated.Plumbing.OptionalRef(ref score);
                }
                """,
            [],
            new GeneratedNamespaceAnalyzer()
        );

        await Assert.That(diagnostics.Select(d => d.Id)).IsEquivalentTo(["TECS0058"]);
    }

    [Test]
    public async Task Hand_written_code_naming_the_plumbing_by_another_spelling_is_an_error()
    {
        var compilation = GeneratorHarness
            .Compile(
                "Spelled",
                """
                using Tralys.Ecs;
                using static Tralys.Ecs.Generated.Plumbing;
                using SealAttribute = Tralys.Ecs.Generated.MustDisposeAttribute;
                namespace App;
                using Gate = Tralys.Ecs.Generated.Plumbing;
                [Component] public partial struct Score { public int Value; }

                [Seal("it leaks")]
                public sealed class Sealed { }

                [Tralys.Ecs.Generated.MustDispose(consequence: "it leaks")]
                public sealed class Named { }

                public static class Uses
                {
                    public static OptionalRef<Score> Imported(ref Score score) => OptionalRef(ref score);

                    public static OptionalRef<Score> Aliased(ref Score score) => Gate.OptionalRef(ref score);

                    public static OptionalRef<Score> Global(ref Score score) => Pipe.OptionalRef(ref score);
                }
                """,
                []
            )
            .AddSyntaxTrees(
                CSharpSyntaxTree.ParseText("global using Pipe = Tralys.Ecs.Generated.Plumbing;")
            );
        GeneratorHarness.Compiles(compilation);

        var diagnostics = await compilation
            .WithAnalyzers([new GeneratedNamespaceAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();

        await Assert
            .That(
                diagnostics.Select(d =>
                    d.Id + " " + d.Location.SourceTree?.GetText().ToString(d.Location.SourceSpan)
                )
            )
            .IsEquivalentTo([
                "TECS0058 Seal",
                "TECS0058 MustDispose",
                "TECS0058 consequence",
                "TECS0058 OptionalRef",
                "TECS0058 Gate",
                "TECS0058 Pipe",
            ]);
    }

    static async Task<MetadataReference> Reference(string name, string source, EmitOptions options)
    {
        var library = GeneratorHarness.Compile(name, source, []);
        GeneratorHarness.Compiles(library);
        using var image = new MemoryStream();
        await Assert.That(library.Emit(image, options: options).Success).IsTrue();
        return MetadataReference.CreateFromImage(image.ToArray());
    }

    static async Task<string[]> Stale(string source, params MetadataReference[] references)
    {
        var (_, diagnostics) = await GeneratorHarness.Diagnose(
            "Reach",
            Prelude + source,
            references,
            new RefAcrossStructuralCallAnalyzer()
        );
        return [.. diagnostics.Select(d => d.GetMessage().Split('\'')[1])];
    }
}
