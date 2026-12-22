using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Metadata;

enum DeclKind
{
    Component,
    Tag,
    Relation,
    Rows,
}

sealed record PassthroughModel(
    string Attribute,
    EquatableArray<string> Arguments,
    EquatableArray<string> Names
);

/// <summary>One stored field. <paramref name="Type"/> is one element's type and <paramref name="Length"/> the elements it covers: a fixed
/// buffer's, or an inline array's when the declared type is one.</summary>
sealed record FieldModel(
    string Name,
    string Access,
    string Type,
    string TypeName,
    int Length,
    bool IsFixed,
    int Capture,
    EquatableArray<PassthroughModel> Passthrough,
    string? Accessor
);

/// <summary>A place inside a value. A null <paramref name="Access"/> emits -1 in its place; <paramref name="Root"/> is the buffer element
/// it is measured in, or null for the declared type itself.</summary>
sealed record RefModel(
    string? Access,
    string Type,
    string? Guard,
    EquatableArray<string> Accessors,
    string? HasValue = null,
    RootModel? Root = null
);

sealed record RootModel(string Name, string Type);

// Marks run against a value named v and a FieldBytes named bytes.
sealed record PaddingModel(
    string Type,
    EquatableArray<string> Marks,
    EquatableArray<string> Accessors
);

sealed record ElementPaddingModel(string Handle, PaddingModel Padding);

sealed record IndexModel(
    int Ordinal,
    int Kind,
    string Name,
    EquatableArray<string> Fields,
    string? KeyFrom,
    int OnConflict,
    bool PerParent,
    string KeyType,
    bool KeyMayBeNull,
    string KeyExpression,
    string? TryCall,
    bool KeyIsObsolete,
    EquatableArray<string> Order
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
    EquatableArray<RefModel> ReferencedFields,
    EquatableArray<IndexModel> Indexes,
    string AccessorVisibility,
    EquatableArray<PassthroughModel> Passthrough,
    string? KeyField,
    string? KeyType,
    int InlineLength,
    bool IsObsolete,
    ulong Layout,
    LocationInfo? Location,
    EquatableArray<Problem> Problems
)
{
    public PaddingModel? Padding { get; init; }

    public EquatableArray<ElementPaddingModel> ElementPaddings { get; init; }

    public bool CanEmit => !Problems.Items.Any(p => p.Blocks);

    public string? IndexAccessor => Indexes.Items.IsEmpty ? null : AccessorOwner + "Indexes";

    public string? RowsAccessor =>
        Kind == DeclKind.Rows && KeyType is not null && AccessorVisibility.Length > 0
            ? AccessorOwner + "RowsAccess"
            : null;

    public string IndexMethod(IndexModel index) => Stem + index.Name;

    public string RowsMethod => Symbols.RowsAccessor(Stem);

    string Stem => DeclarationName.TrimStart('@');

    string AccessorOwner =>
        string.Join("_", Containers.Items.Select(c => c.Name.TrimStart('@')).Append(Stem));
}

readonly record struct AccessorClaim(
    string Namespace,
    string Kind,
    string Accessor,
    string DisplayName,
    LocationInfo? Location
)
{
    public static IEnumerable<AccessorClaim> Of(TypeModel model)
    {
        if (!model.CanEmit)
            yield break;
        if (model.IndexAccessor is { } indexes)
        {
            yield return Claim(model, "accessor class", indexes);
            foreach (var index in model.Indexes.Items)
                yield return Claim(model, "index accessor", model.IndexMethod(index));
        }
        if (model.RowsAccessor is { } rows)
        {
            yield return Claim(model, "accessor class", rows);
            yield return Claim(model, "rows accessor", model.RowsMethod);
        }
    }

    static AccessorClaim Claim(TypeModel model, string kind, string accessor) =>
        new(model.Namespace, kind, accessor, model.DisplayName, model.Location);
}

sealed record InstanceModel(
    string FullName,
    string DisplayName,
    int Version,
    DeclKind Kind,
    EquatableArray<string> TypeArguments,
    EquatableArray<RefModel> EntityRefs,
    EquatableArray<RefModel> BufferHandles,
    EquatableArray<RefModel> ReferencedFields,
    ulong Layout,
    string? OwnDefinition,
    EquatableArray<Problem> Problems
)
{
    public PaddingModel? Padding { get; init; }

    public EquatableArray<ElementPaddingModel> ElementPaddings { get; init; }

    public bool CanEmit => !Problems.Items.Any(p => p.Blocks);
}

sealed record BundleMember(string Argument, string Type, bool IsTag, string? Accessor);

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
