using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Cure.Analyzers
{
    /// <summary>
    /// EXPERIMENTAL (spike). Two ownership rules checked at compile time:
    /// CURE4001: a value passed to a [Consumes] parameter has moved and cannot be used afterwards.
    /// CURE4002: a task lambda must not mutate state it shares with the code that started it.
    /// Both are position-based and local to one member: they do not follow calls or aliases.
    /// Off by default. Turn on with: dotnet_diagnostic.CURE4001.severity = error (same for CURE4002).
    /// </summary>
    public static class OwnershipIds
    {
        public const string UseAfterMove = "CURE4001";
        public const string SharedMutableCapture = "CURE4002";
    }

    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class OwnershipAnalyzer : DiagnosticAnalyzer
    {
        private const string HelpBase = "https://example.invalid/cure/diagnostics#";

        private static readonly DiagnosticDescriptor UseAfterMove = new DiagnosticDescriptor(
            OwnershipIds.UseAfterMove, "Value used after it was moved",
            "'{0}' was moved into '{1}' and cannot be used afterwards; {2}",
            "Ownership", DiagnosticSeverity.Warning, isEnabledByDefault: false,
            helpLinkUri: HelpBase + OwnershipIds.UseAfterMove);

        private static readonly DiagnosticDescriptor SharedMutableCapture = new DiagnosticDescriptor(
            OwnershipIds.SharedMutableCapture, "Task mutates state shared with its creator",
            "The task started by '{1}' {2} '{0}', which is shared with the code that started it: this is a data race; pass the data in, return a result, or use a thread-safe type",
            "Ownership", DiagnosticSeverity.Warning, isEnabledByDefault: false,
            helpLinkUri: HelpBase + OwnershipIds.SharedMutableCapture);

        private static readonly ImmutableHashSet<string> UnsafeCollections = ImmutableHashSet.Create(
            "List", "Dictionary", "HashSet", "Queue", "Stack", "SortedDictionary", "SortedSet", "LinkedList");

        private static readonly ImmutableHashSet<string> MutatingMethods = ImmutableHashSet.Create(
            "Add", "AddRange", "Remove", "RemoveAt", "RemoveAll", "Clear", "Insert", "Enqueue", "Dequeue",
            "Push", "Pop", "TryAdd", "Sort", "Reverse", "AddFirst", "AddLast", "UnionWith", "ExceptWith");

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
            ImmutableArray.Create(UseAfterMove, SharedMutableCapture);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
        }

        private static void AnalyzeInvocation(OperationAnalysisContext context)
        {
            var invocation = (IInvocationOperation)context.Operation;
            var model = invocation.SemanticModel;
            if (model is null) return;

            foreach (var argument in invocation.Arguments)
            {
                if (argument.Parameter is null || !HasAttribute(argument.Parameter, "ConsumesAttribute")) continue;
                var value = argument.Value;
                while (value is IConversionOperation conversion) value = conversion.Operand;
                ISymbol? moved = value switch
                {
                    ILocalReferenceOperation local => local.Local,
                    IParameterReferenceOperation parameter => parameter.Parameter,
                    _ => null,
                };
                if (moved is not null) CheckUseAfterMove(context, model, invocation, moved);
            }

            if (IsTaskStart(invocation.TargetMethod))
                foreach (var argument in invocation.Arguments)
                {
                    var lambda = argument.Value.Syntax as AnonymousFunctionExpressionSyntax
                        ?? (argument.Value as IDelegateCreationOperation)?.Target.Syntax as AnonymousFunctionExpressionSyntax;
                    if (lambda is not null) CheckSharedMutation(context, model, invocation.TargetMethod, lambda);
                }
        }

        // ---- CURE4001 -------------------------------------------------------------------------

        private static void CheckUseAfterMove(OperationAnalysisContext context, SemanticModel model, IInvocationOperation invocation, ISymbol moved)
        {
            var move = invocation.Syntax;
            var body = EnclosingBody(move);
            if (body is null) return;
            string target = invocation.TargetMethod.Name;

            // Moved inside a loop while declared outside it: the second iteration uses a moved value.
            var loop = move.Ancestors().TakeWhile(n => n != body).FirstOrDefault(IsLoop);
            if (loop is not null && !DeclaredInside(moved, loop) && !AssignedIn(model, loop, moved, after: move.Span.End))
            {
                context.ReportDiagnostic(Diagnostic.Create(UseAfterMove, move.GetLocation(), moved.Name, target,
                    "the move is inside a loop, so the next iteration would use a moved value"));
                return;
            }

            foreach (var use in References(model, body, moved).Where(id => id.SpanStart > move.Span.End))
            {
                if (IsAssignmentTarget(use)) return; // a new value: ownership starts again
                if (InOtherBranch(move, use)) continue;
                context.ReportDiagnostic(Diagnostic.Create(UseAfterMove, use.GetLocation(), moved.Name, target,
                    "assign a new value first, or move a copy"));
                return; // one report per move is enough
            }
        }

        private static IEnumerable<IdentifierNameSyntax> References(SemanticModel model, SyntaxNode scope, ISymbol symbol) =>
            scope.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Where(id => id.Identifier.ValueText == symbol.Name
                    && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, symbol))
                .OrderBy(id => id.SpanStart);

        private static bool IsAssignmentTarget(IdentifierNameSyntax id) =>
            id.Parent is AssignmentExpressionSyntax assignment
            && assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) && assignment.Left == id;

        private static bool AssignedIn(SemanticModel model, SyntaxNode scope, ISymbol symbol, int after) =>
            References(model, scope, symbol).Any(id => id.SpanStart > after && IsAssignmentTarget(id));

        /// <summary>True when the move and the use sit in mutually exclusive branches of one 'if'.</summary>
        private static bool InOtherBranch(SyntaxNode move, SyntaxNode use)
        {
            foreach (var branch in move.Ancestors().OfType<IfStatementSyntax>())
                if (branch.Statement.Span.Contains(move.Span) && branch.Else is not null && branch.Else.Span.Contains(use.Span))
                    return true;
            return false;
        }

        private static bool DeclaredInside(ISymbol symbol, SyntaxNode node) =>
            symbol.DeclaringSyntaxReferences.Any(r => node.Span.Contains(r.Span));

        private static bool IsLoop(SyntaxNode node) =>
            node is ForStatementSyntax || node is ForEachStatementSyntax || node is WhileStatementSyntax || node is DoStatementSyntax;

        private static SyntaxNode? EnclosingBody(SyntaxNode node) =>
            node.Ancestors().FirstOrDefault(n => n is BaseMethodDeclarationSyntax || n is LocalFunctionStatementSyntax
                || n is AnonymousFunctionExpressionSyntax || n is AccessorDeclarationSyntax || n is CompilationUnitSyntax);

        // ---- CURE4002 -------------------------------------------------------------------------

        private static bool IsTaskStart(IMethodSymbol method) =>
            (method.Name == "Spawn" && method.ContainingType?.Name == "TaskScope")
            || (method.Name == "Run" && method.ContainingType?.Name == "Task"
                && method.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks")
            || HasAttribute(method, "StartsTaskAttribute");

        private static void CheckSharedMutation(OperationAnalysisContext context, SemanticModel model, IMethodSymbol start, AnonymousFunctionExpressionSyntax lambda)
        {
            var reported = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var id in lambda.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                var symbol = model.GetSymbolInfo(id).Symbol;
                if (!(symbol is ILocalSymbol || symbol is IParameterSymbol)) continue;
                if (DeclaredInside(symbol!, lambda)) continue; // the task's own variable

                string? how = null;
                if (IsWritten(id)) how = "writes to";
                else if (id.Parent is MemberAccessExpressionSyntax access && access.Expression == id
                    && access.Parent is InvocationExpressionSyntax
                    && MutatingMethods.Contains(access.Name.Identifier.ValueText)
                    && IsUnsafeCollection(TypeOf(symbol!)))
                    how = "changes the collection";
                else if (id.Parent is ElementAccessExpressionSyntax element && element.Expression == id
                    && element.Parent is AssignmentExpressionSyntax set && set.Left == element
                    && IsUnsafeCollection(TypeOf(symbol!)))
                    how = "changes the collection";

                if (how is not null && reported.Add(symbol!))
                    context.ReportDiagnostic(Diagnostic.Create(SharedMutableCapture, id.GetLocation(), symbol!.Name, start.Name, how));
            }
        }

        private static bool IsWritten(IdentifierNameSyntax id) => id.Parent switch
        {
            AssignmentExpressionSyntax assignment => assignment.Left == id,
            PrefixUnaryExpressionSyntax prefix => prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression),
            PostfixUnaryExpressionSyntax postfix => postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression),
            _ => false,
        };

        private static ITypeSymbol? TypeOf(ISymbol symbol) =>
            symbol is ILocalSymbol local ? local.Type : (symbol as IParameterSymbol)?.Type;

        private static bool IsUnsafeCollection(ITypeSymbol? type) =>
            type is INamedTypeSymbol named && UnsafeCollections.Contains(named.Name)
            && named.ContainingNamespace?.ToDisplayString() == "System.Collections.Generic";

        private static bool HasAttribute(ISymbol symbol, string name) =>
            symbol.GetAttributes().Any(a => a.AttributeClass?.Name == name);
    }
}
