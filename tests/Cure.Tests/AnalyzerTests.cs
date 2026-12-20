using System.Collections.Immutable;
using Cure.Analyzers;
using Cure.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cure.Tests;

public class AnalyzerTests
{
    [Fact]
    public async Task Blocking_on_task_is_reported_for_result_wait_and_getresult()
    {
        var diagnostics = await RoslynHelpers.AnalyzeAsync("""
            using System.Threading.Tasks;
            class C
            {
                int A(Task<int> t) => t.Result;
                void B(Task t) => t.Wait();
                int D(Task<int> t) => t.GetAwaiter().GetResult();
                async Task<int> Ok(Task<int> t) => await t;
            }
            """, new AsyncUsageAnalyzer());

        Assert.Equal(3, diagnostics.Count(d => d.Id == DiagnosticIds.BlockingOnTask));
        Assert.All(diagnostics, d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));
    }

    [Fact]
    public async Task Awaited_code_and_unrelated_Result_property_are_not_reported()
    {
        var diagnostics = await RoslynHelpers.AnalyzeAsync("""
            using System.Threading.Tasks;
            class Box { public int Result => 1; public void Wait() { } }
            class C
            {
                int A(Box b) { b.Wait(); return b.Result; }
                async Task<int> B(Task<int> t) => await t;
            }
            """, new AsyncUsageAnalyzer());

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task Async_void_is_reported_except_for_event_handlers()
    {
        var diagnostics = await RoslynHelpers.AnalyzeAsync("""
            using System;
            using System.Threading.Tasks;
            class C
            {
                async void Bad() { await Task.Yield(); }
                async void OnClick(object sender, EventArgs e) { await Task.Yield(); }
                async Task Good() { await Task.Yield(); }
            }
            """, new AsyncUsageAnalyzer());

        var d = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticIds.AsyncVoid, d.Id);
        Assert.Contains("Bad", d.GetMessage());
    }

    [Fact]
    public async Task Discarded_task_is_reported_but_scope_spawn_is_owned()
    {
        var diagnostics = await RoslynHelpers.AnalyzeAsync("""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            namespace Cure.Async
            {
                public sealed class TaskScope { public Task Spawn(Func<CancellationToken, Task> work) => Task.CompletedTask; }
            }
            class C
            {
                void Detached() { _ = Task.Run(() => { }); }
                void Owned(Cure.Async.TaskScope scope) { _ = scope.Spawn(_ => Task.CompletedTask); }
                void NotATask() { _ = int.Parse("1"); }
            }
            """, new AsyncUsageAnalyzer());

        var d = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticIds.DetachedTask, d.Id);
    }

    private const string FakeMemoryBuffer = """
        namespace Cure.Memory
        {
            public sealed class MemoryBuffer<T> : System.IDisposable
            {
                public static MemoryBuffer<T> Rent(int length) => new MemoryBuffer<T>();
                public void Dispose() { }
            }
        }
        """;

    [Fact]
    public async Task Rented_buffer_without_using_is_reported_by_type_name_alone()
    {
        // AN-005: analyzer bekerja tanpa referensi ke pustaka Cure; tipe dikenali lewat nama.
        var diagnostics = await RoslynHelpers.AnalyzeAsync(FakeMemoryBuffer + """
            class C
            {
                void Leak() { var b = Cure.Memory.MemoryBuffer<byte>.Rent(16); }
            }
            """, new MemoryBufferAnalyzer());

        var d = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticIds.BufferNotDisposed, d.Id);
    }

    [Fact]
    public async Task Buffer_with_using_dispose_or_transferred_ownership_is_not_reported()
    {
        var diagnostics = await RoslynHelpers.AnalyzeAsync(FakeMemoryBuffer + """
            class C
            {
                void A() { using var b = Cure.Memory.MemoryBuffer<byte>.Rent(16); }
                void B() { var b = Cure.Memory.MemoryBuffer<byte>.Rent(16); try { } finally { b.Dispose(); } }
                Cure.Memory.MemoryBuffer<byte> D() { var b = Cure.Memory.MemoryBuffer<byte>.Rent(16); return b; }
                void E() { var b = Cure.Memory.MemoryBuffer<byte>.Rent(16); Take(b); }
                void Take(Cure.Memory.MemoryBuffer<byte> b) => b.Dispose();
            }
            """, new MemoryBufferAnalyzer());

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task Dynamic_code_is_reported_as_aot_incompatibility()
    {
        var diagnostics = await RoslynHelpers.AnalyzeAsync("""
            using System.Reflection;
            using System.Reflection.Emit;
            class C
            {
                void A() { var m = new DynamicMethod("x", typeof(void), System.Type.EmptyTypes); }
                void B() { Assembly.LoadFrom("plugin.dll"); }
                void Ok() { var a = typeof(C).Assembly; }
            }
            """, new DynamicCodeAnalyzer());

        Assert.Equal(2, diagnostics.Length);
        Assert.All(diagnostics, d => Assert.Equal(DiagnosticIds.DynamicCode, d.Id));
    }

    [Fact]
    public void Every_diagnostic_has_stable_id_rationale_and_help_link()
    {
        var descriptors = new DiagnosticAnalyzer[] { new AsyncUsageAnalyzer(), new MemoryBufferAnalyzer(), new DynamicCodeAnalyzer() }
            .SelectMany(a => a.SupportedDiagnostics).ToList();

        Assert.Equal(new[] { "CURE1001", "CURE1002", "CURE1003", "CURE2001", "CURE3001" }, descriptors.Select(d => d.Id).OrderBy(i => i));
        Assert.All(descriptors, d =>
        {
            Assert.False(string.IsNullOrWhiteSpace(d.Description.ToString()));
            Assert.EndsWith(d.Id, d.HelpLinkUri);
        });
    }

    private sealed class Options(Dictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
    }

    private sealed class Provider(Dictionary<string, string> values) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(values);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void Build_info_generator_emits_only_when_opted_in(string emit, bool expected)
    {
        var compilation = RoslynHelpers.Compile("App", "class C { }");
        var provider = new Provider(new Dictionary<string, string>
        {
            ["build_property.CureEmitBuildInfo"] = emit,
            ["build_property.CureQualityProfile"] = "production",
            ["build_property.RuntimeIdentifier"] = "linux-x64",
            ["build_property.PublishAot"] = "true",
        });

        var driver = CSharpGeneratorDriver.Create(new[] { new BuildInfoGenerator().AsSourceGenerator() }, optionsProvider: provider);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

        Assert.Empty(diagnostics);
        var generated = output.SyntaxTrees.Skip(1).Select(t => t.ToString()).ToList();
        Assert.Equal(expected, generated.Count == 1);
        if (expected)
        {
            Assert.Contains("QualityProfile = \"production\"", generated[0]);
            Assert.Contains("PublishAot = true", generated[0]);
            Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        }
    }

    [Theory]
    [InlineData("Shop.Api", true)]
    [InlineData("", false)]
    [InlineData("9lives", false)]
    [InlineData("My.class", false)]
    public void Build_info_generator_declares_the_root_namespace_so_its_global_using_is_valid(string root, bool declared)
    {
        // A project whose only file is Program.cs has no type in its own namespace.
        var compilation = RoslynHelpers.Compile("App", declared ? "global using " + root + "; class C { }" : "class C { }");
        var provider = new Provider(new Dictionary<string, string>
        {
            ["build_property.CureEmitBuildInfo"] = "true",
            ["build_property.RootNamespace"] = root,
        });

        var driver = CSharpGeneratorDriver.Create(new[] { new BuildInfoGenerator().AsSourceGenerator() }, optionsProvider: provider);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        var generated = output.SyntaxTrees.Skip(1).Single().ToString();
        Assert.Equal(declared, generated.Contains("namespace " + root + "\n", StringComparison.Ordinal) || generated.Contains("namespace " + root + "\r", StringComparison.Ordinal));
        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
    }

}
