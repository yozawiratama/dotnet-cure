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
    /// EXPERIMENTAL. Ownership rules checked at compile time:
    /// CURE4001: a value passed to a [Consumes] parameter has moved and cannot be used afterwards.
    /// CURE4002: a task lambda must not mutate state it shares with the code that started it.
    /// CURE4003: a value cannot be used after Dispose() was called on it.
    /// A move is followed through calls: a method that hands its parameter to a [Consumes]
    /// parameter consumes it too, to any depth, as long as its source is in the same project.
    /// Other names for the same value (var c = b;) and fields of 'this' are followed inside one member.
    /// Not followed: a field moved in one member and used in another, values reached through
    /// properties or collections, and methods whose source is in another assembly (use [Consumes] there).
    /// Position-based: branches are understood for if/else and early exits, not in general.
    /// Off by default. Turn on with: dotnet_diagnostic.CURE4001.severity = error (same for the others).
    /// </summary>
    public static class OwnershipIds
    {
        public const string UseAfterMove = "CURE4001";
        public const string SharedMutableCapture = "CURE4002";
        public const string UseAfterDispose = "CURE4003";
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

        private static readonly DiagnosticDescriptor UseAfterDispose = new DiagnosticDescriptor(
            OwnershipIds.UseAfterDispose, "Value used after it was disposed",
            "'{0}' was disposed by '{1}' and cannot be used afterwards; {2}",
            "Ownership", DiagnosticSeverity.Warning, isEnabledByDefault: false,
            helpLinkUri: HelpBase + OwnershipIds.UseAfterDispose);

        private static readonly ImmutableHashSet<string> UnsafeCollections = ImmutableHashSet.Create(
            "List", "Dictionary", "HashSet", "Queue", "Stack", "SortedDictionary", "SortedSet", "LinkedList");

        private static readonly ImmutableHashSet<string> MutatingMethods = ImmutableHashSet.Create(
            "Add", "AddRange", "Remove", "RemoveAt", "RemoveAll", "Clear", "Insert", "Enqueue", "Dequeue",
            "Push", "Pop", "TryAdd", "Sort", "Reverse", "AddFirst", "AddLast", "UnionWith", "ExceptWith");

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
            ImmutableArray.Create(UseAfterMove, SharedMutableCapture, UseAfterDispose);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
            context.RegisterOperationAction(AnalyzeCreation, OperationKind.ObjectCreation);
        }

        private static void AnalyzeCreation(OperationAnalysisContext context)
        {
            var creation = (IObjectCreationOperation)context.Operation;
            var model = creation.SemanticModel;
            if (model is null || creation.Constructor is null) return;
            CheckMoves(context, model, creation.Syntax, creation.Arguments, creation.Constructor.ContainingType.Name);
        }

        private static void AnalyzeInvocation(OperationAnalysisContext context)
        {
            var invocation = (IInvocationOperation)context.Operation;
            var model = invocation.SemanticModel;
            if (model is null) return;

            CheckMoves(context, model, invocation.Syntax, invocation.Arguments, invocation.TargetMethod.Name);

            // x.Dispose() and await x.DisposeAsync(): the value is gone afterwards.
            var method = invocation.TargetMethod;
            if ((method.Name == "Dispose" || method.Name == "DisposeAsync") && method.Parameters.Length == 0
                && invocation.Instance is not null && Tracked(invocation.Instance) is { } disposed)
                CheckUseAfter(context, model, invocation.Syntax, disposed, UseAfterDispose, method.Name,
                    "create a new one, or dispose it later");

            if (IsTaskStart(invocation.TargetMethod))
                foreach (var argument in invocation.Arguments)
                {
                    var lambda = argument.Value.Syntax as AnonymousFunctionExpressionSyntax
                        ?? (argument.Value as IDelegateCreationOperation)?.Target.Syntax as AnonymousFunctionExpressionSyntax;
                    if (lambda is not null) CheckSharedMutation(context, model, invocation.TargetMethod, lambda);
                }
        }

        // ---- CURE4001 -------------------------------------------------------------------------

        private static void CheckMoves(OperationAnalysisContext context, SemanticModel model, SyntaxNode call,
            ImmutableArray<IArgumentOperation> arguments, string targetName)
        {
            foreach (var argument in arguments)
            {
                if (argument.Parameter is null) continue;
                var chain = new List<string>();
                if (!Consumes(argument.Parameter, context.Compilation, chain, depth: 0)) continue;
                if (Tracked(argument.Value) is not { } moved) continue;
                // The message puts quotes around {1}; the inner ones are written here.
                string target = chain.Count == 0 ? targetName : targetName + "', which passes it on to '" + string.Join("', then to '", chain);
                CheckUseAfter(context, model, call, moved, UseAfterMove, target, "assign a new value first, or move a copy");
            }
        }

        /// <summary>The local, parameter, or field of 'this' that an expression names; null for anything else.</summary>
        private static ISymbol? Tracked(IOperation value)
        {
            while (value is IConversionOperation conversion) value = conversion.Operand;
            switch (value)
            {
                case ILocalReferenceOperation local: return local.Local;
                case IParameterReferenceOperation parameter: return parameter.Parameter;
                case IFieldReferenceOperation field when field.Instance is null || field.Instance is IInstanceReferenceOperation:
                    return field.Field;
                default: return null;
            }
        }

        /// <summary>
        /// True when passing a value to this parameter gives it away: it is marked [Consumes], or the
        /// method's own source hands it to a parameter that consumes. 'chain' receives the methods on the way.
        /// </summary>
        private static bool Consumes(IParameterSymbol parameter, Compilation compilation, List<string> chain, int depth)
        {
            if (HasAttribute(parameter, "ConsumesAttribute")) return true;
            if (depth >= 8) return false;
            foreach (var reference in parameter.ContainingSymbol.DeclaringSyntaxReferences)
            {
                var declaration = reference.GetSyntax();
                if (!compilation.ContainsSyntaxTree(declaration.SyntaxTree)) continue;
                // The callee may live in another file, so its own model is needed to read its body.
#pragma warning disable RS1030
                var model = compilation.GetSemanticModel(declaration.SyntaxTree);
#pragma warning restore RS1030
                foreach (var node in declaration.DescendantNodes())
                {
                    ImmutableArray<IArgumentOperation> arguments;
                    string name;
                    switch (model.GetOperation(node))
                    {
                        case IInvocationOperation invocation when node is InvocationExpressionSyntax:
                            arguments = invocation.Arguments; name = invocation.TargetMethod.Name; break;
                        case IObjectCreationOperation creation when creation.Constructor is not null:
                            arguments = creation.Arguments; name = creation.Constructor.ContainingType.Name; break;
                        default: continue;
                    }
                    foreach (var argument in arguments)
                    {
                        if (argument.Parameter is null) continue;
                        if (!SymbolEqualityComparer.Default.Equals(Tracked(argument.Value), parameter)) continue;
                        // A method that forwards to itself proves nothing.
                        if (SymbolEqualityComparer.Default.Equals(argument.Parameter, parameter)) continue;
                        var inner = new List<string>();
                        if (!Consumes(argument.Parameter, compilation, inner, depth + 1)) continue;
                        chain.Add(name);
                        chain.AddRange(inner);
                        return true;
                    }
                }
            }
            return false;
        }

        private static void CheckUseAfter(OperationAnalysisContext context, SemanticModel model, SyntaxNode move,
            ISymbol moved, DiagnosticDescriptor rule, string target, string advice)
        {
            var body = EnclosingBody(move);
            if (body is null) return;

            // Moved inside a loop while declared outside it: the second iteration uses a moved value.
            var loop = move.Ancestors().TakeWhile(n => n != body).FirstOrDefault(IsLoop);
            if (loop is not null && !DeclaredInside(moved, loop) && !AssignedIn(model, loop, moved, after: move.Span.End)
                && !ExitsBefore(move, loop))
            {
                context.ReportDiagnostic(Diagnostic.Create(rule, move.GetLocation(), moved.Name, target,
                    "this happens inside a loop, so the next iteration would use it again"));
                return;
            }

            // Every name that held the same value when it was given away.
            var names = Aliases(model, body, moved, before: move.SpanStart);
            var uses = names.SelectMany(n => References(model, body, n).Select(id => (id, symbol: n)))
                .Where(u => u.id.SpanStart > move.Span.End).OrderBy(u => u.id.SpanStart);
            var revived = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var (use, symbol) in uses)
            {
                if (revived.Contains(symbol)) continue;
                if (IsAssignmentTarget(use)) { revived.Add(symbol); continue; } // a new value: ownership starts again
                if (InOtherBranch(move, use) || ExitsBefore(move, use)) continue;
                string detail = SymbolEqualityComparer.Default.Equals(symbol, moved)
                    ? advice
                    : "it is another name for '" + moved.Name + "'; " + advice;
                context.ReportDiagnostic(Diagnostic.Create(rule, use.GetLocation(), symbol.Name, target, detail));
                return; // one report per move is enough
            }
        }

        /// <summary>
        /// The symbol plus every local that was a plain copy of it before the given position
        /// (var c = b; or c = b;), in either direction and through any number of copies.
        /// </summary>
        private static List<ISymbol> Aliases(SemanticModel model, SyntaxNode body, ISymbol symbol, int before)
        {
            var group = new List<ISymbol> { symbol };
            var copies = new List<(ISymbol left, ISymbol right)>();
            foreach (var node in body.DescendantNodes())
            {
                if (node.SpanStart >= before) continue;
                ExpressionSyntax? leftSyntax = null, rightSyntax = null;
                ISymbol? left = null;
                if (node is VariableDeclaratorSyntax declarator && declarator.Initializer is not null)
                {
                    left = model.GetDeclaredSymbol(declarator);
                    rightSyntax = declarator.Initializer.Value;
                }
                else if (node is AssignmentExpressionSyntax assignment && assignment.IsKind(SyntaxKind.SimpleAssignmentExpression))
                {
                    leftSyntax = assignment.Left;
                    rightSyntax = assignment.Right;
                }
                if (leftSyntax is not null) left = Named(model, leftSyntax);
                var right = rightSyntax is null ? null : Named(model, rightSyntax);
                if (left is ILocalSymbol && right is not null) copies.Add((left, right));
                else if (left is not null && right is ILocalSymbol) copies.Add((left, right));
            }
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (var (left, right) in copies)
                {
                    bool hasLeft = group.Contains(left, SymbolEqualityComparer.Default);
                    bool hasRight = group.Contains(right, SymbolEqualityComparer.Default);
                    if (hasLeft == hasRight) continue;
                    group.Add(hasLeft ? right : left);
                    grew = true;
                }
            }
            return group;
        }

        private static ISymbol? Named(SemanticModel model, ExpressionSyntax expression)
        {
            if (expression is MemberAccessExpressionSyntax access && access.Expression is ThisExpressionSyntax)
                expression = access.Name;
            if (!(expression is IdentifierNameSyntax)) return null;
            var symbol = model.GetSymbolInfo(expression).Symbol;
            return symbol is ILocalSymbol || symbol is IParameterSymbol || symbol is IFieldSymbol ? symbol : null;
        }

        private static IEnumerable<IdentifierNameSyntax> References(SemanticModel model, SyntaxNode scope, ISymbol symbol) =>
            scope.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Where(id => id.Identifier.ValueText == symbol.Name
                    // other.field is a different object's field
                    && !(symbol is IFieldSymbol && id.Parent is MemberAccessExpressionSyntax access && access.Name == id
                         && !(access.Expression is ThisExpressionSyntax))
                    && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, symbol))
                .OrderBy(id => id.SpanStart);

        /// <summary>
        /// True when the code right after the move leaves before it can reach the use:
        /// a block around the move that does not contain the use and ends in return, throw, break or continue.
        /// </summary>
        private static bool ExitsBefore(SyntaxNode move, SyntaxNode use)
        {
            foreach (var block in move.Ancestors().OfType<BlockSyntax>())
            {
                if (block.Span.Contains(use.Span)) return false;
                var last = block.Statements.LastOrDefault();
                if (last is ReturnStatementSyntax || last is ThrowStatementSyntax
                    || last is BreakStatementSyntax || last is ContinueStatementSyntax) return true;
            }
            return false;
        }

        private static bool IsAssignmentTarget(IdentifierNameSyntax id)
        {
            SyntaxNode node = id;
            if (id.Parent is MemberAccessExpressionSyntax access && access.Name == id && access.Expression is ThisExpressionSyntax)
                node = access;
            return node.Parent is AssignmentExpressionSyntax assignment
                && assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) && assignment.Left == node;
        }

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
