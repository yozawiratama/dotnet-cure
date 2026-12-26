using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;

namespace Cure.CodeFixes
{
    /// <summary>
    /// CURE1001 (.Result, .Wait(), GetAwaiter().GetResult()) and CURE1004 (Thread.Sleep) become an await.
    /// Offered only where that is the whole change: in code that is async already, in top-level
    /// statements, and in a lambda whose type follows its body. Making a method async changes its
    /// callers too, so that decision stays with the developer.
    /// </summary>
    [ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(AwaitCodeFix)), Shared]
    public sealed class AwaitCodeFix : CodeFixProvider
    {
        public override ImmutableArray<string> FixableDiagnosticIds => ImmutableArray.Create("CURE1001", "CURE1004");
        public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

        public override async Task RegisterCodeFixesAsync(CodeFixContext context)
        {
            var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
            var model = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
            if (root is null || model is null) return;
            var node = root.FindNode(context.Span, getInnermostNodeForTie: true).AncestorsAndSelf().OfType<ExpressionSyntax>().FirstOrDefault(e => e.Span == context.Span);
            if (node is null || Awaited(node) is not { } awaited || !CanAwait(node, model, context.CancellationToken, out var lambda)) return;
            context.RegisterCodeFix(CodeAction.Create("Use await", _ => Task.FromResult(Apply(context.Document, root, node, awaited, lambda)), nameof(AwaitCodeFix)), context.Diagnostics);
        }

        /// <summary>What to await instead, or null when the call says something await does not (a timeout, a token).</summary>
        private static ExpressionSyntax? Awaited(ExpressionSyntax node)
        {
            if (node is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Result" } result) return result.Expression;
            if (node is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call) return null;
            switch (access.Name.Identifier.ValueText)
            {
                case "Wait" when call.ArgumentList.Arguments.Count == 0:
                    return access.Expression;
                case "GetResult" when access.Expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "GetAwaiter" } awaiter }:
                    return awaiter.Expression;
                case "Sleep":
                    return SyntaxFactory.InvocationExpression(SyntaxFactory.ParseExpression("global::System.Threading.Tasks.Task.Delay").WithAdditionalAnnotations(Simplifier.Annotation), call.ArgumentList);
                default:
                    return null;
            }
        }

        private static bool CanAwait(SyntaxNode node, SemanticModel model, CancellationToken ct, out LambdaExpressionSyntax? toMakeAsync)
        {
            toMakeAsync = null;
            foreach (var parent in node.Ancestors())
            {
                switch (parent)
                {
                    // await is not allowed in these, whatever is around them.
                    case LockStatementSyntax:
                    case QueryExpressionSyntax:
                    case UnsafeStatementSyntax:
                    case CatchFilterClauseSyntax:
                        return false;
                    case LambdaExpressionSyntax lambda when lambda.AsyncKeyword.IsKind(SyntaxKind.None):
                        // Passed as a plain Delegate (an endpoint handler): its type follows the body.
                        if (model.GetTypeInfo(lambda, ct).ConvertedType?.SpecialType != SpecialType.System_Delegate
                            && model.GetTypeInfo(lambda, ct).ConvertedType?.ToDisplayString() != "System.Delegate") return false;
                        toMakeAsync = lambda;
                        return true;
                    case AnonymousFunctionExpressionSyntax function:
                        return !function.AsyncKeyword.IsKind(SyntaxKind.None);
                    case LocalFunctionStatementSyntax local:
                        return local.Modifiers.Any(SyntaxKind.AsyncKeyword);
                    case MethodDeclarationSyntax method:
                        return method.Modifiers.Any(SyntaxKind.AsyncKeyword);
                    case GlobalStatementSyntax:
                        return true;
                    case MemberDeclarationSyntax:
                    case AccessorDeclarationSyntax:
                        return false;
                }
            }
            return false;
        }

        private static Document Apply(Document document, SyntaxNode root, ExpressionSyntax node, ExpressionSyntax awaited, LambdaExpressionSyntax? lambda)
        {
            ExpressionSyntax replacement = SyntaxFactory.AwaitExpression(
                SyntaxFactory.Token(SyntaxKind.AwaitKeyword).WithTrailingTrivia(SyntaxFactory.Space), awaited.WithoutLeadingTrivia().WithoutTrailingTrivia());
            // 'task.Result.Name' has to become '(await task).Name'.
            if (node.Parent is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax or ConditionalAccessExpressionSyntax or InvocationExpressionSyntax or PostfixUnaryExpressionSyntax)
                replacement = SyntaxFactory.ParenthesizedExpression(replacement);
            replacement = replacement.WithTriviaFrom(node).WithAdditionalAnnotations(Formatter.Annotation);
            if (lambda is null) return document.WithSyntaxRoot(root.ReplaceNode(node, replacement));

            var changed = lambda.ReplaceNode(node, replacement);
            var keyword = SyntaxFactory.Token(SyntaxKind.AsyncKeyword).WithLeadingTrivia(changed.GetLeadingTrivia()).WithTrailingTrivia(SyntaxFactory.Space);
            return document.WithSyntaxRoot(root.ReplaceNode(lambda, changed.WithoutLeadingTrivia().WithAsyncKeyword(keyword)));
        }
    }

    /// <summary>CURE1002: an async void method returns Task, so that its caller can wait for it and see it fail.</summary>
    [ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(AsyncVoidCodeFix)), Shared]
    public sealed class AsyncVoidCodeFix : CodeFixProvider
    {
        public override ImmutableArray<string> FixableDiagnosticIds => ImmutableArray.Create("CURE1002");
        public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

        public override async Task RegisterCodeFixesAsync(CodeFixContext context)
        {
            var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
            var model = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
            if (root?.FindNode(context.Span).FirstAncestorOrSelf<MethodDeclarationSyntax>() is not { } method || model is null) return;
            // The signature belongs to a base class or an interface: it cannot change here alone.
            if (model.GetDeclaredSymbol(method, context.CancellationToken) is not { IsOverride: false } symbol || symbol.ExplicitInterfaceImplementations.Length > 0
                || symbol.ContainingType.AllInterfaces.SelectMany(i => i.GetMembers().OfType<IMethodSymbol>())
                    .Any(m => SymbolEqualityComparer.Default.Equals(symbol.ContainingType.FindImplementationForInterfaceMember(m), symbol))) return;
            context.RegisterCodeFix(CodeAction.Create("Return Task", _ =>
            {
                var type = SyntaxFactory.ParseTypeName("global::System.Threading.Tasks.Task").WithTriviaFrom(method.ReturnType).WithAdditionalAnnotations(Simplifier.Annotation);
                return Task.FromResult(context.Document.WithSyntaxRoot(root.ReplaceNode(method.ReturnType, type)));
            }, nameof(AsyncVoidCodeFix)), context.Diagnostics);
        }
    }
}
