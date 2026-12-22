namespace Tralys.Ecs;

/// <summary>Reads the value indexes of <typeparamref name="T"/>. The generator binds a system's field of this type to the world of each
/// run, and adds one accessor per index, such as <c>lookup.ById()</c>.</summary>
public readonly struct IndexLookup<T>(World world)
    where T : struct, IComponent
{
    internal World World => world;
}
