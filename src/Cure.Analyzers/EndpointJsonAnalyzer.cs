using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cure.Analyzers
{
    /// <summary>
    /// CURE3002: an endpoint returns (or reads as [FromBody]) a type that the generated JSON context
    /// does not contain. Such a project builds, runs under the JIT, and publishes, and then the
    /// NativeAOT binary answers 500 on every endpoint. The rule mirrors what 'cure json resolve'
    /// registers: every record that can be named from another file and a fixed list of built-in
    /// types, each with its array, List and IEnumerable forms, plus Dictionary&lt;string, string&gt;.
    /// Not covered: a value passed as 'object' to Results.Ok(...) and similar; 'cure smoke' is the net there.
    /// It runs only in projects that use CureApp, and recognises endpoints by method name.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class EndpointJsonAnalyzer : DiagnosticAnalyzer
    {
        public const string Id = "CURE3002";

        private static readonly DiagnosticDescriptor Rule = new DiagnosticDescriptor(
            Id,
            "Endpoint type is not in the generated JSON context",
            "'{0}' is {1} by this endpoint but is not in the generated JSON context, so the NativeAOT binary fails at run time; {2}",
            "Cure.Aot", DiagnosticSeverity.Error, isEnabledByDefault: true,
            description: "Cure registers every record (and its array, List and IEnumerable forms) for JSON source generation. Other types work under the JIT and fail in the NativeAOT binary.",
            helpLinkUri: "https://example.invalid/cure/diagnostics#" + Id);

        private static readonly ImmutableHashSet<string> MapMethods = ImmutableHashSet.Create(
            "MapGet", "MapPost", "MapPut", "MapDelete", "MapPatch", "MapMethods", "Map", "MapFallback");

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterCompilationStartAction(start =>
            {
                // Only projects on the Cure app model have the generated context.
                if (start.Compilation.GetTypeByMetadataName("CureApp") == null) return;
                start.RegisterSyntaxNodeAction(Analyze, SyntaxKind.InvocationExpression);
            });
        }

        private static void Analyze(SyntaxNodeAnalysisContext context)
        {
            var invocation = (InvocationExpressionSyntax)context.Node;
            if (!(invocation.Expression is MemberAccessExpressionSyntax member)) return;
            if (!MapMethods.Contains(member.Name.Identifier.ValueText)) return;

            foreach (var argument in invocation.ArgumentList.Arguments)
            {
                var expression = argument.Expression;
                IMethodSymbol? handler = null;
                if (expression is AnonymousFunctionExpressionSyntax)
                    handler = context.SemanticModel.GetSymbolInfo(expression, context.CancellationToken).Symbol as IMethodSymbol;
                else if (expression is IdentifierNameSyntax || expression is MemberAccessExpressionSyntax)
                {
                    var info = context.SemanticModel.GetSymbolInfo(expression, context.CancellationToken);
                    handler = info.Symbol as IMethodSymbol
                        ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] as IMethodSymbol : null);
                }
                if (handler == null) continue;

                if (!handler.ReturnsVoid)
                    Check(context, handler.ReturnType, "returned", expression.GetLocation(), context.Compilation);
                foreach (var parameter in handler.Parameters)
                {
                    if (!parameter.GetAttributes().Any(a => a.AttributeClass != null && a.AttributeClass.Name == "FromBodyAttribute")) continue;
                    var location = parameter.Locations.FirstOrDefault(l => l.IsInSource) ?? expression.GetLocation();
                    Check(context, parameter.Type, "read as the request body", location, context.Compilation);
                }
            }
        }

        private static void Check(SyntaxNodeAnalysisContext context, ITypeSymbol type, string role, Location location, Compilation compilation)
        {
            type = Unwrap(type);
            string? advice = Advice(type, compilation, allowCollection: true);
            if (advice == null) return;
            context.ReportDiagnostic(Diagnostic.Create(Rule, location,
                type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), role, advice));
        }

        /// <summary>Task&lt;T&gt;, ValueTask&lt;T&gt; and T? are transparent to the JSON writer.</summary>
        private static ITypeSymbol Unwrap(ITypeSymbol type)
        {
            while (type is INamedTypeSymbol named && named.TypeArguments.Length == 1
                   && (named.Name == "Task" || named.Name == "ValueTask" || named.Name == "Nullable"))
                type = named.TypeArguments[0];
            return type;
        }

        /// <summary>Null when the type is fine or not Cure's to judge; otherwise what to do about it.</summary>
        private static string? Advice(ITypeSymbol type, Compilation compilation, bool allowCollection)
        {
            if (type.IsAnonymousType)
                return "declare a record for this shape instead of an anonymous object";

            if (type is IArrayTypeSymbol array)
                return allowCollection && array.Rank == 1
                    ? Advice(array.ElementType, compilation, allowCollection: false)
                    : "return an array, List or IEnumerable of a record";

            if (!(type is INamedTypeSymbol named)) return null;

            // A result object writes its own response; what it carries (Ok<T>) still needs metadata.
            if (named.Name == "IResult" || named.AllInterfaces.Any(i => i.Name == "IResult"))
            {
                foreach (var carried in named.TypeArguments)
                {
                    var inner = Advice(Unwrap(carried), compilation, allowCollection: true);
                    if (inner != null) return inner;
                }
                return null;
            }

            if (named.IsGenericType)
            {
                bool inCollections = named.ContainingNamespace != null
                    && named.ContainingNamespace.ToDisplayString() == "System.Collections.Generic";
                if (allowCollection && inCollections && named.TypeArguments.Length == 1
                    && (named.Name == "List" || named.Name == "IEnumerable"))
                    return Advice(named.TypeArguments[0], compilation, allowCollection: false);
                if (allowCollection && inCollections && named.Name == "Dictionary"
                    && named.TypeArguments.All(a => a.SpecialType == SpecialType.System_String))
                    return null;
                return "return a record, or an array, List or IEnumerable of a record";
            }

            if (!IsFromSource(named, compilation))
                return IsBuiltIn(named) || named.Name == "Task" || named.Name == "ValueTask"
                    ? null
                    : "return it as a property of a record";

            if (!named.IsRecord)
                return named.TypeKind == TypeKind.Enum
                    ? "return it as a property of a record"
                    : "declare it as a record";
            if (!IsNameable(named))
                return "the record must be non-generic and not private, protected or file-local";
            return null;
        }

        private static bool IsFromSource(INamedTypeSymbol type, Compilation compilation) =>
            SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly);

        /// <summary>Same list as JsonContextWriter.BuiltIns.</summary>
        private static bool IsBuiltIn(INamedTypeSymbol type)
        {
            switch (type.SpecialType)
            {
                case SpecialType.System_String:
                case SpecialType.System_Boolean:
                case SpecialType.System_Int32:
                case SpecialType.System_Int64:
                case SpecialType.System_Double:
                case SpecialType.System_Decimal:
                case SpecialType.System_DateTime:
                    return true;
            }
            return (type.Name == "Guid" || type.Name == "DateTimeOffset")
                && type.ContainingNamespace != null && type.ContainingNamespace.ToDisplayString() == "System";
        }

        /// <summary>Same rule as JsonContextWriter.QualifiedName: the generated file must be able to name it.</summary>
        private static bool IsNameable(INamedTypeSymbol type)
        {
            for (INamedTypeSymbol? current = type; current != null; current = current.ContainingType)
            {
                if (current.IsGenericType || current.IsFileLocal) return false;
                if (current.DeclaredAccessibility != Accessibility.Public
                    && current.DeclaredAccessibility != Accessibility.Internal) return false;
            }
            return true;
        }
    }
}
