using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tralys.Ecs.Generators.Analyzers;

namespace Tralys.Ecs.Generators.Tests;

public sealed class OwnershipTests
{
    const string Components = """
        using Tralys.Ecs;
        namespace App;
        [Component] public partial struct Health { public int Value; }
        [Component] public partial struct Gold { public int Value; }
        [Bundle] public partial struct Body { public Health Health; public Gold Gold; }

        """;

    const string Stored = """
        [Rows] public partial struct Item { [RowKey] public int Slot; public int Count; }
        [Relation] public partial struct Follows;

        """;

    [Test]
    public async Task Every_route_to_an_owned_component_outside_its_owner_is_refused()
    {
        var flagged = await Flagged(
            "Owned",
            Components
                + """
                [Owns<Health>]
                public static class Healer
                {
                    public static void Hurt(WorldEntity e) { using var h = e.Edit<Health>(); h.Value.Value--; }
                    public static System.Action<WorldEntity> Later => e => e.Set(new Health());
                    static class Nested { public static void Reset(WorldEntity e) => e.Set(new Health()); }
                    static Health spare;
                    [Writes(typeof(Health))] public static ref Health Spare => ref spare;
                }

                public sealed partial class Outsider
                {
                    RefLookup<Health> lookup;
                    RefLookup<Health> Auto { get; set; }
                    RefLookup<Health> Computed => default;
                    public static string Name() => nameof(Healer.Spare);
                    public static void Edit(WorldEntity e) { using var h = e.Edit<Health>(); }
                    public static void Replace(WorldEntity e) => e.Set(new Health());
                    public static void Drop(WorldEntity e) => e.Remove<Health>();
                    public static void Record(Commands c, Entity e) => c.Set(e, new Health());
                    public static void Spawn(World w) => w.Create(new Body());
                    public static void Helper(ref Health health) { }
                    [Query] static void Walk(ref Health health) { }
                    public static int Read(WorldEntity e) => e.Get<Health>().Value + (e.Has<Health>() ? 1 : 0);
                    public static void Free(WorldEntity e) => e.Set(new Gold());
                }
                """,
            []
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo([
                "TECS0051 Outsider.lookup",
                "TECS0051 Outsider.Auto",
                "TECS0051 Outsider.Edit",
                "TECS0051 Outsider.Replace",
                "TECS0051 Outsider.Drop",
                "TECS0051 Outsider.Record",
                "TECS0051 Outsider.Spawn",
                "TECS0051 Outsider.Walk",
            ]);
    }

    [Test]
    public async Task A_second_owner_in_one_assembly_is_refused()
    {
        var flagged = await Flagged(
            "Owned",
            Components
                + """
                [Owns<Health>] public static class Healer;
                [Owns<Health>] public static class Doctor;
                """,
            []
        );

        await Assert.That(flagged).IsEquivalentTo(["TECS0052 Healer", "TECS0052 Doctor"]);
    }

    [Test]
    public async Task A_shared_component_is_owned_and_written_only_in_the_assemblies_it_names()
    {
        var shared = Reference(
            "Shared",
            Components.Replace(
                "namespace App;",
                "[assembly: ComponentAuthority(\"Server\")]\nnamespace App;"
            )
        );

        var server = await Flagged(
            "Server",
            """
            using Tralys.Ecs;
            using App;
            [Owns<Health>] public static class Healer { public static void Hurt(WorldEntity e) => e.Set(new Health()); }
            public static class Outsider
            {
                public static void Hurt(WorldEntity e) => e.Set(new Health());
                public static void Pay(WorldEntity e) => e.Set(new Gold());
            }
            """,
            [shared]
        );
        var client = await Flagged(
            "Client",
            """
            using Tralys.Ecs;
            using App;
            [Owns<Health>] public static class Healer;
            public static class Outsider { public static void Hurt(WorldEntity e) => e.Set(new Health()); }
            """,
            [shared]
        );

        await Assert
            .That(server)
            .IsEquivalentTo(["TECS0051 Outsider.Hurt", "TECS0051 Outsider.Pay"]);
        await Assert.That(client).IsEquivalentTo(["TECS0053 Healer", "TECS0051 Outsider.Hurt"]);
    }

    [Test]
    public async Task A_type_naming_its_own_authorities_is_owned_and_written_only_in_the_assemblies_it_names()
    {
        var shared = Reference(
            "Shared",
            Components.Replace(
                "[Component] public partial struct Health",
                "[Component, ComponentAuthority(\"Client\")] public partial struct Health"
            )
        );

        var client = await Flagged(
            "Client",
            """
            using Tralys.Ecs;
            using App;
            [Owns<Health>] public static class Healer { public static void Hurt(WorldEntity e) => e.Set(new Health()); }
            [Owns<Gold>] public static class Banker;
            public static class Outsider { public static void Hurt(WorldEntity e) => e.Set(new Health()); }
            """,
            [shared]
        );
        var server = await Flagged(
            "Server",
            """
            using Tralys.Ecs;
            using App;
            public static class Outsider
            {
                public static void Hurt(WorldEntity e) => e.Set(new Health());
                public static void Pay(WorldEntity e) => e.Set(new Gold());
            }
            """,
            [shared]
        );

        await Assert.That(client).IsEquivalentTo(["TECS0053 Banker", "TECS0051 Outsider.Hurt"]);
        await Assert.That(server).IsEquivalentTo(["TECS0051 Outsider.Hurt"]);
    }

    [Test]
    public async Task A_type_naming_its_own_authorities_overrides_its_assemblys_list()
    {
        var shared = Reference(
            "Shared",
            Components
                .Replace(
                    "namespace App;",
                    "[assembly: ComponentAuthority(\"Server\")]\nnamespace App;"
                )
                .Replace(
                    "[Component] public partial struct Health",
                    "[Component, ComponentAuthority(\"Client\")] public partial struct Health"
                )
        );

        var server = await Flagged(
            "Server",
            """
            using Tralys.Ecs;
            using App;
            [Owns<Health>] public static class Healer;
            [Owns<Gold>] public static class Banker { public static void Pay(WorldEntity e) => e.Set(new Gold()); }
            """,
            [shared]
        );

        await Assert.That(server).IsEquivalentTo(["TECS0053 Healer"]);
    }

    [Test]
    public async Task Every_route_to_owned_rows_or_an_owned_relation_outside_its_owner_is_refused()
    {
        var flagged = await Flagged(
            "Owned",
            Components
                + Stored
                + """
                [Owns<Item>, Owns<Follows>]
                public static class Keeper
                {
                    public static void Stock(World w, Entity e) => w.ItemRows(e).Set(new Item { Slot = 1 });
                    public static void Lead(World w, Entity a, Entity b) => w.Relate<Follows>(a, b);
                }

                public ref struct Holder
                {
                    RowEdit<int, Item> edit;
                }

                public static class Outsider
                {
                    public static void Stock(World w, Entity e) => w.ItemRows(e).Set(new Item { Slot = 1 });
                    public static void Sweep(World w, Entity e)
                    {
                        using var rows = w.ItemRows(e).GetEnumerator();
                        while (rows.MoveNext())
                            rows.RemoveCurrent();
                    }
                    public static void Follow(World w, Entity a, Entity b) => w.Relate<Follows>(a, b);
                    public static int Read(World w, Entity a) => w.ItemRows(a).Count + (w.HasRelation<Follows>(a, a) ? 1 : 0);
                }
                """,
            []
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo([
                "TECS0051 Holder.edit",
                "TECS0051 Outsider.Stock",
                "TECS0051 Outsider.Sweep",
                "TECS0051 Outsider.Follow",
            ]);
    }

    [Test]
    public async Task A_rows_write_is_checked_where_its_Writes_wrapper_is_closed()
    {
        var flagged = await Flagged(
            "Owned",
            Components
                + Stored
                + """
                [Owns<Item>]
                public static class Keeper
                {
                    public static void Stock(World w, Entity e) => Facade.Put<int, Item>(w, e, new Item());
                }

                public static class Facade
                {
                    [Writes]
                    public static void Put<TKey, TRow>(World w, Entity e, in TRow row)
                        where TKey : notnull
                        where TRow : struct, IRow<TKey> => w.Rows<TKey, TRow>(e).Set(row);
                }

                public static class Generic
                {
                    public static void Put<TKey, TRow>(World w, Entity e, in TRow row)
                        where TKey : notnull
                        where TRow : struct, IRow<TKey> => w.Rows<TKey, TRow>(e).Set(row);
                }

                public static class Outsider
                {
                    public static void Stock(World w, Entity e) => Facade.Put<int, Item>(w, e, new Item());
                }
                """,
            []
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo(["TECS0054 Generic.Put", "TECS0051 Outsider.Stock"]);
    }

    [Test]
    public async Task A_referencing_assembly_writes_neither_what_its_reference_owns_nor_its_entities()
    {
        var owner = Reference(
            "Owner",
            Components
                + Stored
                + """
                [Owns<Health>] public static class Healer;
                [Owns<Item>, Owns<Follows>] public static class Keeper;
                [Owns<Entity>] public static class Lifetimes;
                """
        );

        var flagged = await Flagged(
            "Tests",
            """
            using Tralys.Ecs;
            using App;
            [Tag] public partial struct Mine;
            public static class Mines { public static void End(WorldEntity e) => e.Destroy<Mine>(); }
            [Owns<Entity>] public static class Rival;
            public static class Fixture
            {
                public static void Hurt(WorldEntity e) => e.Set(new Health());
                public static void End(WorldEntity e) => e.Destroy();
                public static void EndHealth(WorldEntity e) => e.Destroy<Health>();
                public static void EndUnowned(WorldEntity e) => e.Destroy<Gold>();
                public static void Pay(WorldEntity e) => e.Set(new Gold());
                [Writes] public static void End<T>(WorldEntity e) where T : struct, IComponent => e.Destroy<T>();
                [Writes]
                public static void Give<TAny, T>(WorldEntity e, T value) where TAny : IComponent where T : struct, TAny =>
                    e.Set(value);
                public static void GiveHealth(WorldEntity e) => Give<IComponent, Health>(e, new Health());
                [Writes(Lifetime = true)]
                public static void EndLife<T>(WorldEntity e) where T : struct, IComponent => e.Destroy<T>();
                public static void EndThrough(WorldEntity e) => EndLife<Gold>(e);
                public static void Stock(World w, Entity e) => w.Rows<int, Item>(e).Set(new Item());
                public static void Follow(World w, Entity a, Entity b) => w.Relate<Follows>(a, b);
            }
            """,
            [owner]
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo([
                "TECS0051 Fixture.Hurt",
                "TECS0051 Fixture.End",
                "TECS0051 Fixture.EndHealth",
                "TECS0051 Fixture.EndUnowned",
                "TECS0054 Fixture.End",
                "TECS0051 Fixture.GiveHealth",
                "TECS0051 Fixture.EndThrough",
                "TECS0051 Fixture.Stock",
                "TECS0051 Fixture.Follow",
                "TECS0053 Rival",
            ]);
    }

    [Test]
    public async Task A_write_mark_no_call_or_construction_reaches_is_refused()
    {
        var flagged = await Flagged(
            "Marks",
            Components
                + """
                public interface IHurts { void Hurt(WorldEntity e); }
                public abstract class Base { public abstract void Hurt(WorldEntity e); }

                public sealed class Through : Base, IHurts
                {
                    [Writes(typeof(Health))] public override void Hurt(WorldEntity e) => e.Set(new Health());
                    [Writes(typeof(Health))] void IHurts.Hurt(WorldEntity e) => e.Set(new Health());
                }

                public sealed class Implicit : IHurts
                {
                    [Writes(typeof(Health))] public void Hurt(WorldEntity e) => e.Set(new Health());
                }

                [Writes(typeof(Health))] public static class Static { }
                [Writes(typeof(Health))] public struct Value { }
                [Writes(typeof(Health))] public class Open { }

                [Writes(typeof(Health))]
                public sealed class Constructed
                {
                    public void Hurt(WorldEntity e) => e.Set(new Health());
                    public static void Bypass(WorldEntity e) => e.Set(new Health());
                }

                public static class Lambdas
                {
                    public static void Make(WorldEntity e)
                    {
                        System.Action<WorldEntity> hurt = [Writes(typeof(Health))] (WorldEntity x) => x.Set(new Health());
                        hurt(e);
                    }
                }

                public sealed class Op { [Writes(typeof(Health))] public static Op operator +(Op a, Op b) => a; }

                public sealed class Pattern
                {
                    static int spare;
                    [Writes(typeof(Health))] public void Deconstruct(out int a) => a = 0;
                    [Writes(typeof(Health))] public ref int GetPinnableReference() => ref spare;
                    [Writes(typeof(Health))] public void Dispose(World w, Entity e) => w.Set(e, new Health());
                }

                public sealed class Meter(WorldEntity e)
                {
                    public int Level { get => 0; [Writes(typeof(Health))] set => e.Set(new Health { Value = value }); }
                }

                [Owns<Health>] public static class Healer;
                """,
            []
        );

        await Assert
            .That(flagged.Where(f => f.StartsWith("TECS0056", StringComparison.Ordinal)))
            .IsEquivalentTo([
                "TECS0056 Through.Hurt",
                "TECS0056 Through.App.IHurts.Hurt",
                "TECS0056 Implicit.Hurt",
                "TECS0056 Static",
                "TECS0056 Value",
                "TECS0056 Open",
                "TECS0056 Lambdas.Make",
                "TECS0056 Op.op_Addition",
                "TECS0056 Pattern.Deconstruct",
                "TECS0056 Pattern.GetPinnableReference",
                "TECS0056 Meter.Level",
            ]);
        await Assert.That(flagged).Contains("TECS0051 Constructed.Bypass");
        await Assert.That(flagged).DoesNotContain("TECS0051 Constructed.Hurt");
    }

    [Test]
    public async Task A_write_mark_on_a_query_a_collect_predicate_or_an_act_is_refused()
    {
        var flagged = await Flagged(
            "Marks",
            Components
                + """
                public sealed partial class Walks
                {
                    [Writes(typeof(Health)), Query] static void Walk(ref Health health) { }

                    [Writes(typeof(Health)), Collect(Act = nameof(Heal))]
                    static bool Hurt(in Health health) => health.Value > 0;

                    [Writes(typeof(Health))] static void Heal(WorldEntity e) => e.Set(new Health());
                }

                [Owns<Health>] public static class Healer;
                """,
            []
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo(["TECS0056 Walks.Walk", "TECS0056 Walks.Hurt", "TECS0056 Walks.Heal"]);
    }

    [Test]
    public async Task A_write_mark_on_a_base_member_a_derived_type_implements_an_interface_with_is_refused()
    {
        var flagged = await Flagged(
            "Marks",
            Components
                + """
                public interface IHurts { void Hurt(WorldEntity e); }
                public class Base { [Writes(typeof(Health))] public void Hurt(WorldEntity e) => e.Set(new Health()); }
                public sealed class Derived : Base, IHurts;

                [Owns<Health>] public static class Healer;
                """,
            []
        );

        await Assert.That(flagged).IsEquivalentTo(["TECS0056 Derived"]);
    }

    [Test]
    public async Task A_write_class_reaching_a_new_constraint_through_a_nested_argument_a_member_or_a_base_is_refused()
    {
        var flagged = await Flagged(
            "Marks",
            Components
                + """
                [Writes(typeof(Health))]
                public sealed class Constructed { public void Hurt(WorldEntity e) => e.Set(new Health()); }

                public class Box<T> where T : new() { public static T Made = new T(); }
                public sealed class Holder<T>;
                public static class Shelf<T> where T : new() { public static class Slot { public static T Made = new T(); } }

                public static class Factory
                {
                    public static T Make<T>() where T : new() => new T();
                    public static object Nested() => Make<Holder<Box<Constructed>>>();
                    public static object Member() => Box<Constructed>.Made;
                    public static object Enclosed() => Shelf<Constructed>.Slot.Made;
                }

                public sealed class Inherits : Box<Constructed>;

                [Owns<Health>] public static class Healer;
                """,
            []
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo([
                "TECS0056 Factory.Nested",
                "TECS0056 Factory.Member",
                "TECS0056 Factory.Enclosed",
                "TECS0056 Inherits",
            ]);
    }

    [Test]
    public async Task A_type_parameter_write_is_checked_where_its_Writes_wrapper_is_closed()
    {
        var flagged = await Flagged(
            "Owned",
            Components
                + """
                [Owns<Health>]
                public static class Healer
                {
                    public static void Hurt(WorldEntity e) => Facade.Put(e, new Health());
                    public static object Hold() => new Slot<Health>();
                }

                [Writes]
                public sealed class Slot<T> where T : struct, IComponent
                {
                    public void Put(WorldEntity e, in T value) => e.Set(value);
                }

                public static class Facade
                {
                    [Writes]
                    public static void Put<T>(WorldEntity e, in T value) where T : struct, IComponent => e.Set(value);
                }

                public static class Generic
                {
                    public static void Put<T>(WorldEntity e, in T value) where T : struct, IComponent => e.Set(value);
                }

                public static class Outsider
                {
                    public static void Hurt(WorldEntity e) => Facade.Put(e, new Health());
                    public static void Pay(WorldEntity e) => Facade.Put(e, new Gold());
                    public static object Hold() => new Slot<Health>();

                    public static void Local(WorldEntity e)
                    {
                        Put(e, new Health());

                        [Writes]
                        static void Put<T>(WorldEntity x, in T value) where T : struct, IComponent => x.Set(value);
                    }
                }
                """,
            []
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo([
                "TECS0054 Generic.Put",
                "TECS0051 Outsider.Hurt",
                "TECS0051 Outsider.Local",
                "TECS0051 Outsider.Hold",
            ]);
    }

    [Test]
    public async Task A_collection_expression_is_checked_as_the_construction_Add_and_builder_calls_it_makes()
    {
        var flagged = await Flagged(
            "Owned",
            Components
                + """
                [Owns<Health>]
                public static class Healer
                {
                    public static Batch Fill(WorldEntity a) => [a];
                    public static Marked Mark() => [1];
                    public static Built Build(WorldEntity a) => [a];
                }

                public sealed class Batch : System.Collections.Generic.IEnumerable<object>
                {
                    readonly System.Collections.Generic.List<object> entities = [];
                    [Writes(typeof(Health))] public void Add(WorldEntity e) { e.Set(new Health()); entities.Add(e); }
                    public void Add(int count) { }
                    public System.Collections.Generic.IEnumerator<object> GetEnumerator() => entities.GetEnumerator();
                    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
                }

                [Writes(typeof(Health))]
                public sealed class Marked : System.Collections.Generic.IEnumerable<int>
                {
                    public void Add(int count) { }
                    public System.Collections.Generic.IEnumerator<int> GetEnumerator() => new System.Collections.Generic.List<int>().GetEnumerator();
                    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
                }

                [System.Runtime.CompilerServices.CollectionBuilder(typeof(Built), "Create")]
                public sealed class Built : System.Collections.Generic.IEnumerable<WorldEntity>
                {
                    [Writes(typeof(Health))]
                    public static Built Create(System.ReadOnlySpan<WorldEntity> items)
                    {
                        foreach (var e in items)
                            e.Set(new Health());
                        return new Built();
                    }

                    public System.Collections.Generic.IEnumerator<WorldEntity> GetEnumerator() => new System.Collections.Generic.List<WorldEntity>().GetEnumerator();
                    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
                }

                public static class Outsider
                {
                    public static Batch Fill(WorldEntity a) => [a, .. new[] { a }];
                    public static Batch Count() => [1];
                    public static Batch Initialize(WorldEntity a) => new() { a };
                    public static Marked Mark() => [1];
                    public static Built Build(WorldEntity a) => [a];
                }
                """,
            []
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo([
                "TECS0051 Outsider.Fill",
                "TECS0051 Outsider.Fill",
                "TECS0051 Outsider.Initialize",
                "TECS0051 Outsider.Mark",
                "TECS0051 Outsider.Build",
            ]);
    }

    [Test]
    public async Task A_Writes_class_holds_a_lookup_only_of_what_its_mark_names()
    {
        var flagged = await Flagged(
            "Owned",
            Components
                + """
                [Owns<Health>] public static class Healer;
                [Owns<Gold>] public static class Banker;

                [Writes(typeof(Health))]
                public sealed class HealthWriter(World w)
                {
                    readonly RefLookup<Health> lookup = new(w);
                    RefLookup<Gold> gold;
                    public void Bump(Entity e) => lookup.Replace(e, new Health());
                }

                [Writes]
                public sealed class Writer<T>(World w) where T : struct, IComponent
                {
                    readonly RefLookup<T> lookup = new(w);
                    public void Put(Entity e, in T value) => lookup.Replace(e, value);
                }
                """,
            []
        );

        await Assert.That(flagged).IsEquivalentTo(["TECS0051 HealthWriter.gold"]);
    }

    [Test]
    public async Task An_open_write_passes_only_from_the_owner_of_every_owned_instance()
    {
        var flagged = await Flagged(
            "Owned",
            """
            using Tralys.Ecs;
            namespace App;
            [Component] public partial struct Hash<T> where T : struct { public int Value; }
            [Component] public partial struct A { public int Value; }
            [Component] public partial struct B { public int Value; }

            [Owns<Hash<A>>, Owns<Hash<B>>]
            public sealed class Channel<T> where T : struct
            {
                public static void Stamp(WorldEntity e) => e.Set(new Hash<T>());
            }

            public static class Outsider
            {
                public static void Stamp<T>(WorldEntity e) where T : struct => e.Set(new Hash<T>());
            }
            """,
            []
        );

        await Assert.That(flagged).IsEquivalentTo(["TECS0054 Outsider.Stamp"]);
    }

    [Test]
    public async Task An_open_write_of_a_component_nested_in_a_generic_is_checked_as_open()
    {
        var flagged = await Flagged(
            "Owned",
            """
            using Tralys.Ecs;
            namespace App;
            public partial class Outer<T> where T : struct
            {
                [Component] public partial struct Inner { public int Value; }
            }

            [Component] public partial struct Cell<T> { public T Value; }

            [Owns<Outer<int>.Inner>, Owns<Cell<int[]>>] public static class Healer;

            public static class Outsider
            {
                public static void Stamp<T>(WorldEntity e) where T : struct => e.Set(new Outer<T>.Inner());
                public static void StampArray<T>(WorldEntity e) => e.Set(new Cell<T[]>());
            }
            """,
            []
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo(["TECS0054 Outsider.Stamp", "TECS0054 Outsider.StampArray"]);
    }

    [Test]
    public async Task Tuple_element_names_and_dynamic_do_not_make_another_type()
    {
        const string writes = """
            public static class Outsider
            {
                public static void Named(WorldEntity e) => e.Set(new Cell<(int X, int Y)>());
                public static void Nested(WorldEntity e) => e.Set(new Outer<(int X, int Y)[]>.Inner());
                public static void Dynamic(WorldEntity e) => e.Set(new Cell<dynamic>());
                [Writes(typeof(Cell<(int, int)>))]
                public static void Marked(WorldEntity e) => e.Set(new Cell<(int X, int Y)>());
            }
            """;
        var source = """
            using Tralys.Ecs;
            namespace App;
            [Component] public partial struct Cell<T> { public T Value; }
            public partial class Outer<T> { [Component] public partial struct Inner { public int Value; } }

            [Owns<Cell<(int, int)>>, Owns<Outer<(int, int)[]>.Inner>, Owns<Cell<object>>]
            public static class Owner;

            """;
        string[] expected =
        [
            "TECS0051 Outsider.Named",
            "TECS0051 Outsider.Nested",
            "TECS0051 Outsider.Dynamic",
        ];

        await Assert.That(await Flagged("Owned", source + writes, [])).IsEquivalentTo(expected);
        await Assert
            .That(
                await Flagged(
                    "Referencing",
                    "using Tralys.Ecs;\nusing App;\n" + writes,
                    [Reference("Owned", source)]
                )
            )
            .IsEquivalentTo(expected);
    }

    [Test]
    public async Task A_closed_generic_belongs_to_the_assembly_that_declares_it()
    {
        var generic = Reference(
            "Generic",
            """
            using Tralys.Ecs;
            namespace App;
            [Component] public partial struct Hash<T> where T : struct { public int Value; }
            """
        );
        var declarer = Reference(
            "Declarer",
            """
            using Tralys.Ecs;
            [assembly: ComponentAuthority("Library")]
            [assembly: ComponentInstance<App.Hash<App.Theirs>>]
            namespace App;
            public struct Theirs;
            """,
            generic
        );

        var flagged = await Flagged(
            "Library",
            """
            using Tralys.Ecs;
            [assembly: ComponentInstance<App.Hash<App.Mine>>]
            namespace App;
            public struct Mine;
            [Owns<Hash<Mine>>, Owns<Hash<Theirs>>] public static class Hasher;
            [Owns<Entity>] public static class Lifetimes;
            public static class Outsider
            {
                public static void Mine(WorldEntity e) => e.Set(new Hash<Mine>());
                public static void Theirs(WorldEntity e) => e.Set(new Hash<Theirs>());
            }
            """,
            [generic, declarer]
        );
        var unowned = await Flagged(
            "Unowned",
            """
            using Tralys.Ecs;
            [assembly: ComponentInstance<App.Hash<App.Mine>>]
            namespace App;
            public struct Mine;
            [Owns<Entity>] public static class Lifetimes;
            public static class Outsider { public static void End(WorldEntity e) => e.Destroy<Hash<Mine>>(); }
            """,
            [generic]
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo(["TECS0051 Outsider.Mine", "TECS0051 Outsider.Theirs"]);
        await Assert.That(unowned).IsEmpty();
    }

    [Test]
    public async Task A_source_file_marked_generated_is_checked_as_any_other()
    {
        var flagged = await Flagged(
            "Owned",
            "// <auto-generated/>\n"
                + Components
                + """
                [Owns<Health>] public static class Healer;

                public partial class Outsider
                {
                    RefLookup<Health> lookup;
                    [Query] static void Walk(ref Health health) { }
                    [Writes(typeof(Health))] public virtual void Hurt(WorldEntity e) => e.Set(new Health());
                }
                """,
            []
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo([
                "TECS0051 Outsider.lookup",
                "TECS0051 Outsider.Walk",
                "TECS0056 Outsider.Hurt",
            ]);
    }

    [Test]
    public async Task An_index_from_the_end_a_range_and_a_list_pattern_are_checked_as_the_members_they_call()
    {
        var flagged = await Flagged(
            "Owned",
            Components
                + """
                [Owns<Health>] public static class Healer;

                public sealed class Slots(WorldEntity e)
                {
                    public int Length => 3;
                    [Writes(typeof(Health))] public int this[int i] { get => i; set => e.Set(new Health()); }
                    [Writes(typeof(Health))] public int Slice(int start, int length) { e.Set(new Health()); return start; }
                }

                public static class Outsider
                {
                    public static void FromEnd(Slots s) => s[^1] = 2;
                    public static int Range(Slots s) => s[..1];
                    public static bool Listed(Slots s) => s is [1, ..];
                    public static bool Sliced(Slots s) => s is [.. var rest];
                    public static bool Counted(Slots s) => s is [_, ..];
                }
                """,
            []
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo([
                "TECS0051 Outsider.FromEnd",
                "TECS0051 Outsider.Range",
                "TECS0051 Outsider.Listed",
                "TECS0051 Outsider.Sliced",
            ]);
    }

    [Test]
    public async Task A_generic_struct_holding_a_handle_of_its_type_parameter_is_checked_where_it_is_closed()
    {
        var flagged = await Flagged(
            "Owned",
            Components
                + """
                public readonly struct Table<T>(World w) where T : struct, IComponent
                {
                    readonly RefLookup<T> lookup = new(w);
                    [Writes] public void Put(Entity e, in T value) => lookup.Replace(e, value);
                    public void Leak(Entity e, in T value) => lookup.Replace(e, value);
                }

                public struct Pair<T>(World w) where T : struct, IComponent { Table<T> table = new(w); }

                public struct Ambient<T> where T : struct, IComponent
                {
                    RefLookup<T> lookup;
                    public static World World;
                    public Ambient() => lookup = new(World);
                }

                public class Kept<T> where T : struct, IComponent { RefLookup<T> lookup; }

                [Owns<Health>]
                public sealed class Healer
                {
                    Table<Health> table;
                    public static object Hold(World w) => new Pair<Health>(w);
                }

                public sealed class Outsider
                {
                    Table<Health> table;
                    Table<Gold> gold;
                    public static object Hold(World w) => new Pair<Health>(w);
                    public static object Pay(World w) => new Pair<Gold>(w);
                    public static object Open<T>(World w) where T : struct, IComponent => new Table<T>(w);
                    [Writes] public static object Marked<T>(World w) where T : struct, IComponent => new Table<T>(w);
                }
                """,
            []
        );

        await Assert
            .That(flagged)
            .IsEquivalentTo([
                "TECS0054 Table.Leak",
                "TECS0054 Ambient..ctor",
                "TECS0054 Kept.lookup",
                "TECS0051 Outsider.table",
                "TECS0051 Outsider.Hold",
                "TECS0054 Outsider.Open",
            ]);
    }

    [Test]
    public async Task An_open_write_of_a_shared_generic_this_assembly_holds_no_owner_of_is_refused()
    {
        var shared = Reference(
            "Shared",
            """
            using Tralys.Ecs;
            [assembly: ComponentAuthority("Server")]
            namespace App;
            [Component] public partial struct Hash<T> where T : struct { public int Value; }
            """
        );

        var flagged = await Flagged(
            "Server",
            """
            using Tralys.Ecs;
            using App;
            public static class Outsider
            {
                public static void Stamp<T>(WorldEntity e) where T : struct => e.Set(new Hash<T>());
            }
            """,
            [shared]
        );

        await Assert.That(flagged).IsEquivalentTo(["TECS0054 Outsider.Stamp"]);
    }

    [Test]
    public async Task Every_public_runtime_member_that_writes_a_component_is_marked()
    {
        var runtime = GeneratorHarness
            .Compile("Probe", "", [])
            .SourceModule.ReferencedAssemblySymbols.Single(a => a.Name == "Tralys.Ecs");

        await Assert.That(Unmarked(runtime.GlobalNamespace)).IsEmpty();
    }

    static IEnumerable<string> Unmarked(INamespaceOrTypeSymbol container)
    {
        foreach (var member in container.GetMembers())
        {
            if (member is INamespaceSymbol space)
            {
                foreach (var found in Unmarked(space))
                    yield return found;
            }
            else if (
                member is INamedTypeSymbol { DeclaredAccessibility: Accessibility.Public } type
            )
            {
                if (type.TypeKind == TypeKind.Interface)
                    continue;
                if (WritableHandle(type))
                {
                    if (
                        type.InstanceConstructors.Any(c =>
                            c.DeclaredAccessibility == Accessibility.Public
                            && !c.IsImplicitlyDeclared
                        ) && Mark(type) is null
                    )
                        yield return type.Name;
                    continue;
                }
                foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
                {
                    if (method.DeclaredAccessibility != Accessibility.Public || !Writes(method))
                        continue;
                    var mark = Mark(method);
                    if (mark is null)
                        yield return $"{type.Name}.{method.Name}";
                    else if (
                        method.Name is "Destroy" or "CancelDestroy" or "SetParent" or "ClearParent"
                        && method.TypeParameters.Length > 0
                        && !mark.NamedArguments.Any(a =>
                            a is { Key: "Lifetime", Value.Value: true }
                        )
                    )
                        yield return $"{type.Name}.{method.Name}<T> without Lifetime";
                }
                foreach (var found in Unmarked(type))
                    yield return found;
            }
        }
    }

    static AttributeData? Mark(ISymbol symbol) =>
        symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "WritesAttribute");

    static bool Writes(IMethodSymbol method)
    {
        if (
            WritableHandle(method.ReturnType)
            || method.ReturnsByRef && Component(method.ReturnType)
        )
            return true;
        if (NotOwnershipWrites.Contains(method.Name))
            return false;
        if (KeyedOrEdge(method) && (Structural(method) || Mutating(method)))
            return true;
        var components = method.TypeParameters.Where(Component).ToList();
        if (components.Count == 0)
            return (Structural(method) || method.ContainingType.Name == "World" && Mutating(method))
                && (
                    method.Parameters.Any(p => p.Type.Name is "ComponentDescriptor" or "Entity")
                    || method.ContainingType.Name is "WorldEntity" or "EntityBatch" or "World"
                );
        return method.Parameters.Any(p =>
                p.RefKind is RefKind.None or RefKind.In
                && components.Any(c => Unwrap(p.Type).Equals(c, SymbolEqualityComparer.Default))
            ) || Structural(method);
    }

    static bool WritableHandle(ITypeSymbol type) =>
        type
            is INamedTypeSymbol
            {
                Name: "ComponentEdit"
                    or "TrackedSpan"
                    or "OptionalRef"
                    or "RefLookup"
                    or "ColumnEdit"
                    or "SparseEdit"
                    or "RowEdit"
            }
        || type is INamedTypeSymbol { Name: "Span", TypeArguments: [var element] }
            && Component(element);

    static bool Component(ITypeSymbol type) =>
        type is ITypeParameterSymbol parameter
            ? parameter.ConstraintTypes.Any(c =>
                c.Name is "IComponent" or "IBundle"
                || c.AllInterfaces.Any(i => i.Name == "IComponent")
            )
            : type.AllInterfaces.Any(i => i.Name == "IComponent");

    static bool KeyedOrEdge(IMethodSymbol method)
    {
        IEnumerable<ITypeParameterSymbol> parameters = method.TypeParameters;
        for (var type = method.ContainingType; type is not null; type = type.ContainingType)
            parameters = parameters.Concat(type.TypeParameters);
        return parameters.Any(p =>
            p.ConstraintTypes.Any(c =>
                c.Name is "IRow" or "IRelation"
                || c.AllInterfaces.Any(i => i.Name is "IRow" or "IRelation")
            )
        );
    }

    static ITypeSymbol Unwrap(ITypeSymbol type) =>
        type
            is INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T
            } nullable
            ? nullable.TypeArguments[0]
            : type;

    static bool Structural(IMethodSymbol method) => HasEffect(method, StructuralFlag);

    static bool Mutating(IMethodSymbol method) => HasEffect(method, MutatesFlag);

    static bool HasEffect(IMethodSymbol method, int flag) =>
        method
            .GetAttributes()
            .Any(a =>
                a.AttributeClass?.Name == "EffectAttribute"
                && a.ConstructorArguments.FirstOrDefault().Value is int flags
                && (flags & flag) != 0
            );

    const int StructuralFlag = 1 << 2;

    const int MutatesFlag = 1 << 4;

    static readonly string[] NotOwnershipWrites =
    [
        "AdvanceVersion",
        "BeginSystemRun",
        "BindToCurrentThread",
        "Capture",
        "Create",
        "Owes",
        "Playback",
        "SetAttachment",
        "Snapshot",
        "TrimExcess",
        "Untracked",
        "OnRowAdd",
        "OnRowRemove",
        "OnRelation",
        "Batch",
        "Dispose",
        "VisitEntity",
    ];

    static MetadataReference Reference(
        string name,
        string source,
        params MetadataReference[] references
    )
    {
        var compilation = GeneratorHarness.Compile(name, source, references);
        var errors = compilation
            .GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join("\n", errors));
        return compilation.ToMetadataReference();
    }

    [Test]
    public async Task A_suppression_of_an_ownership_rule_is_refused()
    {
        var compilation = GeneratorHarness.Compile(
            "Suppressing",
            """
            using System.Diagnostics.CodeAnalysis;
            namespace App;
            public static class Writers
            {
                [SuppressMessage("Tralys.Ecs.Declarations", "TECS0051:Owned component written outside its owner")]
                public static void Owned() { }

                [UnconditionalSuppressMessage("Tralys.Ecs.Usage", "TECS0046")]
                public static void Other() { }

                [SuppressMessage(checkId: "TECS0052", category: "Tralys.Ecs.Declarations")]
                public static void Reordered() { }
            }
            """,
            []
        );
        var driver = CSharpGeneratorDriver
            .Create(new SuppressionGuard())
            .RunGenerators(compilation)
            .GetRunResult();

        await Assert
            .That(driver.Diagnostics.Select(d => d.Id))
            .IsEquivalentTo(["TECS0055", "TECS0055"]);
    }

    static async Task<ImmutableArray<string>> Flagged(
        string name,
        string source,
        MetadataReference[] references
    )
    {
        var (compilation, diagnostics) = await GeneratorHarness.Diagnose(
            name,
            source,
            references,
            new ComponentOwnershipAnalyzer()
        );
        return [.. diagnostics.Select(d => $"{d.Id} {Site(compilation, d)}")];
    }

    static string Site(Compilation compilation, Diagnostic diagnostic)
    {
        var tree = diagnostic.Location.SourceTree;
        if (tree is null)
            return "?";
        var model = compilation.GetSemanticModel(tree);
        var node = tree.GetRoot().FindNode(diagnostic.Location.SourceSpan);
        var declaration = node.AncestorsAndSelf()
            .FirstOrDefault(n =>
                n
                    is MemberDeclarationSyntax
                        and not (TypeDeclarationSyntax or BaseNamespaceDeclarationSyntax)
                        or VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax }
            );
        var member = declaration is null ? null : model.GetDeclaredSymbol(declaration);
        if (member is not null && member is not INamedTypeSymbol)
            return $"{member.ContainingType.Name}.{member.Name}";
        return node.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().First().Identifier.Text;
    }
}
