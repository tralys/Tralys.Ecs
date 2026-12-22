using Microsoft.CodeAnalysis;
using Tralys.Ecs.Generators.Analyzers;

namespace Tralys.Ecs.Generators.Tests;

public sealed class QueryBodyTests
{
    [Test]
    public async Task A_parallel_query_writing_what_it_reads_from_a_parent_is_an_error()
    {
        GeneratorHarness.Compile(
            "ParallelParentWrite",
            """
            using Tralys.Ecs;
            namespace App;
            [Component] public partial struct Heat { public int Value; }
            public sealed partial class Spread
            {
                [Query(Parallel = true)]
                static void Warm(Parent<Heat> parent, ref Heat heat) => heat.Value += parent.HasValue ? 1 : 0;
            }
            """,
            [],
            out var diagnostics
        );

        await Assert.That(diagnostics.Select(d => d.Id)).Contains("TECS0020");
    }

    [Test]
    public async Task A_parallel_body_cannot_take_the_world_or_a_world_entity_but_reads_through_a_reader()
    {
        GeneratorHarness.Compile(
            "ParallelWorld",
            """
            using Tralys.Ecs;
            namespace App;
            [Component] public partial struct Score { public int Value; }
            public sealed partial class Scans
            {
                [Query(Parallel = true)]
                static void ByWorld(in Score score, World world) { }

                [Query(Parallel = true)]
                static void ByEntity(in Score score, [Arg] WorldEntity owner) { }

                [Query(Parallel = true)]
                static void ByReader(Entity entity, in Score score, WorldReader reader) => _ = reader.Has<Score>(entity);

                [Query]
                static void Serially(in Score score, World world) { }
            }
            """,
            [],
            out var diagnostics
        );

        await Assert
            .That(diagnostics.Select(d => (d.Id, d.GetMessage().Split('\'')[1])))
            .IsEquivalentTo([("TECS0015", "world"), ("TECS0015", "owner")]);
    }

    [Test]
    public async Task A_commands_parameter_on_a_serial_body_is_an_error()
    {
        GeneratorHarness.Compile(
            "SerialCommands",
            """
            using Tralys.Ecs;
            namespace App;
            [Component] public partial struct Score { public int Value; }
            public sealed partial class Spawns
            {
                [Query]
                static void Spawn(in Score score, Commands commands) { }
            }
            """,
            [],
            out var diagnostics
        );

        await Assert.That(diagnostics.Select(d => d.Id)).IsEquivalentTo(["TECS0015"]);
    }

    [Test]
    public async Task A_parallel_body_may_take_two_readers()
    {
        var diagnosed = await GeneratorHarness.Diagnose(
            "TwoReaders",
            """
            using Tralys.Ecs;
            namespace App;
            [Component] public partial struct Score { public int Value; }
            public sealed partial class Scans
            {
                [Query(Parallel = true)]
                static void Compare(in Score score, WorldReader mine, WorldReader theirs) { }

                static void Scan(World world) => RunCompare(world);
            }
            """,
            []
        );

        await Assert.That(diagnosed.Ids).IsEmpty();
    }

    [Test]
    public async Task A_nullable_arg_takes_null_at_the_call()
    {
        var (compilation, _) = await GeneratorHarness.Diagnose(
            "NullableArg",
            """
            #nullable enable
            using System.Collections.Generic;
            using Tralys.Ecs;
            namespace App;
            [Component] public partial struct Score { public int Value; }
            public sealed partial class Scans
            {
                [Query]
                static void Note(Entity entity, in Score score, [Arg] List<Entity>? seen) => seen?.Add(entity);

                static void Skip(World world) => RunNote(world, null);
            }
            """,
            []
        );

        await Assert.That(compilation.GetDiagnostics().Select(d => d.Id)).DoesNotContain("CS8625");
    }

    [Test]
    public async Task An_arg_keeps_its_default_and_params_at_the_call()
    {
        var diagnosed = await GeneratorHarness.Diagnose(
            "ArgDefaults",
            """
            using System;
            using Tralys.Ecs;
            namespace App;
            public enum Pace { Slow = -1, Fast = 1 }
            [Component] public partial struct Score { public int Value; }
            public sealed partial class Scans
            {
                [Query]
                static void Scale(ref Score score, [Arg] Score floor = default, [Arg] float factor = 1.5f, [Arg] Pace pace = Pace.Slow, [Arg] params ReadOnlySpan<int> bonus) { }

                static void Run(World world, Entity entity)
                {
                    RunScale(world);
                    RunScaleFor(world, entity);
                    RunScale(world, new Score(), 2f, Pace.Fast, 1, 2);
                }
            }
            """,
            []
        );

        await Assert.That(diagnosed.Ids).IsEmpty();
    }

    [Test]
    public async Task A_ref_parameter_is_never_written_only_when_its_body_would_compile_with_in()
    {
        var (_, diagnostics) = await GeneratorHarness.Diagnose(
            "RefWrites",
            """
            using System;
            using System.Runtime.CompilerServices;
            using Tralys.Ecs;
            namespace App;
            [InlineArray(4)] public struct Four { int first; }
            public struct Slots
            {
                int first;
                public int this[int i] { readonly get => first; set => first = value; }
            }
            [Component] public partial struct Stats { public Slots Slots; public Four Four; public int[] Shared; }
            public static partial class Writes
            {
                [Query] static void Indexer(ref Stats s) => s.Slots[0] = 1;
                [Query] static void Compound(ref Stats s) => s.Slots[0]++;
                [Query] static void Deconstructed(ref Stats s) => (s.Slots[0], _) = (1, 2);
                [Query] static void Iterated(ref Stats s) { foreach (ref var x in s.Four) x = 1; }
                [Query] static void Spanned(ref Stats s) { Span<int> all = s.Four; all[0] = 1; }
                [Query] static void Cleared(ref Stats s) => s.Four[1..].Clear();
                [Query] static void Sliced(ref Stats s) => s.Four[1..][0] = 1;
            }
            public static partial class Reads
            {
                static int total;
                static void Sum(ReadOnlySpan<int> all) { }
                [Query] static void Indexer(ref Stats s) => total += s.Slots[0];
                [Query] static void Iterated(ref Stats s) { foreach (var x in s.Four) total += x; }
                [Query] static void Spanned(ref Stats s) => Sum(s.Four);
                [Query] static void Sliced(ref Stats s) => total += s.Four[1..][0] + s.Four[1..].Length;
                [Query] static void Elsewhere(ref Stats s) => s.Shared[0] = 1;
                [Query] static void Copied(ref Stats s) { var copy = s; copy.Slots[0] = 1; }
            }
            """,
            [],
            new QueryBodyAnalyzer()
        );

        await Assert
            .That(diagnostics.Select(d => d.GetMessage().Split('\'')[3]))
            .IsEquivalentTo(["Indexer", "Iterated", "Spanned", "Sliced", "Elsewhere", "Copied"]);
    }

    [Test]
    public async Task A_pointer_a_dynamic_and_a_caller_info_arg_reach_the_body_through_every_run()
    {
        var (compilation, _) = await GeneratorHarness.Diagnose(
            "ArgKinds",
            """
            using System.Runtime.CompilerServices;
            using Tralys.Ecs;
            namespace App;
            [Component] public partial struct Score { public int Value; }
            public static partial class Scans
            {
                [Query]
                static unsafe void Fill(ref Score score, [Arg] int* total) => score.Value = *total;

                [Query]
                static void Mark(Optional<Score> score, in Score value, [Arg] dynamic by) { }

                [Query]
                static void Log(in Score score, [Arg, CallerMemberName] string by = "", [Arg, CallerLineNumber] int line = 0) { }
            }
            """,
            []
        );
        var kept = compilation
            .GetSymbolsWithName(
                name => name.StartsWith("RunLog", StringComparison.Ordinal),
                SymbolFilter.Member
            )
            .OfType<IMethodSymbol>()
            .Select(run => run.Parameters.Sum(p => p.GetAttributes().Length))
            .Distinct();

        await Assert.That(kept).IsEquivalentTo([2]);
    }

    [Test]
    public async Task An_arg_declared_without_nullable_annotations_takes_null_at_the_call()
    {
        var (compilation, _) = await GeneratorHarness.Diagnose(
            "ObliviousArg",
            """
            using System.Collections.Generic;
            using Tralys.Ecs;
            namespace App;
            [Component] public partial struct Score { public int Value; }
            #nullable disable
            public sealed partial class Scans
            {
                [Query]
                internal static void Note(in Score score, [Arg] List<string> seen) { }
            }
            #nullable enable
            public static class Use
            {
                static void Skip(World world, List<string?> names)
                {
                    Scans.RunNote(world, null);
                    Scans.RunNote(world, names);
                }
            }
            """,
            []
        );

        await Assert
            .That(compilation.GetDiagnostics().Select(d => d.Id).Where(id => id != "CS0649"))
            .IsEmpty();
    }

    [Test]
    public async Task A_parameter_the_run_cannot_carry_or_tell_apart_is_an_error()
    {
        GeneratorHarness.Compile(
            "RefusedParameters",
            """
            using Tralys.Ecs;
            namespace App;
            [Component] public partial struct Score { public int Value; }
            [Component] public partial struct Total : IReduction<Total>
            {
                public int Value;
                public static Total Identity => default;
                public static Total Combine(in Total left, in Total right) => left;
            }
            public sealed partial class Scans<T> where T : allows ref struct
            {
                [Query(Parallel = true)]
                static void Carry(in Score score, [Arg] T by) { }

                [Query]
                static void Add(in Score score, ref Total total) => total.Value += score.Value;

                [Query]
                static void Write(in Score score, OptionalRef<Total> total, [Arg] T by) { }
            }
            """,
            [],
            out var diagnostics
        );

        await Assert
            .That(diagnostics.Select(d => (d.Id, d.GetMessage().Split('\'')[1])))
            .IsEquivalentTo([("TECS0015", "by"), ("TECS0015", "total")]);
    }

    [Test]
    public async Task A_run_method_the_type_or_another_query_already_has_is_an_error_and_an_overload_of_one_is_not()
    {
        GeneratorHarness.Compile(
            "RunClashes",
            """
            using System;
            using Tralys.Ecs;
            namespace App;
            [Component] public partial struct Score { public int Value; }
            public interface IBody { void Go(in Score score); }
            public sealed partial class Twice
            {
                [Query] static void Move(in Score score) { }
                [Query] static void MoveFor(in Score score, [Arg] Entity to) { }
            }
            public sealed partial class Declared
            {
                [Query] static void Move(in Score score, [Arg] (int A, int B) step) { }
                static void RunMove(World world, (int, int) step) { }
            }
            public sealed partial class RunMove { [Query] static void Move(in Score score) { } }
            public sealed partial class Explicit : IBody { [Query] void IBody.Go(in Score score) { } }
            public sealed partial class Overloads
            {
                [Query] static void Move(in Score score, [Arg] int step) { }
                [Query] static void MoveFor(in Score score, [Arg] int step) { }
                static void RunMove(World world, long step) { }
                static void RunMoveFor<T>(World world, Entity entity, int step) { }
            }
            """,
            [],
            out var diagnostics
        );

        await Assert
            .That(diagnostics.Select(d => (d.Id, d.GetMessage().Split('\'')[1])))
            .IsEquivalentTo([
                ("TECS0020", "Twice.Move"),
                ("TECS0020", "Twice.MoveFor"),
                ("TECS0020", "Declared.Move"),
                ("TECS0020", "RunMove.Move"),
                ("TECS0020", "Explicit.App.IBody.Go"),
            ]);
    }
}
