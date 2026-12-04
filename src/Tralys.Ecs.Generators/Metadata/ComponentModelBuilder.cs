using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tralys.Ecs.Generators.CodeGen;
using Tralys.Ecs.Generators.Indexes;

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

    public static TypeModel Build(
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
        var fields = kind == DeclKind.Tag ? [] : Fields(type, location, problems);
        var walker = new LayoutWalker(compilation, type);
        if (kind != DeclKind.Tag)
            walker.Walk();
        problems.AddRange(walker.Problems);

        var indexes = new List<IndexModel>();
        var accessorVisibility =
            indexAttributes.Count == 0
                ? ""
                : IndexModelBuilder.Build(type, kind, generic, indexAttributes, indexes, problems);

        string? keyField = null;
        string? keyType = null;
        if (kind == DeclKind.Rows)
        {
            var key = type.GetMembers()
                .OfType<IFieldSymbol>()
                .FirstOrDefault(f =>
                    f.GetAttributes().Any(a => Symbols.IsAttribute(a, Symbols.RowKey))
                );
            keyField = key?.Name;
            keyType = key is null ? null : Symbols.Full(key.Type);
            if (key is null)
                problems.Add(new Problem(Diagnostics.RowsWithoutKey, location, Symbols.Name(type)));
            else if (key.IsReadOnly || key.AssociatedSymbol is not null)
                problems.Add(
                    Invalid(
                        location,
                        type,
                        $"marks '{key.AssociatedSymbol?.Name ?? key.Name}' [RowKey], but the generated RowKey setter assigns the key; make it a plain field that is not readonly"
                    )
                );
            else if (
                (traits & Traits.PresenceMask) != 0
                && PresenceMaskProblem(key.Type) is { } why
            )
                problems.Add(
                    new Problem(Diagnostics.PresenceMaskKey, location, Symbols.Name(type), why)
                );
            if (key is not null && !generic && !Symbols.InGenericType(type))
                accessorVisibility =
                    Symbols.Visibility(key.Type, Symbols.Visibility(type, "public")) ?? "";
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
            new([.. indexes]),
            accessorVisibility,
            new([.. passthrough]),
            keyField,
            keyType,
            LayoutKey.Of(type),
            location,
            new([.. problems])
        );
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

    static Problem Invalid(LocationInfo? location, INamedTypeSymbol type, string why) =>
        new(Diagnostics.InvalidDeclaration, location, Symbols.Name(type), why);

    static List<FieldModel> Fields(
        INamedTypeSymbol type,
        LocationInfo? location,
        List<Problem> problems
    )
    {
        var fields = new List<FieldModel>();
        foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
        {
            if (
                field.IsStatic
                || field.IsConst
                || field.AssociatedSymbol is not null
                || field.IsFixedSizeBuffer
            )
                continue;
            if (field.Type is IPointerTypeSymbol or IFunctionPointerTypeSymbol)
            {
                problems.Add(
                    Invalid(
                        location,
                        type,
                        $"holds the pointer field '{field.Name}', which generated metadata cannot describe; store it as nint"
                    )
                );
                continue;
            }
            var capture = 0;
            var uses = new List<PassthroughModel>();
            foreach (var attribute in field.GetAttributes())
            {
                if (Symbols.IsAttribute(attribute, Symbols.Capture))
                    capture = attribute.ConstructorArguments.FirstOrDefault().Value is int c
                        ? c
                        : 0;
                else if (Passthrough(attribute) is { } use)
                    uses.Add(use.Model);
            }
            fields.Add(
                new FieldModel(
                    field.Name,
                    "v." + Symbols.Identifier(field.Name),
                    field.Type is ITypeParameterSymbol p ? p.Name : Symbols.Full(field.Type),
                    capture,
                    new([.. uses])
                )
            );
        }
        return fields;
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
        var definition =
            declaring is not null && KindOf(declaring) is { } kind
                ? Build(compilation, open, "struct", declaring, kind) with
                {
                    KeyType = ClosedKeyType(closed),
                    Location = null,
                    Problems = default,
                }
                : null;
        if (definition is null)
            problems.Add(
                Invalid(
                    location,
                    closed,
                    "is named by [ComponentInstance], but its definition is not declared [Component], [Tag], [Relation] or [Rows]; declare it"
                )
            );
        else if (Symbols.Visibility(closed, "public") is null)
            problems.Add(Invalid(location, closed, NotVisible));

        var walker = new LayoutWalker(compilation, closed, compilation.Assembly, location);
        if (definition is { Kind: not DeclKind.Tag })
            walker.Walk();
        problems.AddRange(walker.Problems);

        return new InstanceModel(
            Symbols.Full(closed),
            Symbols.Name(closed),
            Symbols.Named(attribute, Symbols.Member.SchemaVersion, 1),
            definition,
            new([.. walker.EntityRefs]),
            new([.. walker.BufferHandles]),
            LayoutKey.Of(closed),
            new([.. problems])
        );
    }

    static string? ClosedKeyType(INamedTypeSymbol closed) =>
        closed
            .GetMembers()
            .OfType<IFieldSymbol>()
            .FirstOrDefault(f => f.GetAttributes().Any(a => Symbols.IsAttribute(a, Symbols.RowKey)))
            ?.Type
            is { } key
            ? Symbols.Full(key)
            : null;
}
