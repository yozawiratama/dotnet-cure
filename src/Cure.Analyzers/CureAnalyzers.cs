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
            "Memblokir thread pada Task",
            "'{0}' memblokir thread sampai task selesai; gunakan await",
            "Cure.Async", DiagnosticSeverity.Warning, isEnabledByDefault: true,
            description: "Sync-over-async menahan thread ThreadPool dan bisa menyebabkan kelaparan thread atau deadlock. Kepercayaan tinggi: polanya pasti, dampaknya bergantung beban.",
            helpLinkUri: Help + DiagnosticIds.BlockingOnTask);

        public static readonly DiagnosticDescriptor AsyncVoid = new DiagnosticDescriptor(
            DiagnosticIds.AsyncVoid,
            "Metode async void",
            "Metode '{0}' adalah async void: pengecualiannya tidak bisa ditangkap pemanggil; kembalikan Task",
            "Cure.Async", DiagnosticSeverity.Warning, isEnabledByDefault: true,
            description: "async void hanya layak untuk event handler. Di tempat lain kegagalannya meruntuhkan proses dan pekerjaannya tidak punya pemilik.",
            helpLinkUri: Help + DiagnosticIds.AsyncVoid);

        public static readonly DiagnosticDescriptor DetachedTask = new DiagnosticDescriptor(
            DiagnosticIds.DetachedTask,
            "Pekerjaan dilepas tanpa pemilik",
            "Task dari '{0}' dibuang ke discard: pekerjaan berjalan tanpa pemilik, pembatalan, atau penanganan kegagalan",
            "Cure.Async", DiagnosticSeverity.Warning, isEnabledByDefault: true,
            description: "Pekerjaan latar harus punya pemilik yang teramati. Bila memang sengaja dilepas, nyatakan dengan suppression beralasan.",
            helpLinkUri: Help + DiagnosticIds.DetachedTask);

        public static readonly DiagnosticDescriptor BufferNotDisposed = new DiagnosticDescriptor(
            DiagnosticIds.BufferNotDisposed,
            "Buffer sewaan tidak dikembalikan",
            "'{0}' menyewa MemoryBuffer tanpa 'using' atau Dispose: buffer tidak kembali ke pool",
            "Cure.Memory", DiagnosticSeverity.Warning, isEnabledByDefault: true,
            description: "Buffer sewaan yang tidak dikembalikan menghapus manfaat pooling. Heuristik lokal: tidak mengikuti kepemilikan lintas metode.",
            helpLinkUri: Help + DiagnosticIds.BufferNotDisposed);

        public static readonly DiagnosticDescriptor DynamicCode = new DiagnosticDescriptor(
            DiagnosticIds.DynamicCode,
            "Kode dinamis tidak kompatibel dengan NativeAOT",
            "'{0}' membutuhkan pembangkitan atau pemuatan kode saat jalan, yang tidak tersedia di NativeAOT",
            "Cure.Aot", DiagnosticSeverity.Warning, isEnabledByDefault: true,
            description: "Reflection.Emit dan pemuatan assembly dari berkas tidak didukung NativeAOT. Melengkapi analyzer trim/AOT bawaan SDK.",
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
