using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Tralys.Ecs.Generators.Analyzers;

namespace Tralys.Ecs.Generators.Tests;

public sealed class ScopedHandleAnalyzerTests
{
    const string Prelude = """
        using Tralys.Ecs;

        namespace App;

        [Component] public partial struct Vitals { public int Hp; }

        public static class Uses
        {

        """;

    [Test]
    public async Task An_edit_that_is_not_disposed_is_an_error_and_a_using_edit_is_not()
    {
        var diagnostics = await Analyze(
            new UndisposedScopeAnalyzer(),
            """
                static void Lost(World world, Entity e) => world.Edit<Vitals>(e).Value.Hp -= 5;

                static void Kept(World world, Entity e)
                {
                    using var edit = world.Edit<Vitals>(e);
                    edit.Value.Hp -= 5;
                    using (var other = world.FindEdit<Vitals>(e))
                        if (other.HasValue)
                            other.Value.Hp += 1;
                }

                static ComponentEdit<Vitals> Passed(World world, Entity e) => world.Edit<Vitals>(e);
            }
            """
        );

        await Assert
            .That(diagnostics.Select(d => (d.Id, Line(d).Contains("Lost("))))
            .IsEquivalentTo([("TECS0032", true)]);
    }

    [Test]
    public async Task An_edit_read_through_a_property_and_never_disposed_is_an_error()
    {
        var diagnostics = await Analyze(
            new UndisposedScopeAnalyzer(),
            """
                public readonly ref struct Wrap(World world, Entity entity)
                {
                    public ComponentEdit<Vitals> Edit => world.Edit<Vitals>(entity);
                }

                static void Lost(World world, Entity e) => new Wrap(world, e).Edit.Value.Hp = 5;

                static void Kept(World world, Entity e)
                {
                    using var edit = new Wrap(world, e).Edit;
                    edit.Value.Hp = 5;
                }
            }
            """
        );

        await Assert
            .That(diagnostics.Select(d => (d.Id, Line(d).Contains("Lost("))))
            .IsEquivalentTo([("TECS0032", true)]);
    }

    [Test]
    public async Task An_edit_handed_out_through_an_out_parameter_must_be_disposed_by_the_caller()
    {
        var diagnostics = await Analyze(
            new UndisposedScopeAnalyzer(),
            """
                static bool TryEdit(World world, Entity e, out ComponentEdit<Vitals> edit)
                {
                    edit = world.Edit<Vitals>(e);
                    return true;
                }

                static void Lost(World world, Entity e)
                {
                    if (TryEdit(world, e, out var lost))
                        lost.Value.Hp = 1;
                }

                static void Kept(World world, Entity e)
                {
                    if (TryEdit(world, e, out var kept))
                        using (kept)
                            kept.Value.Hp = 1;
                }

                static void Disposed(World world, Entity e)
                {
                    if (!TryEdit(world, e, out var disposed))
                        return;
                    disposed.Value.Hp = 1;
                    disposed.Dispose();
                }
            }
            """
        );

        await Assert
            .That(diagnostics.Select(d => Line(d).Trim()))
            .IsEquivalentTo(["if (TryEdit(world, e, out var lost))"]);
    }

    [Test]
    public async Task A_scope_a_switch_only_tests_is_never_disposed()
    {
        var diagnostics = await Analyze(
            new UndisposedScopeAnalyzer(),
            """
                static int Tested(World world)
                {
                    var tested = world.Untracked() switch { _ => 1 };
                    return tested;
                }
            }
            """
        );

        await Assert.That(diagnostics.Select(d => d.Id)).IsEquivalentTo(["TECS0032"]);
    }

    [Test]
    public async Task An_optional_read_used_after_a_structural_change_warns()
    {
        var diagnostics = await Analyze(
            new RefAcrossStructuralCallAnalyzer(),
            """
                static int Stale(World world, Entity e)
                {
                    var vitals = world.Find<Vitals>(e);
                    world.Remove<Vitals>(e);
                    return vitals.Value.Hp;
                }
            }
            """
        );

        await Assert.That(diagnostics.Select(d => d.Id)).IsEquivalentTo(["TECS0019"]);
    }

    [Test]
    public async Task A_ref_used_on_the_next_loop_pass_in_a_handler_or_in_a_lambda_after_a_structural_change_warns()
    {
        var diagnostics = await Analyze(
            new RefAcrossStructuralCallAnalyzer(),
            """
                static int Looped(World world, Entity e, Entity other)
                {
                    ref readonly var vitals = ref world.Get<Vitals>(e);
                    var sum = 0;
                    for (var i = 0; i < 2; i++)
                    {
                        sum += vitals.Hp;
                        world.Remove<Vitals>(other);
                    }
                    return sum;
                }

                static int Handled(World world, Entity e)
                {
                    ref readonly var vitals = ref world.Get<Vitals>(e);
                    try
                    {
                        world.Remove<Vitals>(e);
                        return 0;
                    }
                    catch
                    {
                        return vitals.Hp;
                    }
                }

                static System.Func<int> Deferred(World world, Entity e)
                {
                    using var untracked = world.Untracked();
                    return () =>
                    {
                        ref readonly var vitals = ref world.Get<Vitals>(e);
                        world.Remove<Vitals>(e);
                        return vitals.Hp + 1;
                    };
                }
            }
            """
        );

        await Assert
            .That(diagnostics.Select(d => Line(d).Trim()))
            .IsEquivalentTo(["sum += vitals.Hp;", "return vitals.Hp;", "return vitals.Hp + 1;"]);
    }

    [Test]
    public async Task A_ref_taken_again_inside_a_try_is_stale_in_its_handler_when_the_retake_throws()
    {
        var diagnostics = await Analyze(
            new RefAcrossStructuralCallAnalyzer(),
            """
                static int Retaken(World world, Entity e, Entity other)
                {
                    ref readonly var vitals = ref world.Get<Vitals>(e);
                    try
                    {
                        world.Remove<Vitals>(other);
                        vitals = ref world.Get<Vitals>(e);
                        return vitals.Hp + 1;
                    }
                    catch
                    {
                        return vitals.Hp;
                    }
                }
            }
            """
        );

        await Assert
            .That(diagnostics.Select(d => Line(d).Trim()))
            .IsEquivalentTo(["return vitals.Hp;"]);
    }

    static string Line(Diagnostic diagnostic) =>
        diagnostic.Location.SourceTree is { } tree
            ? tree.GetText()
                .Lines[diagnostic.Location.GetLineSpan().StartLinePosition.Line]
                .ToString()
            : $"(no source: {diagnostic.Id})";

    static async Task<ImmutableArray<Diagnostic>> Analyze(
        DiagnosticAnalyzer analyzer,
        string body
    ) => (await GeneratorHarness.Diagnose("App", Prelude + body, [], analyzer)).Diagnostics;
}
