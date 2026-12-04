using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Metadata;

enum DeclKind
{
    Component,
    Tag,
    Relation,
    Rows,
}

sealed record ContainerModel(string Keyword, string Name);

sealed record PassthroughModel(
    string Attribute,
    EquatableArray<string> Arguments,
    EquatableArray<string> Names
);

sealed record FieldModel(
    string Name,
    string Access,
    string Type,
    int Capture,
    EquatableArray<PassthroughModel> Passthrough
);

sealed record RefModel(string Access, string Type, string? Guard);

sealed record IndexModel(
    int Ordinal,
    int Kind,
    string Name,
    EquatableArray<string> Fields,
    string? KeyFrom,
    int OnConflict,
    bool PerParent,
    string KeyType,
    string KeyExpression,
    string? TryCall
);

sealed record TypeModel(
    string Namespace,
    EquatableArray<ContainerModel> Containers,
    string DeclarationName,
    string Keyword,
    string FullName,
    string DisplayName,
    bool IsGenericDefinition,
    DeclKind Kind,
    int Version,
    int Traits,
    int Storage,
    int RelationTraits,
    int OnTargetDestroyed,
    ulong Categories,
    EquatableArray<string> Aliases,
    EquatableArray<string> RequiresNames,
    EquatableArray<FieldModel> Fields,
    EquatableArray<RefModel> EntityRefs,
    EquatableArray<RefModel> BufferHandles,
    EquatableArray<IndexModel> Indexes,
    string AccessorVisibility,
    EquatableArray<PassthroughModel> Passthrough,
    string? KeyField,
    string? KeyType,
    ulong Layout,
    LocationInfo? Location,
    EquatableArray<Problem> Problems
)
{
    public bool CanEmit => Problems.Items.IsEmpty;

    public string? IndexAccessor => Indexes.Items.IsEmpty ? null : AccessorOwner + "Indexes";

    public string? RowsAccessor =>
        Kind == DeclKind.Rows && KeyType is not null && AccessorVisibility.Length > 0
            ? AccessorOwner + "RowsAccess"
            : null;

    string AccessorOwner =>
        string.Join("_", Containers.Items.Select(c => c.Name).Append(DeclarationName));
}

readonly record struct AccessorClaim(
    string Namespace,
    string Accessor,
    string DisplayName,
    LocationInfo? Location
)
{
    public static IEnumerable<AccessorClaim> Of(TypeModel model) =>
        model.CanEmit
            ? new[] { model.IndexAccessor, model.RowsAccessor }
                .OfType<string>()
                .Select(accessor => new AccessorClaim(
                    model.Namespace,
                    accessor,
                    model.DisplayName,
                    model.Location
                ))
            : [];
}

sealed record InstanceModel(
    string FullName,
    string DisplayName,
    int Version,
    TypeModel? Definition,
    EquatableArray<RefModel> EntityRefs,
    EquatableArray<RefModel> BufferHandles,
    ulong Layout,
    EquatableArray<Problem> Problems
);

sealed record BundleMember(string Argument, string Type, bool IsTag);

sealed record BundleModel(
    string Namespace,
    EquatableArray<ContainerModel> Containers,
    string DeclarationName,
    string Keyword,
    string FullName,
    EquatableArray<BundleMember> Members,
    EquatableArray<Problem> Problems
);

static class Traits
{
    public const int Tracked = 1 << 0;
    public const int Enableable = 1 << 1;
    public const int ReplaceOnly = 1 << 2;
    public const int Singleton = 1 << 3;
    public const int PropagateToAncestors = 1 << 4;
    public const int PropagateToRelationSources = 1 << 5;
    public const int InheritedTag = 1 << 6;
    public const int PresenceMask = 1 << 7;
    public const int ReverseKeyIndex = 1 << 8;
}
