using System.Runtime.Loader;
using Microsoft.CodeAnalysis;

namespace Tralys.Ecs.Generators.Tests;

public sealed class DeclaredOrderTests
{
    [Test]
    public async Task An_abstract_system_base_is_not_a_declared_system()
    {
        var compilation = GeneratorHarness.Compile(
            "Declared",
            """
            using Tralys.Ecs;
            namespace App;
            [SystemSet] public sealed class Play;
            [Schedule, Set<Play>] public sealed partial class Game;
            [System, InSet<Play>] public abstract partial class Base : SystemBase;
            [System, InSet<Play>]
            public sealed partial class Concrete : Base
            {
                protected override void OnRun(in RunContext context) { }
            }
            """,
            []
        );
        var declaration = compilation.SyntaxTrees.Single(t => t.FilePath.Contains("Game.Schedule"));
        var text = declaration.ToString();

        await Assert
            .That(
                (
                    text.Contains("typeof(global::App.Concrete)"),
                    text.Contains("typeof(global::App.Base)")
                )
            )
            .IsEqualTo((true, false));
    }

    [Test]
    public async Task A_system_its_schedule_cannot_name_is_an_error_in_a_listed_set_only()
    {
        var compilation = GeneratorHarness.Compile(
            "Unnameable",
            """
            using Tralys.Ecs;
            namespace App;
            [SystemSet] public sealed class Play;
            [SystemSet] public sealed class Loose;
            public abstract class Silent : SystemBase { protected override void OnRun(in RunContext context) { } }
            public static partial class Host
            {
                [Schedule, Set<Play>] sealed partial class Game;
                [System, InSet<Play>] sealed partial class Beside : Silent;
                static partial class Deeper { [System, InSet<Play>] sealed partial class Hidden : Silent; }
                [System, InSet<Loose>] sealed partial class Free : Silent;
            }
            [System, InSet<Play>] public partial class Generic<T> : Silent;
            """,
            [],
            out var diagnostics
        );
        var declaration = compilation.SyntaxTrees.Single(t => t.FilePath.Contains("Game.Schedule"));

        await Assert
            .That(diagnostics.Select(d => (d.Id, d.GetMessage().Split('\'')[1])))
            .IsEquivalentTo([
                ("TECS0059", "App.Host.Deeper.Hidden"),
                ("TECS0059", "App.Generic<T>"),
            ]);
        await Assert.That(declaration.ToString()).Contains("[typeof(global::App.Host.Beside)]");
    }

    [Test]
    public async Task A_system_in_a_set_nested_in_a_schedule_set_is_declared_from_either_assembly()
    {
        var remote = GeneratorHarness
            .Compile(
                "Remote",
                """
                using Tralys.Ecs;
                namespace Remote;
                [SystemSet] public sealed class Play;
                [SystemSet, InSet<Play>] public sealed class Motion;
                [System, InSet<Motion>]
                public sealed partial class Drift : SystemBase
                {
                    protected override void OnRun(in RunContext context) { }
                }
                """,
                []
            )
            .ToMetadataReference();
        var compilation = GeneratorHarness.Compile(
            "Declared",
            """
            using Tralys.Ecs;
            namespace App;
            [SystemSet, InSet<Remote.Motion>] public sealed class Steering;
            [Schedule, Set<Remote.Play>] public sealed partial class Game;
            [System, InSet<Steering>]
            public sealed partial class Steer : SystemBase
            {
                protected override void OnRun(in RunContext context) { }
            }
            """,
            [remote]
        );
        var declaration = compilation.SyntaxTrees.Single(t => t.FilePath.Contains("Game.Schedule"));
        var text = declaration.ToString();

        await Assert
            .That(
                (
                    text.Contains("typeof(global::Remote.Drift)"),
                    text.Contains("typeof(global::App.Steer)")
                )
            )
            .IsEqualTo((true, true));
    }

    [Test]
    public async Task A_public_system_of_another_assembly_in_a_set_is_declared_and_an_internal_one_is_not()
    {
        var remote = GeneratorHarness
            .Compile(
                "Remote",
                """
                using Tralys.Ecs;
                namespace Remote;
                [SystemSet] public sealed class Play;
                [System, InSet<Play>]
                public sealed partial class Drift : SystemBase
                {
                    protected override void OnRun(in RunContext context) { }
                }
                [System, InSet<Play>]
                internal sealed partial class Hidden : SystemBase
                {
                    protected override void OnRun(in RunContext context) { }
                }
                """,
                []
            )
            .ToMetadataReference();
        var compilation = GeneratorHarness.Compile(
            "Declared",
            """
            using Tralys.Ecs;
            namespace App;
            [Schedule, Set<Remote.Play>] public sealed partial class Game;
            """,
            [remote]
        );
        var declaration = compilation.SyntaxTrees.Single(t => t.FilePath.Contains("Game.Schedule"));
        var text = declaration.ToString();

        await Assert
            .That((text.Contains("typeof(global::Remote.Drift)"), text.Contains("Remote.Hidden")))
            .IsEqualTo((true, false));
    }

    [Test]
    public async Task A_library_set_held_in_an_internal_set_is_listed_and_joined_by_a_consumer_and_ordered_by_that_set()
    {
        var library = GeneratorHarness.Compile(
            "Remote",
            """
            using Tralys.Ecs;
            namespace Remote;
            public static class Log { public static readonly System.Collections.Generic.List<string> Ran = []; }
            [SystemSet] internal sealed class Core;
            [SystemSet, InSet<Core>] public sealed class Play;
            [SystemSet, InSet<Play>, After<Drift>] internal sealed class Trailing;
            [SystemSet, InSet<Trailing>] public sealed class Steering;
            [System, InSet<Play>]
            public sealed partial class Drift : SystemBase
            {
                protected override void OnRun(in RunContext context) => Log.Ran.Add(nameof(Drift));
            }
            """,
            []
        );
        using var remote = new MemoryStream();
        await Assert.That(library.Emit(remote).Success).IsTrue();
        var (consumer, diagnostics) = await GeneratorHarness.Diagnose(
            "Declared",
            """
            using Tralys.Ecs;
            namespace App;
            public readonly record struct Tick(double Seconds) : ITickContext;
            [Schedule, Set<Remote.Play>] public sealed partial class Game;
            [System, InSet<Remote.Steering>]
            public sealed partial class Steer : SystemBase
            {
                protected override void OnRun(in RunContext context) => Remote.Log.Ran.Add(nameof(Steer));
            }
            public static class Probe
            {
                public static string[] Run()
                {
                    using var world = World.Create(Registry.Build(global::Declared.EcsModule.All));
                    var builder = new ScheduleBuilder<Tick>(Game.Declaration);
                    builder.Add(new Steer());
                    builder.Add(new Remote.Drift());
                    builder.Build(world).Run(new Tick(0));
                    return [.. Remote.Log.Ran];
                }
            }
            """,
            [MetadataReference.CreateFromImage(remote.ToArray())]
        );
        using var app = new MemoryStream();
        await Assert.That(consumer.Emit(app).Success).IsTrue();
        var context = new AssemblyLoadContext(nameof(DeclaredOrderTests), isCollectible: true);
        var loaded = context.LoadFromStream(new MemoryStream(remote.ToArray()));
        context.Resolving += (_, name) => name.Name == "Remote" ? loaded : null;
        var run = context
            .LoadFromStream(new MemoryStream(app.ToArray()))
            .GetExportedTypes()
            .Single(t => t.Name == "Probe")
            .GetMethods()
            .Single(m => m.Name == "Run")
            .CreateDelegate<Func<string[]>>();

        await Assert.That(diagnostics).IsEmpty();
        await Assert
            .That(run())
            .IsEquivalentTo(["Drift", "Steer"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }
}
