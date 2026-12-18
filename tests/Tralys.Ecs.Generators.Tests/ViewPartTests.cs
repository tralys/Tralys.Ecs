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
            }
            """,
            []
        );

        await Assert.That(diagnosed.Ids).IsEquivalentTo(["TECS0034", "TECS0034", "TECS0034"]);
    }
}
