using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Queries;

enum ParamKind
{
    Entity,
    In,
    Ref,
    Optional,
    OptionalRef,
    Commands,
    Context,
    World,
    Reader,
    Arg,
    Accumulator,
    Parent,
    Up,
}

// Names match the QueryDescBuilder methods the emitter calls.
enum TermKind
{
    Read,
    Write,
    Optional,
    OptionalWrite,
    With,
    Without,
    AnyOf,
    Changed,
}

enum ActArgKind
{
    Entity,
    WorldEntity,
    World,
    Arg,
}

sealed record ParamModel(
    string Name,
    ParamKind Kind,
    string Type,
    int Term,
    bool Sparse,
    string Modifier,
    string? Default = null,
    bool IsParams = false,
    string CallerInfo = ""
);

sealed record TermModel(string Type, TermKind Kind, int Group);

sealed record ActArgModel(ActArgKind Kind, string Name, string Modifier);

sealed record HostLookup(string Access, bool IsStatic);

sealed record QueryModel(
    string Namespace,
    EquatableArray<ContainerModel> Containers,
    string TypeKeyword,
    string TypeName,
    string FullName,
    string DisplayName,
    bool IsUnsafe,
    bool IsAnnotated,
    EquatableArray<string> TypeParameters,
    bool IsSystem,
    string Method,
    string Accessibility,
    bool IsStatic,
    bool Parallel,
    bool DepthOrdered,
    bool ReturnsBool,
    bool IsCollect,
    string Act,
    bool ActStatic,
    EquatableArray<ActArgModel> ActArgs,
    string? Accumulator,
    EquatableArray<ParamModel> Params,
    EquatableArray<TermModel> Terms,
    bool IncludePending,
    bool IncludeDetached,
    EquatableArray<HostLookup> Lookups,
    EquatableArray<Problem> Problems
)
{
    public bool CanEmit => Problems.Items.IsEmpty;

    public bool RunStatic => IsStatic && (!IsCollect || ActStatic);
}
