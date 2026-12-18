namespace Tralys.Ecs.Generated;

/// <summary>Emitted by the generator: the components, tags, rows and relation types and <see cref="Entity"/> an assembly's types own, and
/// the types it declares that name their own authorities, read by the ownership analyzer across references.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class ComponentOwnershipManifestAttribute(string[] names) : Attribute
{
    /// <summary>The fully qualified name of each owned type.</summary>
    public string[] Names { get; } = names;

    /// <summary>The fully qualified name of each declared type that carries its own <see cref="ComponentAuthorityAttribute"/>.</summary>
    public string[] Shared { get; set; } = [];
}
