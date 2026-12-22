using Microsoft.CodeAnalysis;
using Tralys.Ecs.Generators.Analyzers;

namespace Tralys.Ecs.Generators.Tests;

public sealed class ViewPartTests
{
    [Test]
    public async Task A_part_on_a_struct_that_is_not_a_view_is_an_error()
    {
        var (_, diagnostics) = await GeneratorHarness.Diagnose(
            "Parts",
            """
            namespace App;
            [Tralys.Ecs.Component] public partial struct Vitals { public int Hp; }
            [Tralys.Ecs.Component, Tralys.Ecs.Part<Vitals>] public partial struct Guild { public int Id; }
            """,
            [],
            new ComponentShapeAnalyzer()
        );

        await Assert.That(diagnostics.Select(d => d.Id)).Contains("TECS0035");
    }

    [Test]
    public async Task Two_view_parts_with_the_same_name_are_an_error()
    {
        GeneratorHarness.Compile(
            "RepeatedParts",
            """
            namespace App.Body { [Tralys.Ecs.Component] public partial struct Vitals { public int Hp; } }
            namespace App.Mind { [Tralys.Ecs.Component] public partial struct Vitals { public int Focus; } }
            namespace App
            {
                [Tralys.Ecs.View, Tralys.Ecs.Part<Body.Vitals>, Tralys.Ecs.Part<Mind.Vitals>]
                public readonly partial struct Patient;
            }
            """,
            [],
            out var diagnostics
        );

        await Assert.That(diagnostics.Select(d => d.Id)).Contains("TECS0034");
    }

    [Test]
    public async Task A_part_member_named_as_its_view_or_a_fixed_view_member_is_an_error()
    {
        var diagnosed = await GeneratorHarness.Diagnose(
            "PartNames",
            """
            namespace Game
            {
                [Tralys.Ecs.Component] public partial struct Ship { public int Hull; }
                [Tralys.Ecs.Component] public partial struct Entity { public int Id; }
            }
            namespace Views
            {
                [Tralys.Ecs.View, Tralys.Ecs.Part<Game.Ship>] public readonly partial struct Ship;
                [Tralys.Ecs.View, Tralys.Ecs.Part<Game.Entity>] public readonly partial struct Crew;
                [Tralys.Ecs.View, Tralys.Ecs.Part<Game.Ship>] public readonly partial struct EditShip;
                [Tralys.Ecs.View, Tralys.Ecs.Part<Game.Ship>] public readonly partial struct Declares
                {
                    public bool TryGetShip(out Game.Ship ship) { ship = default; return false; }
                }
                [Tralys.Ecs.View, Tralys.Ecs.Part<Game.Ship>] public readonly partial struct Overloads
                {
                    public bool TryGetShip(int deck, out Game.Ship ship) { ship = default; return false; }
                }
            }
            """,
            []
        );

        await Assert.That(diagnosed.Ids).IsEquivalentTo(Enumerable.Repeat("TECS0034", 4));
    }

    [Test]
    public async Task A_view_hides_the_members_of_a_part_less_visible_than_itself_and_no_others()
    {
        var (compilation, _) = await GeneratorHarness.Diagnose(
            "PartVisibility",
            """
            namespace App;
            [Tralys.Ecs.Component] partial struct Hull { public int Value; }
            [Tralys.Ecs.Component] public partial struct Speed { public int Value; }
            [Tralys.Ecs.View, Tralys.Ecs.Part<Hull>, Tralys.Ecs.Part<Speed>] public readonly partial struct Ship;
            interface IHulled { ref readonly Hull Hull { get; } }
            [Tralys.Ecs.View, Tralys.Ecs.Part<Hull>] readonly partial struct Wreck : IHulled;
            """,
            []
        );
        var parts = compilation
            .GetSymbolsWithName(name => name is "Hull" or "Speed", SymbolFilter.Member)
            .Where(member => member.ContainingType.Name == "Ship")
            .Select(member => (member.Name, member.DeclaredAccessibility));

        await Assert
            .That(parts)
            .IsEquivalentTo([("Hull", Accessibility.Internal), ("Speed", Accessibility.Public)]);
    }

    [Test]
    public async Task A_view_with_a_field_of_its_own_raises_no_field_order_warning()
    {
        var (compilation, _) = await GeneratorHarness.Diagnose(
            "ViewFields",
            """
            using System.Runtime.InteropServices;
            namespace App;
            [Tralys.Ecs.Component] public partial struct Hull { public int Value; }
            [Tralys.Ecs.View, Tralys.Ecs.Part<Hull>] public partial struct Ship { public int Cached; }
            [Tralys.Ecs.View, Tralys.Ecs.Part<Hull>, StructLayout(LayoutKind.Auto)] public partial struct Wreck { public int Cached; }
            """,
            []
        );

        await Assert.That(compilation.GetDiagnostics().Select(d => d.Id)).DoesNotContain("CS0282");
    }
}
