using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tralys.Ecs.Generators.CodeGen;
using Tralys.Ecs.Generators.Metadata;

namespace Tralys.Ecs.Generators.Bundles;

static class BundleEmitter
{
    public static BundleModel? Build(GeneratorAttributeSyntaxContext context)
    {
        if (
            context.TargetSymbol is not INamedTypeSymbol type
            || context.TargetNode is not TypeDeclarationSyntax syntax
        )
            return null;
        var problems = new List<Problem>();
        var location = LocationInfo.From(type.Locations.FirstOrDefault());
        var (containers, refused) = Symbols.Host(type, location);
        if (refused is { } problem)
            problems.Add(problem);

        var compilation = context.SemanticModel.Compilation;
        var accessors = new FieldAccessors(compilation, type);
        var members = new List<BundleMember>();
        var present = new HashSet<string>();
        var requirements = new List<(ITypeSymbol Member, ITypeSymbol Required)>();
        foreach (var stored in StoredFields.Of(type))
        {
            var field = stored.Symbol;
            if (Symbols.IsCapturedParameter(field))
                continue;
            var property = field.AssociatedSymbol as IPropertySymbol;
            if (field.AssociatedSymbol is not null && property is null)
                continue;
            var member = (ISymbol?)property ?? field;
            if (Symbols.Facts(field.Type) is null)
            {
                problems.Add(
                    new Problem(
                        Diagnostics.BundleFieldNotComponent,
                        LocationInfo.From(member.Locations.FirstOrDefault()),
                        member.Name,
                        Symbols.Name(type),
                        Symbols.Name(field.Type)
                    )
                );
                continue;
            }
            if (!present.Add(Symbols.Name(field.Type)))
            {
                problems.Add(
                    new Problem(
                        Diagnostics.InvalidDeclaration,
                        LocationInfo.From(member.Locations.FirstOrDefault()),
                        Symbols.Name(type),
                        $"holds '{Symbols.Name(field.Type)}' again in '{member.Name}', but an entity holds one of each type; keep one field of it"
                    )
                );
                continue;
            }
            var isTag = field.Type.GetAttributes().Any(a => Symbols.IsAttribute(a, Symbols.Tag));
            // An explicit implementation has no name of its own, and through its interface the bundle would be boxed.
            var accessor = property is { ExplicitInterfaceImplementations.IsEmpty: false }
                ? accessors.For(type, stored)
                : null;
            var name = "this." + Symbols.Identifier(member.Name);
            members.Add(
                new BundleMember(
                    accessor is { } of
                            ? $"in {of.Name}.Of(ref global::System.Runtime.CompilerServices.Unsafe.AsRef(in this))"
                        : property is null ? "in " + name
                        : name,
                    Symbols.Full(field.Type),
                    isTag,
                    accessor?.Declaration
                )
            );
            foreach (var attribute in field.Type.GetAttributes())
            {
                if (
                    Symbols.IsAttribute(attribute, Symbols.Requires)
                    && attribute.AttributeClass is { TypeArguments.Length: 1 } requirement
                )
                    requirements.Add((field.Type, requirement.TypeArguments[0]));
            }
        }
        foreach (var (member, required) in requirements)
        {
            if (!present.Contains(Symbols.Name(required)))
                problems.Add(
                    new Problem(
                        Diagnostics.BundleMissingRequirement,
                        location,
                        Symbols.Name(type),
                        Symbols.Name(member),
                        Symbols.Name(required)
                    )
                );
        }

        return new BundleModel(
            Symbols.Namespace(type),
            containers,
            Symbols.DeclarationName(type),
            Symbols.Keyword(syntax),
            Symbols.Full(type),
            new([.. members]),
            new([.. problems])
        );
    }

    public static string Emit(BundleModel model)
    {
        var writer = new CodeWriter();
        writer.Line(Source.Header);
        if (model.Namespace.Length > 0)
            writer.Line($"namespace {model.Namespace};");
        writer.Line();
        var scopes = new List<CodeWriter.Scope>();
        foreach (var container in model.Containers.Items)
            scopes.Add(writer.Block($"partial {container.Keyword} {container.Name}"));

        using (
            writer.Block(
                $"{Symbols.Partial(model.Keyword)} {model.DeclarationName} : global::Tralys.Ecs.IBundle"
            )
        )
        {
            using (
                writer.Block(
                    "static void global::Tralys.Ecs.IBundle.Describe(ref global::Tralys.Ecs.Generated.BundleShape shape)"
                )
            )
            {
                foreach (var member in model.Members.Items)
                    writer.Line($"shape.Add<{member.Type}>();");
            }
            writer.Line();
            using (
                writer.Block(
                    "readonly void global::Tralys.Ecs.IBundle.Write(ref global::Tralys.Ecs.Generated.BundleWriter writer)"
                )
            )
            {
                foreach (var member in model.Members.Items)
                {
                    if (!member.IsTag)
                        writer.Line($"writer.Write({member.Argument});");
                }
            }
            foreach (var member in model.Members.Items)
            {
                if (member.Accessor is { } accessor)
                    writer.Line(accessor);
            }
        }
        for (var i = scopes.Count - 1; i >= 0; i--)
            scopes[i].Dispose();
        return writer.ToString();
    }
}
