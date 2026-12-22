using Tralys.Ecs.Generators.Analyzers;

namespace Tralys.Ecs.Generators.Tests;

public sealed class ReadonlyReceiverTests
{
    const string Cooldowns = """
        namespace App;
        public struct Gate
        {
            public int Deadline;
            public void Reset() => Deadline = 0;
            public readonly bool Open(int now) => now >= Deadline;
        }
        public struct Cooldowns { public Gate XpTick; }
        public sealed class Player
        {
            Cooldowns cooldowns;
            public ref readonly Cooldowns Cooldowns => ref cooldowns;
        }
        """;

    [Test]
    public async Task A_mutating_call_on_a_field_reached_through_a_ref_readonly_property_is_an_error()
    {
        var ids = await AnalyzerIds(
            "ReadonlyChainMutation",
            Cooldowns
                + """

                public static class Arm
                {
                    public static void XpTick(Player player) => player.Cooldowns.XpTick.Reset();
                }
                """
        );

        await Assert.That(ids).IsEquivalentTo(["TECS0046"]);
    }

    [Test]
    public async Task A_readonly_member_reached_through_the_same_chain_is_not_reported()
    {
        var ids = await AnalyzerIds(
            "ReadonlyChainRead",
            Cooldowns
                + """

                public static class Check
                {
                    public static bool XpTick(Player player) => player.Cooldowns.XpTick.Open(1);
                }
                """
        );

        await Assert.That(ids).IsEmpty();
    }

    [Test]
    [Arguments("readonly ref", false)]
    [Arguments("ref readonly", true)]
    public async Task A_ref_field_is_readonly_only_when_what_it_points_at_is(
        string field,
        bool lost
    )
    {
        var ids = await AnalyzerIds(
            "ReadonlyRefField",
            Cooldowns
                + $$"""

                public ref struct Cursor(ref Cooldowns cooldowns)
                {
                    {{field}} Cooldowns held = ref cooldowns;
                    public void Write() { held.XpTick.Reset(); }
                }
                """
        );

        await Assert.That(ids).IsEquivalentTo(lost ? ["TECS0046"] : Array.Empty<string>());
    }

    [Test]
    public async Task A_mutating_call_on_an_element_or_a_choice_of_readonly_references_is_an_error()
    {
        var ids = await AnalyzerIds(
            "ReadonlyElements",
            Cooldowns
                + """

                [System.Runtime.CompilerServices.InlineArray(4)]
                public struct Gates { Gate first; }

                public static class Arm
                {
                    public static void Element(in Gates gates) => gates[1].Reset();
                    public static void Last(System.ReadOnlySpan<Gate> gates) => gates[^1].Reset();
                    public static void Either(bool first, in Gate a, ref Gate b) =>
                        (first ? ref a : ref b).Reset();
                    public static void Own(ref Gates gates) => gates[1].Reset();
                }
                """
        );

        await Assert.That(ids).IsEquivalentTo(["TECS0046", "TECS0046", "TECS0046"]);
    }

    [Test]
    public async Task An_interface_call_through_an_in_struct_type_parameter_is_not_an_error_since_it_copies_for_a_readonly_struct_too()
    {
        var ids = await AnalyzerIds(
            "ReadonlyTypeParameter",
            """
            namespace App;
            public interface ITickable { void Tick(); }
            public static class Ticks
            {
                public static void Value<T>(in T item) where T : struct, ITickable => item.Tick();
            }
            """
        );

        await Assert.That(ids).IsEmpty();
    }

    static async Task<string[]> AnalyzerIds(string name, string source) =>
        [
            .. (
                await GeneratorHarness.Diagnose(name, source, [], new ReadonlyReceiverAnalyzer())
            ).Ids,
        ];
}
