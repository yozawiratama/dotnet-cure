using Cure.Analyzers;
using Cure.CodeFixes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cure.Tests;

/// <summary>IDE-01: the one-click fixes. A fix is offered only where it is the whole change.</summary>
public class CodeFixTests
{
    private const string Head = "using System;\nusing System.Threading;\nusing System.Threading.Tasks;\n";

    /// <summary>The source after the fix, or null when none is offered. The result must compile.</summary>
    private static async Task<string?> Fix(string source, bool program = false)
    {
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("Fix", LanguageNames.CSharp)
            .WithCompilationOptions(new CSharpCompilationOptions(program ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable))
            .WithParseOptions(new CSharpParseOptions(LanguageVersion.Latest)).AddMetadataReferences(RoslynHelpers.FrameworkReferences);
        var document = project.AddDocument("A.cs", Head + source);
        var compilation = (await document.Project.GetCompilationAsync())!;
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var found = await compilation.WithAnalyzers([new AsyncUsageAnalyzer(), new BlockingAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        var actions = new List<CodeAction>();
        foreach (var diagnostic in found.Take(1))
            foreach (var provider in new CodeFixProvider[] { new AwaitCodeFix(), new AsyncVoidCodeFix() }.Where(p => p.FixableDiagnosticIds.Contains(diagnostic.Id)))
                await provider.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), default));
        Assert.NotEmpty(found);
        if (actions.Count == 0) return null;
        var operation = Assert.Single((await Assert.Single(actions).GetOperationsAsync(default)).OfType<ApplyChangesOperation>());
        var changed = operation.ChangedSolution.GetDocument(document.Id)!;
        Assert.Empty((await changed.Project.GetCompilationAsync())!.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        return (await changed.GetTextAsync()).ToString()[Head.Length..];
    }

    [Theory]
    [InlineData("async Task M(Task<int> t) { await t; int x = t.Result; }", "async Task M(Task<int> t) { await t; int x = await t; }")]
    [InlineData("async Task M(Task<string> t) { await t; int x = t.Result.Length; }", "async Task M(Task<string> t) { await t; int x = (await t).Length; }")]
    [InlineData("async Task M(Task t) { await t; t.Wait(); }", "async Task M(Task t) { await t; await t; }")]
    [InlineData("async Task M(Task<int> t) { await t; _ = t.GetAwaiter().GetResult(); }", "async Task M(Task<int> t) { await t; _ = await t; }")]
    [InlineData("async Task M(Task t) { await t; t.ConfigureAwait(false).GetAwaiter().GetResult(); }", "async Task M(Task t) { await t; await t.ConfigureAwait(false); }")]
    [InlineData("async Task M(Task t) { await t; Thread.Sleep(5); }", "async Task M(Task t) { await t; await Task.Delay(5); }")]
    [InlineData("void M(Task<int> t) { Map((int a) => t.Result + a); } void Map(Delegate d) { }", "void M(Task<int> t) { Map(async (int a) => await t + a); } void Map(Delegate d) { }")]
    public async Task Blocking_becomes_await(string before, string after) =>
        Assert.Equal($"class C {{ {after} }}", await Fix($"class C {{ {before} }}"));

    [Theory]
    [InlineData("int M(Task<int> t) => t.Result;")]                                   // the callers would change too
    [InlineData("async Task M(Task t) { await t; t.Wait(5); }")]                      // a timeout is not an await
    [InlineData("async Task M(Task<int> t) { await t; lock (this) { _ = t.Result; } }")]
    [InlineData("async Task M(Task<int> t) { await t; Func<int> f = () => t.Result; }")]
    [InlineData("int P => Task.FromResult(1).Result;")]
    public async Task No_fix_where_await_is_not_the_whole_change(string source) => Assert.Null(await Fix($"class C {{ {source} }}"));

    [Fact]
    public async Task Top_level_statements_may_await() =>
        Assert.Equal("Console.WriteLine(await Task.FromResult(1));", await Fix("Console.WriteLine(Task.FromResult(1).Result);", program: true));

    [Fact]
    public async Task Async_void_returns_task_unless_the_signature_belongs_to_someone_else()
    {
        Assert.Equal("class C { public async Task M() { await Task.Yield(); } }", await Fix("class C { public async void M() { await Task.Yield(); } }"));
        Assert.Null(await Fix("interface I { void M(); } class C : I { public async void M() { await Task.Yield(); } }"));
        Assert.Null(await Fix("abstract class B { public abstract void M(); } class C : B { public override async void M() { await Task.Yield(); } }"));
    }
}
