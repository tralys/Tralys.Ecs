namespace Tralys.Ecs.Generated;

/// <summary>Emitted by the generator: an assembly's public systems that name a set, with their sets, read across references by the
/// generator so a schedule over one of those sets requires them.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class SystemManifestAttribute(Type[] systems, Type[] sets) : Attribute
{
    /// <summary>Each public system declared in a set.</summary>
    public Type[] Systems { get; } = systems;

    /// <summary>The set of the system at the same position in <see cref="Systems"/>.</summary>
    public Type[] Sets { get; } = sets;
}
