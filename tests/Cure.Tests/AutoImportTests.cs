using Cure.AutoImport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cure.Tests;

public class AutoImportTests
{
    private static readonly MetadataReference Dep1 = RoslynHelpers.EmitLibrary("Company.DependencyOne", """
        namespace Company.DependencyOne
        {
            public static class ListOperations
            {
                public static int[] GetList() => new[] { 1 };
                public static string Describe(int value) => "one:" + value;
                public static int Limit => 10;
            }
            public sealed class Widget { }
        }
        """);

    private static readonly MetadataReference Dep2 = RoslynHelpers.EmitLibrary("Company.DependencyTwo", """
        namespace Company.DependencyTwo
        {
            public static class ListOperations
            {
                public static int[] GetList() => new[] { 2 };
                public static string Describe(string value) => "two:" + value;
            }
            internal static class Hidden { public static int Secret() => 0; }
        }
        """);

    private static AutoImportConfig Config(Action<AutoImportConfig>? configure = null)
    {
        var config = new AutoImportConfig { Enabled = true };
        configure?.Invoke(config);
        return config;
    }

    private static AutoImportResult Resolve(string source, AutoImportConfig config, params MetadataReference[] deps) =>
        AutoImportResolver.Resolve(new AutoImportRequest
        {
            Sources = new[] { new SourceInput("App.cs", source) },
            References = RoslynHelpers.FrameworkReferences.Concat(deps).ToList(),
            Config = config,
        });

    private static IEnumerable<LaiDiagnostic> Errors(AutoImportResult r) => r.Diagnostics.Where(d => d.Severity == LaiSeverity.Error);

    /// <summary>Kompilasi akhir: sumber pengguna + impor yang dihasilkan, oleh Roslyn biasa.</summary>
    private static CSharpCompilation FinalCompilation(string source, AutoImportResult result, params MetadataReference[] deps) =>
        CSharpCompilation.Create("App",
            new[] { CSharpSyntaxTree.ParseText(source, path: "App.cs"), CSharpSyntaxTree.ParseText(result.GeneratedSource, path: "CureAutoImports.g.cs") },
            RoslynHelpers.FrameworkReferences.Concat(deps),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    private const string UnqualifiedCall = "class App { int[] Run() => GetList(); }";

    [Fact]
    public void Case_A_unique_candidate_is_imported_and_statically_bound()
    {
        var result = Resolve(UnqualifiedCall, Config(), Dep1);

        Assert.Empty(Errors(result));
        Assert.Contains("global using static global::Company.DependencyOne.ListOperations;", result.GeneratedSource);
        Assert.Contains(result.Diagnostics, d => d.Id == LaiIds.Resolved && d.Severity == LaiSeverity.Hidden);

        var final = FinalCompilation(UnqualifiedCall, result, Dep1);
        Assert.Empty(final.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        // LAI-003/LAI-014: hasilnya panggilan statis biasa, bukan pencarian simbol saat jalan.
        using var stream = new MemoryStream();
        Assert.True(final.Emit(stream).Success);
        var tree = final.SyntaxTrees[0];
        var call = tree.GetRoot().DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>().Single();
        var symbol = (IMethodSymbol)final.GetSemanticModel(tree).GetSymbolInfo(call).Symbol!;
        Assert.Equal("Company.DependencyOne.ListOperations", symbol.ContainingType.ToDisplayString());
        Assert.True(symbol.IsStatic);
    }

    [Fact]
    public void Case_B_two_candidates_are_reachable_through_explicit_qualifiers()
    {
        const string source = "class App { int Run() => Dep1.GetList()[0] + Dep2.GetList()[0]; }";
        var result = Resolve(source, Config(c =>
        {
            c.Qualifiers["Dep1"] = "global::Company.DependencyOne.ListOperations";
            c.Qualifiers["Dep2"] = "global::Company.DependencyTwo.ListOperations";
        }), Dep1, Dep2);

        Assert.Empty(Errors(result));
        Assert.Contains("global using Dep1 = global::Company.DependencyOne.ListOperations;", result.GeneratedSource);
        Assert.Contains("global using Dep2 = global::Company.DependencyTwo.ListOperations;", result.GeneratedSource);
        Assert.Empty(FinalCompilation(source, result, Dep1, Dep2).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void Case_C_unqualified_ambiguous_call_stops_and_lists_candidates()
    {
        var result = Resolve(UnqualifiedCall, Config(), Dep1, Dep2);

        var error = Assert.Single(Errors(result));
        Assert.Equal(LaiIds.Ambiguous, error.Id);
        Assert.Contains("Company.DependencyOne.ListOperations", error.Message);
        Assert.Contains("Company.DependencyTwo.ListOperations", error.Message);
        Assert.Equal(("App.cs", 1), (error.File, error.Line));
        Assert.DoesNotContain("global using static", result.GeneratedSource); // tidak pernah memilih yang pertama
    }

    [Fact]
    public void Case_D_existing_local_binding_is_never_replaced()
    {
        const string source = "class App { static int[] GetList() => new[] { 9 }; int[] Run() => GetList(); }";
        var result = Resolve(source, Config(), Dep1, Dep2);

        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain("global using static", result.GeneratedSource);
    }

    [Fact]
    public void Argument_types_decide_applicability_between_same_named_methods()
    {
        const string source = "class App { string Run() => Describe(\"x\"); }";
        var result = Resolve(source, Config(), Dep1, Dep2);

        Assert.Empty(Errors(result));
        Assert.Contains("Company.DependencyTwo.ListOperations", result.GeneratedSource);
        Assert.DoesNotContain("Company.DependencyOne.ListOperations", result.GeneratedSource);
    }

    [Fact]
    public void Known_name_with_no_applicable_candidate_is_LAI0003()
    {
        const string source = "class App { string Run() => Describe(1.5, 2); }";
        var result = Resolve(source, Config(), Dep1, Dep2);

        Assert.Equal(LaiIds.NoCandidate, Assert.Single(Errors(result)).Id);
    }

    [Fact]
    public void Unknown_name_is_left_to_the_csharp_compiler()
    {
        var result = Resolve("class App { int Run() => Nonexistent(); }", Config(), Dep1);

        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Static_property_and_type_are_supported_in_mvp()
    {
        const string source = "class App { int Run() => Limit; Widget Make() => new Widget(); }";
        var result = Resolve(source, Config(), Dep1);

        Assert.Empty(Errors(result));
        Assert.Contains("global using static global::Company.DependencyOne.ListOperations;", result.GeneratedSource);
        Assert.Contains("global using global::Company.DependencyOne;", result.GeneratedSource);
        Assert.Empty(FinalCompilation(source, result, Dep1).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void Inaccessible_internal_members_are_never_imported()
    {
        var result = Resolve("class App { int Run() => Secret(); }", Config(), Dep2);

        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain("Hidden", result.GeneratedSource);
    }

    [Fact]
    public void Qualifier_must_map_to_a_symbol_origin_not_a_package_name()
    {
        var result = Resolve("class App { }", Config(c => c.Qualifiers["Dep1"] = "Some.NuGet.PackageId"), Dep1);

        var error = Assert.Single(Errors(result));
        Assert.Equal(LaiIds.UnknownQualifier, error.Id);
        Assert.Contains("NuGet", error.Message);
    }

    [Fact]
    public void Qualifier_that_collides_with_existing_symbol_is_refused()
    {
        const string source = "class Dep1 { } class App { }";
        var result = Resolve(source, Config(c => c.Qualifiers["Dep1"] = "Company.DependencyOne.ListOperations"), Dep1);

        Assert.Equal(LaiIds.WouldChangeBinding, Assert.Single(Errors(result)).Id);
    }

    [Fact]
    public void Qualifier_mapping_to_type_in_multiple_assemblies_is_LAI0005()
    {
        const string twin = "namespace Twin { public static class Ops { public static int F() => 1; } }";
        var a = RoslynHelpers.EmitLibrary("TwinA", twin);
        var b = RoslynHelpers.EmitLibrary("TwinB", twin);

        var result = Resolve("class App { }", Config(c => c.Qualifiers["T"] = "Twin.Ops"), a, b);

        var error = Assert.Single(Errors(result));
        Assert.Equal(LaiIds.QualifierMultiple, error.Id);
        Assert.Contains("TwinA, TwinB", error.Message);
    }

    [Fact]
    public void Adding_a_reference_changes_the_outcome_so_no_stale_resolution_survives()
    {
        var before = Resolve(UnqualifiedCall, Config(), Dep1);
        var after = Resolve(UnqualifiedCall, Config(), Dep1, Dep2);

        Assert.Empty(Errors(before));
        Assert.NotEmpty(Errors(after));
        Assert.NotEqual(before.GeneratedSource, after.GeneratedSource);
    }

    [Fact]
    public void Output_is_deterministic_regardless_of_reference_and_source_order()
    {
        const string a = "class A { int[] Run() => GetList(); }";
        const string b = "class B { string Run() => Describe(\"x\"); }";
        var config = Config(c => c.Sources.AddRange(new[] { "Company.DependencyOne.ListOperations", "Company.DependencyTwo" }));
        // Sumber dibatasi: GetList hanya dari Dep1.ListOperations, Describe(string) dari namespace Dep2.

        AutoImportResult Run(IEnumerable<SourceInput> sources, IEnumerable<MetadataReference> deps) =>
            AutoImportResolver.Resolve(new AutoImportRequest
            {
                Sources = sources.ToList(),
                References = RoslynHelpers.FrameworkReferences.Concat(deps).ToList(),
                Config = config,
            });

        var first = Run(new[] { new SourceInput("A.cs", a), new SourceInput("B.cs", b) }, new[] { Dep1, Dep2 });
        var second = Run(new[] { new SourceInput("B.cs", b), new SourceInput("A.cs", a) }, new[] { Dep2, Dep1 });

        Assert.Equal(first.GeneratedSource, second.GeneratedSource);
        Assert.Equal(first.Diagnostics.Select(d => d.ToMsBuildString()), second.Diagnostics.Select(d => d.ToMsBuildString()));
    }

    [Fact]
    public void Conditional_compilation_symbols_are_honoured()
    {
        const string source = """
            class App
            {
            #if USE_LIST
                int[] Run() => GetList();
            #endif
            }
            """;

        AutoImportResult Run(params string[] defines) => AutoImportResolver.Resolve(new AutoImportRequest
        {
            Sources = new[] { new SourceInput("App.cs", source) },
            References = RoslynHelpers.FrameworkReferences.Append(Dep1).ToList(),
            Config = Config(),
            Defines = defines,
        });

        Assert.DoesNotContain("global using static", Run().GeneratedSource);
        Assert.Contains("global using static", Run("USE_LIST").GeneratedSource);
    }

    [Fact]
    public void Disabled_feature_produces_no_imports_and_no_diagnostics()
    {
        var result = Resolve(UnqualifiedCall, new AutoImportConfig { Enabled = false }, Dep1);

        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain("global using", result.GeneratedSource);
    }

    [Fact]
    public void Diagnostics_use_msbuild_canonical_format()
    {
        var d = new LaiDiagnostic(LaiIds.Ambiguous, LaiSeverity.Error, "pesan", "App.cs", 3, 7);

        Assert.Equal("App.cs(3,7): error LAI0002: pesan", d.ToMsBuildString());
    }

    [Fact]
    public void Config_is_parsed_from_json_with_explicit_opt_in()
    {
        var config = AutoImportConfig.Parse("""
            { "autoImport": { "enabled": true, "mode": "diagnostic",
              "sources": ["A.B"], "qualifiers": { "Dep1": "global::X.Y" } } }
            """);

        Assert.True(config.Enabled);
        Assert.Equal(AutoImportMode.Diagnostic, config.Mode);
        Assert.Equal("global::X.Y", config.Qualifiers["Dep1"]);
        Assert.False(AutoImportConfig.Parse("{}").Enabled); // LAI-001: opt-in
    }

    // --- Types, qualifiers by name, extension methods, attributes -----------------------------

    private static readonly MetadataReference Shapes = RoslynHelpers.EmitLibrary("Microsoft.Data.Fake", """
        namespace Microsoft.Data.Fake
        {
            public sealed class FakeConnection { public int Open() => 1; }
            public static class FakeExtensions { public static int Twice(this FakeConnection c) => 2; }
            public sealed class MarkAttribute : System.Attribute { }
        }
        """);

    private static readonly MetadataReference LibA = RoslynHelpers.EmitLibrary("LibA", """
        namespace Shop.A { public sealed class Item { } public static class Ops { public static int GetList() => 1; } }
        namespace Vendor { public class Alpha { public static int GetList() => 1; public sealed class Item { } } }
        """);

    private static readonly MetadataReference LibB = RoslynHelpers.EmitLibrary("LibB", """
        namespace Shop.B { public sealed class Item { } }
        namespace Other.A { public sealed class Thing { } }
        """);

    private void AssertCompiles(string source, AutoImportResult result, params MetadataReference[] deps)
    {
        Assert.Empty(Errors(result));
        Assert.Empty(FinalCompilation(source, result, deps).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void A_type_from_a_package_named_like_the_framework_is_imported()
    {
        const string source = "class App { int Run() => new FakeConnection().Open(); }";
        var result = Resolve(source, Config(), Shapes);

        Assert.Contains("global using global::Microsoft.Data.Fake;", result.GeneratedSource);
        AssertCompiles(source, result, Shapes);
    }

    [Fact]
    public void A_framework_type_is_imported_but_framework_static_members_are_not()
    {
        const string source = "class App { object Run() => new StringBuilder(); }";
        var result = Resolve(source, Config());
        Assert.Contains("global using global::System.Text;", result.GeneratedSource);
        AssertCompiles(source, result);

        // 'WriteLine' exists on Console, Debug, Trace...: the framework's static members are not candidates.
        var call = Resolve("class App { void Run() => WriteLine(1); }", Config());
        Assert.DoesNotContain("using static", call.GeneratedSource);
        Assert.Empty(Errors(call));
    }

    [Fact]
    public void A_type_used_as_a_qualifier_needs_no_import_in_the_source()
    {
        const string source = "class App { int Run() => Alpha.GetList(); object Make() => new Alpha.Item(); }";
        var result = Resolve(source, Config(), LibA);

        Assert.Contains("global using global::Vendor;", result.GeneratedSource);
        AssertCompiles(source, result, LibA);
    }

    [Fact]
    public void A_namespace_named_by_its_last_segment_separates_two_types_of_the_same_name()
    {
        const string source = "class App { object One() => new A.Item(); object Two() => new B.Item(); }";
        var result = Resolve(source, Config(), LibA);
        Assert.Contains("global using A = global::Shop.A;", result.GeneratedSource);

        // With LibB there are two namespaces that end in 'A': never guess.
        var both = Resolve(source, Config(), LibA, LibB);
        Assert.Contains(Errors(both), d => d.Id == LaiIds.Ambiguous && d.Message.Contains("Other.A") && d.Message.Contains("Shop.A"));
    }

    [Fact]
    public void The_same_type_name_in_two_namespaces_is_ambiguous_without_a_qualifier()
    {
        var result = Resolve("class App { object Run() => new Item(); }", Config(), LibA, LibB);

        Assert.Contains(Errors(result), d => d.Id == LaiIds.Ambiguous && d.Message.Contains("Shop.A") && d.Message.Contains("Shop.B"));
    }

    [Fact]
    public void An_extension_method_brings_in_its_namespace_only_for_a_matching_receiver()
    {
        const string source = "class App { int Run(Microsoft.Data.Fake.FakeConnection c) => c.Twice(); }";
        var result = Resolve(source, Config(), Shapes);
        Assert.Contains("global using global::Microsoft.Data.Fake;", result.GeneratedSource);
        AssertCompiles(source, result, Shapes);

        var wrong = Resolve("class App { int Run(string s) => s.Twice(); }", Config(), Shapes);
        Assert.DoesNotContain("Microsoft.Data.Fake", wrong.GeneratedSource);
    }

    [Fact]
    public void An_attribute_is_found_by_its_short_name()
    {
        const string source = "[Mark] class App { }";
        var result = Resolve(source, Config(), Shapes);

        Assert.Contains("global using global::Microsoft.Data.Fake;", result.GeneratedSource);
        AssertCompiles(source, result, Shapes);
    }


    // --- Regressions found on real projects (2026-12-21) ---------------------------------------

    [Fact]
    public void A_generic_type_keeps_its_binding_while_its_argument_gets_imported()
    {
        const string source = "using System.Threading.Tasks; class App { Task<FakeConnection> Run() => null!; }";
        var result = Resolve(source, Config(), Shapes);

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == LaiIds.WouldChangeBinding);
        AssertCompiles(source, result, Shapes);
    }

    private static readonly MetadataReference Ui = RoslynHelpers.EmitLibrary("Vendor.Ui", """
        namespace Vendor.Ui { public class Base { public int Styles => 1; } }
        namespace Vendor.Styling { public sealed class Styles { } }
        """);

    [Fact]
    public void A_member_of_a_base_type_that_was_just_imported_wins_over_a_type_of_the_same_name()
    {
        const string source = "class App : Base { int Run() => Styles; }";
        var result = Resolve(source, Config(), Ui);

        Assert.Contains("global using global::Vendor.Ui;", result.GeneratedSource);
        Assert.DoesNotContain("Vendor.Styling", result.GeneratedSource);
        AssertCompiles(source, result, Ui);
    }

    [Fact]
    public void An_extension_import_stands_when_an_argument_cannot_be_bound_here()
    {
        // 'Missing.Value' stands for code a source generator writes later: not visible to the resolver.
        var result = Resolve("class App { int Run(Microsoft.Data.Fake.FakeConnection c) => c.Twice(Missing.Value); }", Config(), Shapes);

        Assert.Contains("global using global::Microsoft.Data.Fake;", result.GeneratedSource);
        Assert.Empty(Errors(result));
    }


    // --- Cache ------------------------------------------------------------------------------

    [Fact]
    public void The_resolver_is_skipped_only_while_nothing_it_depends_on_changes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cure-ai-cache-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string src = Path.Combine(dir, "App.cs"), cfg = Path.Combine(dir, "cure.json"), rsp = Path.Combine(dir, "a.rsp");
            string output = Path.Combine(dir, "CureAutoImports.g.cs"), stamp = output + ".stamp";
            File.WriteAllText(src, "class App { object Run() => new StringBuilder(); }");
            File.WriteAllText(cfg, """{ "autoImport": { "enabled": true } }""");
            var lines = new List<string> { "out=" + output, "config=" + cfg, "mode=strict", "assembly=App", "src=" + src };
            lines.AddRange(((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(r => "ref=" + r));
            File.WriteAllLines(rsp, lines);
            int Run() => Cure.Cli.AutoImportCommand.Run(new[] { "resolve", "--rsp", rsp }, new Cure.Core.CureConsole(new StringWriter(), new StringWriter()));

            Assert.Equal(0, Run());
            Assert.Contains("System.Text", File.ReadAllText(output));
            Assert.True(File.Exists(stamp));

            // Unchanged: the second run does not resolve. A marker in the output proves it was not rewritten.
            File.AppendAllText(output, "// kept");
            Assert.Equal(0, Run());
            Assert.EndsWith("// kept", File.ReadAllText(output));

            // A changed source resolves again.
            File.WriteAllText(src, "class App { object Run() => new Stopwatch(); }");
            Assert.Equal(0, Run());
            Assert.Contains("System.Diagnostics", File.ReadAllText(output));
            Assert.DoesNotContain("// kept", File.ReadAllText(output));

            // A failed resolution leaves neither imports nor a stamp behind, and fails again when repeated.
            File.WriteAllText(src, "class App { object Run() => new Timer(null!); }");
            Assert.NotEqual(0, Run());
            Assert.False(File.Exists(output));
            Assert.False(File.Exists(stamp));
            Assert.NotEqual(0, Run());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

}
