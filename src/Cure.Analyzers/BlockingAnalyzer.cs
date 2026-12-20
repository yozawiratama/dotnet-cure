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
    /// Code that holds a pool thread while it waits. In async code and in task lambdas that thread
    /// is one of a handful shared by the whole program, so a few hundred such calls stall everything
    /// (measured: 2000 x 50 ms took 10 s instead of 55 ms).
    /// CURE1004: a call that only waits (Thread.Sleep, Task.WaitAll, SemaphoreSlim.Wait, ...). Exact.
    /// CURE1005: synchronous I/O where an awaitable form exists. Heuristic: recognised by type and name.
    /// CURE1001 already covers .Result, .Wait() and GetAwaiter().GetResult() everywhere.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class BlockingAnalyzer : DiagnosticAnalyzer
    {
        public const string BlockingWaitId = "CURE1004";
        public const string BlockingIoId = "CURE1005";
        private const string Help = "https://example.invalid/cure/diagnostics#";

        private static readonly DiagnosticDescriptor BlockingWait = new DiagnosticDescriptor(
            BlockingWaitId,
            "Blocking wait in asynchronous code",
            "'{0}' blocks a pool thread inside {1}; use '{2}' instead",
            "Cure.Async", DiagnosticSeverity.Warning, isEnabledByDefault: true,
            description: "A blocked pool thread cannot run other tasks. The pool adds threads slowly, so many blocking calls stall the whole program.",
            helpLinkUri: Help + BlockingWaitId);

        private static readonly DiagnosticDescriptor BlockingIo = new DiagnosticDescriptor(
            BlockingIoId,
            "Synchronous I/O in asynchronous code",
            "'{0}' does I/O synchronously inside {1} and holds a pool thread until it finishes; await '{2}' instead",
            "Cure.Async", DiagnosticSeverity.Info, isEnabledByDefault: true,
            description: "Synchronous I/O in async code holds a pool thread for the whole operation. Heuristic: recognised by type and method name; in-memory streams are skipped.",
            helpLinkUri: Help + BlockingIoId);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
            ImmutableArray.Create(BlockingWait, BlockingIo);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterOperationAction(Analyze, OperationKind.Invocation);
        }

        private static void Analyze(OperationAnalysisContext context)
        {
            var op = (IInvocationOperation)context.Operation;
            var method = op.TargetMethod;
            var owner = method.ContainingType;
            if (owner == null) return;

            string? waitFix = WaitReplacement(method, owner);
            string? ioFix = waitFix == null ? IoReplacement(op, method, owner) : null;
            if (waitFix == null && ioFix == null) return;

            string? where = AsyncContext(op.Syntax);
            if (where == null) return;

            string name = owner.Name + "." + method.Name;
            context.ReportDiagnostic(waitFix != null
                ? Diagnostic.Create(BlockingWait, op.Syntax.GetLocation(), name, where, waitFix)
                : Diagnostic.Create(BlockingIo, op.Syntax.GetLocation(), name, where, ioFix));
        }

        private static string? WaitReplacement(IMethodSymbol method, INamedTypeSymbol owner)
        {
            string ns = owner.ContainingNamespace?.ToDisplayString() ?? "";
            if (ns == "System.Threading")
            {
                if (owner.Name == "Thread" && method.Name == "Sleep") return "await Task.Delay(...)";
                if (owner.Name == "SemaphoreSlim" && method.Name == "Wait") return "await WaitAsync(...)";
                if (owner.Name == "ManualResetEventSlim" && method.Name == "Wait") return "a TaskCompletionSource and await";
                if (owner.Name == "SpinWait" && method.Name == "SpinUntil") return "await on a signal";
                if (method.Name == "WaitOne" && InheritsFrom(owner, "WaitHandle")) return "a TaskCompletionSource and await";
            }
            if (ns == "System.Threading.Tasks" && owner.Name == "Task" && method.IsStatic)
            {
                if (method.Name == "WaitAll") return "await Task.WhenAll(...)";
                if (method.Name == "WaitAny") return "await Task.WhenAny(...)";
            }
            return null;
        }

        private static string? IoReplacement(IInvocationOperation op, IMethodSymbol method, INamedTypeSymbol owner)
        {
            string name = method.Name;
            if (name.EndsWith("Async", System.StringComparison.Ordinal)) return null;
            string ns = owner.ContainingNamespace?.ToDisplayString() ?? "";

            if (ns == "System.IO" && owner.Name == "File" && method.IsStatic
                && (name.StartsWith("ReadAll", System.StringComparison.Ordinal)
                    || name.StartsWith("WriteAll", System.StringComparison.Ordinal)
                    || name.StartsWith("AppendAll", System.StringComparison.Ordinal)))
                return "File." + name + "Async";

            if (!method.IsStatic)
            {
                // The receiver's static type decides: a MemoryStream or StringReader never waits.
                var receiver = op.Instance?.Type as INamedTypeSymbol ?? owner;
                if (receiver.Name == "MemoryStream" || receiver.Name == "StringReader" || receiver.Name == "UnmanagedMemoryStream")
                    return null;

                if (InheritsFrom(receiver, "Stream") && (name == "Read" || name == "Write" || name == "Flush" || name == "CopyTo"))
                    return name + "Async";
                if (InheritsFrom(receiver, "TextReader") && (name == "ReadToEnd" || name == "ReadLine"))
                    return name + "Async";
                if (receiver.Name == "HttpClient" && name == "Send") return "SendAsync";
                if (InheritsFrom(receiver, "DbConnection") && name == "Open") return "OpenAsync";
                if (InheritsFrom(receiver, "DbCommand")
                    && (name == "ExecuteReader" || name == "ExecuteNonQuery" || name == "ExecuteScalar"))
                    return name + "Async";
                if (InheritsFrom(receiver, "DbDataReader") && name == "Read") return "ReadAsync";
            }
            return null;
        }

        private static bool InheritsFrom(INamedTypeSymbol? type, string baseName)
        {
            for (; type != null; type = type.BaseType)
                if (type.Name == baseName) return true;
            return false;
        }

        /// <summary>
        /// Describes the nearest enclosing function when it runs on a pool thread that others share:
        /// an async method, local function or lambda, or a lambda handed to a task starter.
        /// Null for ordinary synchronous code, where blocking is the caller's own business.
        /// </summary>
        private static string? AsyncContext(SyntaxNode node)
        {
            for (var current = node.Parent; current != null; current = current.Parent)
            {
                switch (current)
                {
                    case AnonymousFunctionExpressionSyntax lambda:
                        if (lambda.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword)) return "an async lambda";
                        string? starter = TaskStarter(lambda);
                        return starter == null ? null : "a task started by '" + starter + "'";
                    case LocalFunctionStatementSyntax local:
                        return local.Modifiers.Any(SyntaxKind.AsyncKeyword) ? "the async function '" + local.Identifier.ValueText + "'" : null;
                    case MethodDeclarationSyntax method:
                        return method.Modifiers.Any(SyntaxKind.AsyncKeyword) ? "the async method '" + method.Identifier.ValueText + "'" : null;
                    case BaseMethodDeclarationSyntax _:
                    case AccessorDeclarationSyntax _:
                        return null;
                }
            }
            return null;
        }

        private static string? TaskStarter(AnonymousFunctionExpressionSyntax lambda)
        {
            if (!(lambda.Parent is ArgumentSyntax argument)) return null;
            if (!(argument.Parent?.Parent is InvocationExpressionSyntax invocation)) return null;
            string? name = null;
            if (invocation.Expression is MemberAccessExpressionSyntax member) name = member.Name.Identifier.ValueText;
            else if (invocation.Expression is IdentifierNameSyntax id) name = id.Identifier.ValueText;
            if (name != "Run" && name != "Spawn" && name != "StartNew") return null;
            // A dedicated thread may block: that is what LongRunning asks for.
            if (name == "StartNew" && invocation.ArgumentList.Arguments.Any(a => a.ToString().Contains("LongRunning"))) return null;
            return name;
        }
    }
}
