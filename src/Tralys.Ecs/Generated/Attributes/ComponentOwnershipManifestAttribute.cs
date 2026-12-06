namespace Tralys.Ecs.Generated;

/// <summary>Emitted by the generator: the components, tags and <see cref="Entity"/> an assembly's types own, read by the ownership analyzer
/// across references.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class ComponentOwnershipManifestAttribute(string[] names) : Attribute
{
    /// <summary>The fully qualified name of each owned type.</summary>
    public string[] Names { get; } = names;
}
