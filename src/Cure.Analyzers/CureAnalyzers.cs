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
    /// Pengenal diagnostik stabil (AN-001). Rasional, contoh, dan panduan suppression
    /// ada di docs/user-guide/diagnostics.md. Analyzer ini mengenali tipe lewat nama,
    /// sehingga aplikasi tidak perlu mereferensikan pustaka Cure (AN-005).
    /// </summary>
    public static class DiagnosticIds
    {
        public const string BlockingOnTask = "CURE1001";
        public const string AsyncVoid = "CURE1002";
        public const string DetachedTask = "CURE1003";
        public const string BufferNotDisposed = "CURE2001";
        public const string DynamicCode = "CURE3001";
    }

    internal static class Descriptors
    {
        private const string Help = "https://example.invalid/cure/diagnostics#";

        public static readonly DiagnosticDescriptor BlockingOnTask = new DiagnosticDescriptor(
            DiagnosticIds.BlockingOnTask,
            "Blocking a thread on a Task",
            "'{0}' blocks the thread until the task completes; use await",
            "Cure.Async", DiagnosticSeverity.Warning, isEnabledByDefault: true,
            description: "Sync-over-async holds a ThreadPool thread and can cause thread starvation or deadlock. High confidence: the pattern is certain, the impact depends on load.",
            helpLinkUri: Help + DiagnosticIds.BlockingOnTask);

        public static readonly DiagnosticDescriptor AsyncVoid = new DiagnosticDescriptor(
            DiagnosticIds.AsyncVoid,
            "async void method",
            "Method '{0}' is async void: the caller cannot catch its exceptions; return Task",
            "Cure.Async", DiagnosticSeverity.Warning, isEnabledByDefault: true,
            description: "async void only suits event handlers. Anywhere else a failure brings the process down and the work has no owner.",
            helpLinkUri: Help + DiagnosticIds.AsyncVoid);

        public static readonly DiagnosticDescriptor DetachedTask = new DiagnosticDescriptor(
            DiagnosticIds.DetachedTask,
            "Work detached without an owner",
            "The task from '{0}' is discarded: the work runs with no owner, no cancellation, and no failure handling",
            "Cure.Async", DiagnosticSeverity.Warning, isEnabledByDefault: true,
            description: "Background work must have an observed owner. When detaching is intended, say so with a justified suppression.",
            helpLinkUri: Help + DiagnosticIds.DetachedTask);

        public static readonly DiagnosticDescriptor BufferNotDisposed = new DiagnosticDescriptor(
            DiagnosticIds.BufferNotDisposed,
            "Rented buffer not returned",
            "'{0}' rents a MemoryBuffer without 'using' or Dispose: the buffer never returns to the pool",
            "Cure.Memory", DiagnosticSeverity.Warning, isEnabledByDefault: true,
            description: "A rented buffer that is not returned removes the benefit of pooling. Local heuristic: ownership is not followed across methods.",
            helpLinkUri: Help + DiagnosticIds.BufferNotDisposed);

        public static readonly DiagnosticDescriptor DynamicCode = new DiagnosticDescriptor(
            DiagnosticIds.DynamicCode,
            "Dynamic code is not compatible with NativeAOT",
            "'{0}' needs code generation or loading at run time, which NativeAOT does not provide",
            "Cure.Aot", DiagnosticSeverity.Warning, isEnabledByDefault: true,
            description: "Reflection.Emit and loading assemblies from files are not supported by NativeAOT. Complements the SDK's built-in trim/AOT analyzers.",
            helpLinkUri: Help + DiagnosticIds.DynamicCode);
    }

    internal static class TypeNames
    {
        public static bool IsTaskLike(ITypeSymbol? type)
        {
            if (type is null) return false;
            var def = type.OriginalDefinition;
            if (def.ContainingNamespace?.ToDisplayString() != "System.Threading.Tasks") return false;
            return def.Name == "Task" || def.Name == "ValueTask";
        }

        public static bool IsAwaiter(ITypeSymbol? type)
        {
            if (type is null) return false;
            var def = type.OriginalDefinition;
            if (def.ContainingNamespace?.ToDisplayString() != "System.Runtime.CompilerServices") return false;
            return def.Name == "TaskAwaiter" || def.Name == "ValueTaskAwaiter" || def.Name == "ConfiguredTaskAwaiter" || def.Name == "ConfiguredValueTaskAwaiter";
        }
    }

    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class AsyncUsageAnalyzer : DiagnosticAnalyzer
    {
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
            ImmutableArray.Create(Descriptors.BlockingOnTask, Descriptors.AsyncVoid, Descriptors.DetachedTask);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterOperationAction(AnalyzePropertyReference, OperationKind.PropertyReference);
            context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
            context.RegisterOperationAction(AnalyzeAssignment, OperationKind.SimpleAssignment);
            context.RegisterSymbolAction(AnalyzeMethod, SymbolKind.Method);
        }

        private static void AnalyzePropertyReference(OperationAnalysisContext context)
        {
            var op = (IPropertyReferenceOperation)context.Operation;
            if (op.Property.Name == "Result" && TypeNames.IsTaskLike(op.Property.ContainingType))
                context.ReportDiagnostic(Diagnostic.Create(Descriptors.BlockingOnTask, op.Syntax.GetLocation(), ".Result"));
        }

        private static void AnalyzeInvocation(OperationAnalysisContext context)
        {
            var op = (IInvocationOperation)context.Operation;
            var method = op.TargetMethod;
            if (method.Name == "Wait" && !method.IsStatic && TypeNames.IsTaskLike(method.ContainingType))
                context.ReportDiagnostic(Diagnostic.Create(Descriptors.BlockingOnTask, op.Syntax.GetLocation(), ".Wait()"));
            else if (method.Name == "GetResult" && TypeNames.IsAwaiter(method.ContainingType))
                context.ReportDiagnostic(Diagnostic.Create(Descriptors.BlockingOnTask, op.Syntax.GetLocation(), ".GetAwaiter().GetResult()"));
        }

        private static void AnalyzeAssignment(OperationAnalysisContext context)
        {
            var op = (ISimpleAssignmentOperation)context.Operation;
            if (!(op.Target is IDiscardOperation)) return;
            var value = op.Value;
            while (value is IConversionOperation conversion) value = conversion.Operand;
            if (!(value is IInvocationOperation invocation)) return;
            if (!TypeNames.IsTaskLike(invocation.Type)) return;
            // Anak TaskScope punya pemilik (scope itu sendiri); membuang pegangannya bukan pelepasan.
            var owner = invocation.TargetMethod.ContainingType;
            if (owner != null && owner.Name == "TaskScope" && owner.ContainingNamespace?.ToDisplayString() == "Cure.Async") return;
            context.ReportDiagnostic(Diagnostic.Create(Descriptors.DetachedTask, op.Syntax.GetLocation(), invocation.TargetMethod.Name));
        }

        private static void AnalyzeMethod(SymbolAnalysisContext context)
        {
            var method = (IMethodSymbol)context.Symbol;
            if (!method.IsAsync || !method.ReturnsVoid || method.MethodKind != MethodKind.Ordinary) return;
            if (LooksLikeEventHandler(method)) return;
            foreach (var location in method.Locations.Take(1))
                context.ReportDiagnostic(Diagnostic.Create(Descriptors.AsyncVoid, location, method.Name));
        }

        private static bool LooksLikeEventHandler(IMethodSymbol method)
        {
            if (method.Parameters.Length != 2) return false;
            for (var type = method.Parameters[1].Type; type != null; type = type.BaseType)
            {
                if (type.Name == "EventArgs" && type.ContainingNamespace?.ToDisplayString() == "System") return true;
            }
            return false;
        }
    }

    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class MemoryBufferAnalyzer : DiagnosticAnalyzer
    {
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
            ImmutableArray.Create(Descriptors.BufferNotDisposed);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxNodeAction(AnalyzeLocal, SyntaxKind.LocalDeclarationStatement);
        }

        private static void AnalyzeLocal(SyntaxNodeAnalysisContext context)
        {
            var statement = (LocalDeclarationStatementSyntax)context.Node;
            if (!statement.UsingKeyword.IsKind(SyntaxKind.None)) return;

            foreach (var variable in statement.Declaration.Variables)
            {
                if (variable.Initializer is null) continue;
                if (!(context.SemanticModel.GetDeclaredSymbol(variable, context.CancellationToken) is ILocalSymbol local)) continue;
                var def = local.Type.OriginalDefinition;
                if (def.Name != "MemoryBuffer" || def.ContainingNamespace?.ToDisplayString() != "Cure.Memory") continue;
                if (!(variable.Initializer.Value is InvocationExpressionSyntax)) continue;

                var scope = statement.Parent;
                if (scope is null || OwnershipHandled(scope, local.Name)) continue;
                context.ReportDiagnostic(Diagnostic.Create(Descriptors.BufferNotDisposed, variable.Identifier.GetLocation(), local.Name));
            }
        }

        /// <summary>Heuristik: Dispose dipanggil, dipakai di using, dikembalikan, atau diserahkan ke pihak lain.</summary>
        private static bool OwnershipHandled(SyntaxNode scope, string name)
        {
            foreach (var id in scope.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (id.Identifier.ValueText != name) continue;
                var parent = id.Parent;
                if (parent is MemberAccessExpressionSyntax access && access.Expression == id
                    && (access.Name.Identifier.ValueText == "Dispose" || access.Name.Identifier.ValueText == "DisposeAsync")) return true;
                if (parent is UsingStatementSyntax) return true;
                if (parent is ReturnStatementSyntax || parent is ArrowExpressionClauseSyntax) return true;
                if (parent is ArgumentSyntax) return true;
                if (parent is AssignmentExpressionSyntax assignment && assignment.Right == id) return true;
            }
            return false;
        }
    }

    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class DynamicCodeAnalyzer : DiagnosticAnalyzer
    {
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
            ImmutableArray.Create(Descriptors.DynamicCode);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
            context.RegisterOperationAction(AnalyzeCreation, OperationKind.ObjectCreation);
        }

        private static void AnalyzeInvocation(OperationAnalysisContext context)
        {
            var method = ((IInvocationOperation)context.Operation).TargetMethod;
            var type = method.ContainingType;
            if (type is null) return;
            bool emit = type.ContainingNamespace?.ToDisplayString() == "System.Reflection.Emit";
            bool load = type.Name == "Assembly" && type.ContainingNamespace?.ToDisplayString() == "System.Reflection"
                && (method.Name == "LoadFrom" || method.Name == "LoadFile" || method.Name == "UnsafeLoadFrom");
            if (emit || load)
                context.ReportDiagnostic(Diagnostic.Create(Descriptors.DynamicCode, context.Operation.Syntax.GetLocation(), type.Name + "." + method.Name));
        }

        private static void AnalyzeCreation(OperationAnalysisContext context)
        {
            var type = ((IObjectCreationOperation)context.Operation).Type;
            if (type?.ContainingNamespace?.ToDisplayString() == "System.Reflection.Emit")
                context.ReportDiagnostic(Diagnostic.Create(Descriptors.DynamicCode, context.Operation.Syntax.GetLocation(), type.Name));
        }
    }
}
