using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Tralys.Ecs.Generators.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ComponentShapeAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [
            Diagnostics.UndeclaredComponent,
            Diagnostics.InvalidCapturePolicy,
            Diagnostics.InvalidDeclaration,
            Diagnostics.PartOutsideView,
        ];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (!Symbols.IsRuntime(start.Compilation.Assembly))
            {
                start.RegisterSymbolAction(Analyze, SymbolKind.NamedType);
                start.RegisterSyntaxNodeAction(CheckBaseList, SyntaxKind.BaseList);
            }
        });
    }

    static void Analyze(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        var location = type.Locations.FirstOrDefault() ?? Location.None;
        CheckViewParts(context, type, location);
        CheckCategory(context, type, location);
        if (Symbols.IsDeclared(type))
            return;
        CheckUndeclaredFields(context, type);

        if (
            type.TypeKind != TypeKind.Interface
            && type.AllInterfaces.FirstOrDefault(IsMarker) is { } marker
        )
            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.UndeclaredComponent,
                    location,
                    Symbols.Name(type),
                    marker.Name,
                    "declare it [Component], [Tag], [Relation] or [Rows] and let the generator add the interface"
                )
            );
    }

    static void CheckBaseList(SyntaxNodeAnalysisContext context)
    {
        var list = (BaseListSyntax)context.Node;
        if (
            list.Parent is not TypeDeclarationSyntax declaration
            || context.SemanticModel.GetDeclaredSymbol(declaration, context.CancellationToken)
                is not { } type
            || !Symbols.IsDeclared(type)
        )
            return;
        foreach (var entry in list.Types)
        {
            if (
                context.SemanticModel.GetTypeInfo(entry.Type, context.CancellationToken).Type
                    is INamedTypeSymbol { TypeKind: TypeKind.Interface } marker
                && IsMarker(marker)
            )
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.UndeclaredComponent,
                        entry.GetLocation(),
                        Symbols.Name(type),
                        marker.Name,
                        "drop it from the base list, since the generator adds it from the declaration and its options, such as [Tracked], [Enableable] or [Singleton]"
                    )
                );
        }
    }

    static bool IsMarker(INamedTypeSymbol contract) =>
        Symbols.InRuntime(contract)
        && (
            Symbols.Is(contract, Symbols.IDeclared)
            || Symbols.Implements(contract, Symbols.IDeclared)
        );

    static void CheckCategory(
        SymbolAnalysisContext context,
        INamedTypeSymbol type,
        Location location
    )
    {
        if (
            Symbols.Attribute(type, Symbols.ComponentCategory) is { } category
            && Symbols.Named(category, Symbols.Member.CategoryBit, 0) is var bit and (< 0 or > 63)
        )
            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.InvalidDeclaration,
                    location,
                    Symbols.Name(type),
                    $"sets [ComponentCategory] bit {bit}, outside 0..63, so no component carrying it would join the category; pick a bit from 0 to 63"
                )
            );
    }

    static void CheckViewParts(
        SymbolAnalysisContext context,
        INamedTypeSymbol type,
        Location location
    )
    {
        if (Symbols.Has(type, Symbols.View))
            return;
        foreach (var attribute in type.GetAttributes())
        {
            if (
                Symbols.IsAttribute(attribute, Symbols.Part)
                && attribute.AttributeClass is { TypeArguments.Length: 1 } part
            )
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.PartOutsideView,
                        attribute
                            .ApplicationSyntaxReference?.GetSyntax(context.CancellationToken)
                            .GetLocation()
                            ?? location,
                        Symbols.Name(part.TypeArguments[0]),
                        Symbols.Name(type)
                    )
                );
        }
    }

    static void CheckUndeclaredFields(SymbolAnalysisContext context, INamedTypeSymbol type)
    {
        foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
        {
            var declaration = field.AssociatedSymbol ?? field;
            var at = declaration.Locations.FirstOrDefault() ?? Location.None;
            if (
                Symbols.Attribute(field, Symbols.Capture) is { } capture
                && Symbols.EnumMember(capture.ConstructorArguments.FirstOrDefault()) is not null
            )
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.InvalidCapturePolicy,
                        at,
                        declaration.Name,
                        Symbols.Name(type),
                        "a capture policy applies only to fields of a declared component, row or relation, so here it has no effect"
                    )
                );
            if (Symbols.Has(field, Symbols.RowKey))
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.InvalidDeclaration,
                        at,
                        Symbols.Name(type),
                        $"marks '{declaration.Name}' [RowKey], which only a [Rows] struct reads; declare the type [Rows] or drop [RowKey]"
                    )
                );
        }
    }
}
