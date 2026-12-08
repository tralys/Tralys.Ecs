namespace Tralys.Ecs.Tests;

[MetadataPassthrough, AttributeUsage(AttributeTargets.Struct)]
public sealed class TuningAttribute(float scale, long seed, double limit, int[] steps) : Attribute
{
    public float Scale => scale;
    public long Seed => seed;
    public double Limit => limit;
    public IReadOnlyList<int> Steps => steps;
}

[Component, Tuning(1.5f, 5L, double.PositiveInfinity, new[] { 1, 2 })]
public partial struct Tuned
{
    public int Level;
}

public sealed class PassthroughTests
{
    [Test]
    public async Task Passthrough_arguments_keep_the_types_of_their_parameters()
    {
        var arguments = TestWorlds.Registry.Get<Tuned>().Passthrough[0].Arguments;

        await Assert
            .That(arguments.OfType<object>().Select(argument => argument.GetType()))
            .IsEquivalentTo([typeof(float), typeof(long), typeof(double), typeof(int[])]);
    }
}
