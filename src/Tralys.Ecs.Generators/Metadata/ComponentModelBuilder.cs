using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Metadata;

static class ComponentModelBuilder
{
    public static TypeModel? Build(GeneratorAttributeSyntaxContext context, DeclKind kind)
    {
        if (
            context.TargetSymbol is not INamedTypeSymbol type
            || context.TargetNode is not TypeDeclarationSyntax syntax
            || type.GetAttributes().Select(KindOf).FirstOrDefault(k => k is not null) != kind
        )
            return null;
        return Build(
            context.SemanticModel.Compilation,
            type,
            Symbols.Keyword(syntax),
            context.Attributes[0],
            kind
        );
    }

    static DeclKind? KindOf(AttributeData attribute) =>
        Symbols.IsAttribute(attribute, Symbols.Component) ? DeclKind.Component
        : Symbols.IsAttribute(attribute, Symbols.Tag) ? DeclKind.Tag
        : Symbols.IsAttribute(attribute, Symbols.Relation) ? DeclKind.Relation
        : Symbols.IsAttribute(attribute, Symbols.Rows) ? DeclKind.Rows
        : null;

    static TypeModel Build(
        Compilation compilation,
        INamedTypeSymbol type,
        string keyword,
        AttributeData declaring,
        DeclKind kind
    )
    {
        var problems = new List<Problem>();
        var location = LocationInfo.From(type.Locations.FirstOrDefault());
        var (containers, notPartial) = Symbols.Containers(type);
        if (!Symbols.IsPartial(type) || notPartial is not null)
            problems.Add(
                new Problem(Diagnostics.NotPartial, location, Symbols.Name(notPartial ?? type))
            );

        var generic = type.TypeParameters.Length > 0 || Symbols.InGenericType(type);
        if (type.GetAttributes().Count(a => KindOf(a) is not null) > 1)
            problems.Add(
                new Problem(Diagnostics.MultipleDeclarations, location, Symbols.Name(type))
            );
        if (!generic && Symbols.Visibility(type, "public") is null)
            problems.Add(Invalid(location, type, NotVisible));

        var facts = Symbols.Declaration(type);
        if (facts.IsReplaceOnly && facts.Propagates)
            problems.Add(
                new Problem(
                    Diagnostics.ReplaceOnlyPropagates,
                    location,
                    Symbols.Name(type),
                    Blocks: false
                )
            );
        if (TraitConflict(facts) is { } conflict)
            problems.Add(Invalid(location, type, conflict) with { Blocks = false });
        var traits = 0;
        if (facts.IsTracked)
            traits |= Traits.Tracked;
        if (facts.IsEnableable)
            traits |= Traits.Enableable;
        if (facts.IsReplaceOnly)
            traits |= Traits.ReplaceOnly;
        if (facts.IsSingleton)
            traits |= Traits.Singleton;
        if (facts.ToAncestors)
            traits |= Traits.PropagateToAncestors;
        if (facts.ToRelationSources)
            traits |= Traits.PropagateToRelationSources;
        var storage = facts.Storage;
        var relationTraits = 0;
        var onTargetDestroyed = 0;
        ulong categories = 0;
        var aliases = new List<string>();
        var requires = new List<string>();
        var indexAttributes = new List<AttributeData>();
        var passthrough = new List<PassthroughModel>();

        if (kind == DeclKind.Tag && facts.IsInherited)
            traits |= Traits.InheritedTag;
        if (kind == DeclKind.Rows)
        {
            if (Symbols.Named(declaring, Symbols.Member.PresenceMask, false))
                traits |= Traits.PresenceMask;
            if (Symbols.Named(declaring, Symbols.Member.ReverseKeyIndex, false))
                traits |= Traits.ReverseKeyIndex;
        }
        if (kind == DeclKind.Relation)
        {
            relationTraits = Symbols.Named(declaring, Symbols.Member.RelationTraits, 0);
            onTargetDestroyed = Symbols.Named(declaring, Symbols.Member.OnTargetDestroyed, 0);
        }

        foreach (var attribute in type.GetAttributes())
        {
            if (Symbols.IsAttribute(attribute, Symbols.Alias))
            {
                if (attribute.ConstructorArguments.FirstOrDefault().Value is string alias)
                    aliases.Add(alias);
            }
            else if (Symbols.IsAttribute(attribute, Symbols.Requires))
            {
                if (attribute.AttributeClass is { TypeArguments.Length: 1 } requirement)
                    requires.Add(Symbols.Name(requirement.TypeArguments[0]));
            }
            else if (Symbols.IndexKindOf(attribute) is not null)
                indexAttributes.Add(attribute);
            else if (Passthrough(attribute) is { } use)
            {
                passthrough.Add(use.Model);
                if (use.CategoryBit is { } bit && bit is >= 0 and < 64)
                    categories |= 1UL << bit;
            }
        }

        if (generic && aliases.Count > 0)
            problems.Add(
                Invalid(
                    location,
                    type,
                    "carries [Alias] but is generic, so each of its closed instances would claim the same former name; drop [Alias]"
                )
            );
        if (kind == DeclKind.Tag)
        {
            foreach (var field in StoredFields.Of(type))
                problems.Add(
                    Invalid(
                        location,
                        type,
                        $"is a tag, which stores no value, but holds the instance field '{field.Name}'; declare it [Component] or drop the field"
                    )
                );
        }
        if (!facts.IsRows)
        {
            foreach (var key in StoredFields.RowKeys(type))
                problems.Add(
                    Invalid(
                        At(key) ?? location,
                        type,
                        $"marks '{key.Name}' [RowKey], which only a [Rows] struct reads; declare the type [Rows] or drop [RowKey]"
                    ) with
                    {
                        Blocks = false,
                    }
                );
        }
        CapturePolicies(type, location, problems);
        foreach (var attribute in type.GetAttributes())
            Unnameable(attribute, location, type, problems);
        var inline = kind == DeclKind.Tag ? null : StoredFields.InlineArray(type);
        var accessors = new FieldAccessors(compilation, type);
        var fields =
            kind == DeclKind.Tag
                ? []
                : Fields(type, inline?.Length ?? 1, accessors, location, problems);
        var walker = new LayoutWalker(compilation, type, accessors);
        if (kind != DeclKind.Tag)
            walker.Walk();
        problems.AddRange(walker.Problems.Distinct());

        var indexes = new List<IndexModel>();
        var accessorVisibility =
            indexAttributes.Count == 0
                ? ""
                : IndexModelBuilder.Build(type, kind, generic, indexAttributes, indexes, problems);

        var obsolete =
            Symbols.Mentions(type, Symbols.IsObsoleteError) || indexes.Exists(i => i.KeyIsObsolete);
        string? keyField = null;
        string? keyType = null;
        if (kind == DeclKind.Rows)
        {
            var keys = StoredFields.RowKeys(type).ToList();
            var key = keys.Count > 0 ? keys[0].Symbol : null;
            keyField = key?.Name;
            keyType = key is null ? null : Symbols.Full(key.Type);
            if (key is null)
                problems.Add(new Problem(Diagnostics.RowsWithoutKey, location, Symbols.Name(type)));
            else if (keys.Count > 1)
                problems.Add(
                    Invalid(
                        location,
                        type,
                        $"marks {string.Join(", ", keys.Select(k => $"'{k.Name}'"))} [RowKey], but a row has one key; keep [RowKey] on one field"
                    )
                );
            else if (key.IsStatic)
                problems.Add(
                    Invalid(
                        location,
                        type,
                        $"marks the static field '{key.Name}' [RowKey], but each row holds its own key; make it an instance field"
                    )
                );
            else if (keys[0].IsFixed)
                problems.Add(
                    Invalid(
                        location,
                        type,
                        $"marks the fixed buffer '{key.Name}' [RowKey], but a buffer has no value to compare; make the key a plain field"
                    )
                );
            else if (key.IsReadOnly || keys[0].IsUnspeakable)
                problems.Add(
                    Invalid(
                        location,
                        type,
                        $"marks '{keys[0].Name}' [RowKey], but the generated RowKey setter assigns the key; make it a plain field that is not readonly"
                    )
                );
            else if (
                (traits & Traits.PresenceMask) != 0
                && PresenceMaskProblem(key.Type) is { } why
            )
                problems.Add(
                    new Problem(Diagnostics.PresenceMaskKey, location, Symbols.Name(type), why)
                );
            if (key is not null && !generic && Symbols.Visibility(key.Type, "public") is null)
                problems.Add(Invalid(location, type, KeyNotVisible(key.Type)));
            if (key is not null && !generic && !Symbols.InGenericType(type))
                accessorVisibility =
                    Symbols.Visibility(key.Type, Symbols.Visibility(type, "public")) ?? "";
            obsolete |= key is not null && Symbols.Mentions(key.Type, Symbols.IsObsoleteError);
        }

        return new TypeModel(
            Symbols.Namespace(type),
            containers,
            Symbols.DeclarationName(type),
            keyword,
            Symbols.Full(type),
            Symbols.Name(type),
            generic,
            kind,
            Symbols.Named(declaring, Symbols.Member.SchemaVersion, 1),
            traits,
            storage,
            relationTraits,
            onTargetDestroyed,
            categories,
            new([.. aliases]),
            new([.. requires]),
            new([.. fields]),
            new([.. walker.EntityRefs]),
            new([.. walker.BufferHandles]),
            new([.. walker.ReferencedFields]),
            new([.. indexes]),
            accessorVisibility,
            new([.. passthrough]),
            keyField,
            keyType,
            inline?.Length ?? 0,
            obsolete,
            generic ? 0 : LayoutKey.Of(type, compilation.Assembly),
            location,
            new([.. problems])
        )
        {
            Padding =
                generic || kind == DeclKind.Tag
                    ? null
                    : PaddingWalker.Of(compilation, type, type, accessors),
            ElementPaddings = generic
                ? default
                : new([.. PaddingWalker.OfElements(compilation, type, type, accessors)]),
        };
    }

    static string? PresenceMaskProblem(ITypeSymbol key)
    {
        if (key is ITypeParameterSymbol)
            return null;
        if (key is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumeration)
        {
            foreach (var member in enumeration.GetMembers().OfType<IFieldSymbol>())
            {
                if (
                    member.HasConstantValue
                    && Convert.ToDecimal(member.ConstantValue) is < 0 or > 63
                )
                    return $"'{member.Name}' is {member.ConstantValue}";
            }
            return null;
        }
        return
            key.SpecialType
                is SpecialType.System_Byte
                    or SpecialType.System_SByte
                    or SpecialType.System_Int16
                    or SpecialType.System_UInt16
                    or SpecialType.System_Int32
                    or SpecialType.System_UInt32
                    or SpecialType.System_Int64
                    or SpecialType.System_UInt64
            ? null
            : $"'{Symbols.Name(key)}' is neither";
    }

    const string NotVisible =
        "is not visible to the generated EcsModule; make it, and each type it is nested in, public or internal and not file-local";

    static string KeyNotVisible(ITypeSymbol key) =>
        $"has a row key of type '{Symbols.Name(key)}', which is not visible to the generated EcsModule; make that type, and each type it is nested in, public or internal and not file-local";

    static Problem Invalid(LocationInfo? location, INamedTypeSymbol type, string why) =>
        new(Diagnostics.InvalidDeclaration, location, Symbols.Name(type), why);

    static LocationInfo? At(StoredField field) =>
        LocationInfo.From(field.Declaration.Locations.FirstOrDefault());

    static string? TraitConflict(ComponentFacts facts) =>
        facts.IsEnableable && facts.IsSparse
            ? "is enableable and sparse, but a sparse set has no per-row enable bit; drop [Enableable] or [Storage(StorageKind.Sparse)]"
        : facts.Propagates && (facts.IsRows || facts.IsRelation)
            ? $"has [PropagateChanges], which only a component's writes raise; drop it from the {(facts.IsRows ? "rows" : "relation")} type"
        : (facts.IsRows || facts.IsRelation) && ComponentOnly(facts) is { } option
            ? $"has {option}, which a {(facts.IsRows ? "rows" : "relation")} type ignores; drop it"
        : facts.IsTag && facts.IsReplaceOnly
            ? "is [ReplaceOnly], but a tag has no value to replace; drop [ReplaceOnly]"
        : facts.Propagates && !(facts.ToAncestors || facts.ToRelationSources)
            ? "has [PropagateChanges] with no direction; set ToAncestors, ToRelationSources or both"
        : facts.IsTag && facts.IsInherited && !facts.IsEnableable
            ? "sets Inherited, which only an enableable tag uses; add [Enableable] or drop Inherited"
        : facts.IsTag && facts.Propagates && !facts.IsEnableable
            ? "has [PropagateChanges], but adding a tag that is not enableable writes nothing to raise from; add [Enableable] or drop [PropagateChanges]"
        : facts.IsTracked && (facts.IsRelation || (facts.IsTag && !facts.IsEnableable))
            ? "is [Tracked], but a relation, a sparse tag or a tag that is not enableable has no change stamps; drop [Tracked] and watch it with Relation or Presence"
        : null;

    static string? ComponentOnly(ComponentFacts facts) =>
        facts.IsEnableable ? "[Enableable]"
        : facts.IsSingleton ? "[Singleton]"
        : facts.IsReplaceOnly ? "[ReplaceOnly]"
        : facts.IsSparse ? "[Storage(StorageKind.Sparse)]"
        : facts.HasRequirements ? "[Requires<T>]"
        : null;

    static void CapturePolicies(
        INamedTypeSymbol type,
        LocationInfo? location,
        List<Problem> problems
    )
    {
        foreach (var field in StoredFields.Of(type))
        {
            if (field.PolicyName is not { } policy)
                continue;
            var why =
                field.IsFixed
                    ? "a fixed buffer cannot carry a capture policy; wrap it in an inline array"
                : policy != Symbols.Member.Copy && field.IsRowKey
                    ? "a row key must be captured as it is, or restored rows would collide"
                : policy == Symbols.Member.Rebase && !field.Symbol.Type.IsUnmanagedType
                    ? "a Rebase field must be unmanaged, since the rebaser rewrites its bytes"
                : null;
            if (why is not null)
                problems.Add(
                    new Problem(
                        Diagnostics.InvalidCapturePolicy,
                        At(field) ?? location,
                        field.Name,
                        Symbols.Name(type),
                        why,
                        Blocks: false
                    )
                );
        }
    }

    static List<FieldModel> Fields(
        INamedTypeSymbol type,
        int inlineLength,
        FieldAccessors accessors,
        LocationInfo? location,
        List<Problem> problems
    )
    {
        var fields = new List<FieldModel>();
        var parameters = Symbols.Nesting(type).SelectMany(t => t.TypeParameters).ToList();
        foreach (var field in StoredFields.Of(type))
        {
            var uses = new List<PassthroughModel>();
            foreach (var attribute in field.Symbol.GetAttributes())
            {
                Unnameable(attribute, location, type, problems);
                if (Passthrough(attribute) is { } use)
                    uses.Add(use.Model);
            }
            var name = field.Name;
            if (field.IsPointer && !field.IsFixed)
            {
                problems.Add(
                    Invalid(
                        location,
                        type,
                        $"holds pointers in the field '{name}', which generated metadata cannot describe; store each as nint"
                    )
                );
                continue;
            }
            var stored =
                field.IsFixed && field.Symbol.Type is IPointerTypeSymbol buffer
                    ? buffer.PointedAtType
                    : field.Symbol.Type;
            var access = "v." + Symbols.Identifier(name) + (field.IsFixed ? "[0]" : "");
            string? accessor = null;
            if (field.IsUnspeakable && accessors.For(type, field) is { } of)
            {
                access = of.Name + ".Of(ref v)";
                accessor = of.Declaration;
            }
            fields.Add(
                new FieldModel(
                    name,
                    access,
                    stored is ITypeParameterSymbol p
                        ? Symbols.Identifier(p.Name)
                        : Symbols.Full(stored),
                    field.IsFixed
                        ? Symbols.StringLiteral(
                            $"fixed {Symbols.Full(stored)}[{field.Symbol.FixedSize}]"
                        )
                        : TypeName(stored, parameters),
                    field.IsFixed ? field.Symbol.FixedSize : inlineLength,
                    field.IsFixed,
                    field.Policy,
                    new([.. uses]),
                    accessor
                )
            );
        }
        return fields;
    }

    static string TypeName(ITypeSymbol type, List<ITypeParameterSymbol> parameters)
    {
        var parts = new List<string>();
        var text = new StringBuilder();
        foreach (var part in type.ToDisplayParts(SymbolDisplayFormat.FullyQualifiedFormat))
        {
            var at = part.Symbol is ITypeParameterSymbol parameter
                ? parameters.FindIndex(p => SymbolEqualityComparer.Default.Equals(p, parameter))
                : -1;
            if (at < 0)
            {
                text.Append(part);
                continue;
            }
            if (text.Length > 0)
                parts.Add(Symbols.StringLiteral(text.ToString()));
            text.Clear();
            parts.Add($"typeArguments[{at}]");
        }
        if (text.Length > 0 || parts.Count == 0)
            parts.Add(Symbols.StringLiteral(text.ToString()));
        return string.Join(" + ", parts);
    }

    static void Unnameable(
        AttributeData attribute,
        LocationInfo? location,
        INamedTypeSymbol type,
        List<Problem> problems
    )
    {
        if (Passthrough(attribute) is not { } use)
            return;
        foreach (
            var argument in attribute.ConstructorArguments.Concat(
                attribute.NamedArguments.Select(pair => pair.Value)
            )
        )
        {
            if (FileLocal(argument) is { } local)
                problems.Add(
                    Invalid(
                        location,
                        type,
                        $"passes the file-local type '{Symbols.Name(local)}' to [{use.Model.Attribute}], which generated metadata cannot name; drop 'file' from it"
                    )
                );
        }
    }

    static ITypeSymbol? FileLocal(TypedConstant argument)
    {
        if (argument.IsNull)
            return null;
        if (argument.Kind == TypedConstantKind.Array)
        {
            foreach (var value in argument.Values)
            {
                if (FileLocal(value) is { } local)
                    return local;
            }
        }
        var named =
            argument.Kind == TypedConstantKind.Type ? argument.Value as ITypeSymbol : argument.Type;
        return named is not null && Symbols.Mentions(named, t => t.IsFileLocal) ? named : null;
    }

    static (PassthroughModel Model, int? CategoryBit)? Passthrough(AttributeData attribute)
    {
        var cls = attribute.AttributeClass;
        if (cls is null)
            return null;
        int? categoryBit = null;
        var recorded = false;
        foreach (var meta in cls.GetAttributes())
        {
            if (Symbols.IsAttribute(meta, Symbols.ComponentCategory))
            {
                categoryBit = Symbols.Named(meta, Symbols.Member.CategoryBit, 0);
                recorded = true;
            }
            else if (Symbols.IsAttribute(meta, Symbols.MetadataPassthrough))
                recorded = true;
        }
        if (!recorded)
            return null;

        var arguments = new List<string>();
        var names = new List<string>();
        foreach (var argument in attribute.ConstructorArguments)
        {
            arguments.Add(Symbols.Literal(argument));
            names.Add("");
        }
        foreach (var pair in attribute.NamedArguments)
        {
            arguments.Add(Symbols.Literal(pair.Value));
            names.Add(pair.Key);
        }
        return (
            new PassthroughModel(Symbols.Name(cls), new([.. arguments]), new([.. names])),
            categoryBit
        );
    }

    public static InstanceModel? Instance(Compilation compilation, AttributeData attribute)
    {
        if (attribute.AttributeClass?.TypeArguments.FirstOrDefault() is not INamedTypeSymbol closed)
            return null;
        var problems = new List<Problem>();
        var location = LocationInfo.From(
            attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation()
        );
        var open = closed.OriginalDefinition;
        var declaring = open.GetAttributes().FirstOrDefault(a => KindOf(a) is not null);
        var kind = declaring is null ? null : KindOf(declaring);
        var own = SymbolEqualityComparer.Default.Equals(
            open.ContainingAssembly,
            compilation.Assembly
        );
        if (declaring is null || kind is null)
            problems.Add(
                Invalid(
                    location,
                    closed,
                    "is named by [ComponentInstance], but its definition is not declared [Component], [Tag], [Relation] or [Rows]; declare it"
                )
            );
        else if (
            !own
            && !open.GetMembers(ModuleEmitter.InfoName)
                .OfType<IMethodSymbol>()
                .Any(info => info.Parameters.Length == ModuleEmitter.InfoArity)
        )
            problems.Add(
                new Problem(
                    Diagnostics.UnpublishedDefinition,
                    location,
                    Symbols.Name(closed),
                    open.ContainingAssembly.Name
                )
            );
        else if (Symbols.Visibility(closed, "public") is null)
            problems.Add(Invalid(location, closed, NotVisible));
        else if (
            kind == DeclKind.Rows
            && Symbols.Named(declaring, Symbols.Member.PresenceMask, false)
            && KeyOf(closed, own) is { } key
            && PresenceMaskProblem(key) is { } why
        )
            problems.Add(
                new Problem(Diagnostics.PresenceMaskKey, location, Symbols.Name(closed), why)
            );

        var accessors = new FieldAccessors(compilation, compilation.Assembly);
        var walker = new LayoutWalker(
            compilation,
            closed,
            accessors,
            compilation.Assembly,
            location
        );
        if (kind is not (null or DeclKind.Tag))
            walker.Walk();
        problems.AddRange(walker.Problems.Distinct());

        return new InstanceModel(
            Symbols.Full(closed),
            Symbols.Name(closed),
            Symbols.Named(
                attribute,
                Symbols.Member.SchemaVersion,
                declaring is null ? 1 : Symbols.Named(declaring, Symbols.Member.SchemaVersion, 1)
            ),
            kind ?? DeclKind.Component,
            new([.. Symbols.Nesting(closed).SelectMany(t => t.TypeArguments).Select(Symbols.Full)]),
            new([.. walker.EntityRefs]),
            new([.. walker.BufferHandles]),
            new([.. walker.ReferencedFields]),
            LayoutKey.Of(closed, compilation.Assembly),
            own ? Symbols.Full(open) : null,
            new([.. problems])
        )
        {
            Padding = kind is null or DeclKind.Tag
                ? null
                : PaddingWalker.Of(compilation, closed, compilation.Assembly, accessors),
            ElementPaddings = new([
                .. PaddingWalker.OfElements(compilation, closed, compilation.Assembly, accessors),
            ]),
        };
    }

    // This run emits an own definition's IRow<TKey>, so the compilation it reads does not carry one yet.
    static ITypeSymbol? KeyOf(INamedTypeSymbol closed, bool own) =>
        own
            ? StoredFields.RowKeys(closed).Select(f => f.Symbol.Type).FirstOrDefault()
            : closed
                .AllInterfaces.FirstOrDefault(i => Symbols.Is(i, Symbols.KeyedRow))
                ?.TypeArguments[0];
}
