using Cure.AutoImport;
using Cure.Cli;
using Cure.Core;

namespace Cure.Tests;

/// <summary>CURE-GEN-01: the wiring check, JSON outside the web, and 'cure generate'.</summary>
public class GenerateTests
{
    // ---- wiring ------------------------------------------------------------------------------

    private const string Usings = """
        global using System;
        global using System.Collections.Generic;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Microsoft.AspNetCore.Builder;
        global using Microsoft.AspNetCore.Http;
        global using Microsoft.AspNetCore.Mvc;
        global using Microsoft.AspNetCore.Routing;
        global using Microsoft.Extensions.DependencyInjection;
        global using Microsoft.Extensions.Hosting;
        global using Microsoft.Extensions.Logging;
        """;

    private static WiringResult Wire(params string[] sources) => Wire(true, sources);

    private static WiringResult Wire(bool start, params string[] sources)
    {
        var inputs = new List<SourceInput>
        {
            new("Usings.cs", Usings),
            new("cure/CureWire.cs", File.ReadAllText(FullStackTests.RepoFile("eng", "build", "CureWire.cs"))),
        };
        for (int i = 0; i < sources.Length; i++) inputs.Add(new SourceInput($"File{i}.cs", sources[i]));
        return WireAll(inputs, start);
    }

    private static WiringResult WireAll(List<SourceInput> inputs, bool start)
    {
        if (start) inputs.Add(new("Start.cs", "static class Start { static object Go(string[] args) => CureApp.Build(args); }"));
        return WiringWriter.Write(new AutoImportRequest
        {
            Sources = inputs, References = FullStackTests.WebReferences, Config = new AutoImportConfig(), AssemblyName = "WiringProbe",
        });
    }

    private static LaiDiagnostic Single(WiringResult result, string id)
    {
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(id, diagnostic.Id);
        return diagnostic;
    }

    [Fact]
    public void Marked_classes_become_ordinary_registrations()
    {
        var result = Wire("""
            namespace Shop;
            public interface IStore { }
            [Service<IStore>(ServiceLifetime.Singleton)] public sealed class Store : IStore { }
            [Service(ServiceLifetime.Scoped)] public sealed class Orders(IStore store, ILogger<Orders> log) { }
            [Worker] public sealed class Sweep(IStore store) : BackgroundService { protected override Task ExecuteAsync(CancellationToken t) => Task.CompletedTask; }
            [Endpoints] public static class OrderEndpoints { public static void Map(IEndpointRouteBuilder app) => app.MapGet("/o", (Orders o) => "x"); }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Contains("services.AddSingleton<global::Shop.IStore, global::Shop.Store>();", result.GeneratedSource);
        Assert.Contains("services.AddScoped<global::Shop.Orders>();", result.GeneratedSource);
        Assert.Contains("services.AddHostedService<global::Shop.Sweep>();", result.GeneratedSource);
        Assert.Contains("global::Shop.OrderEndpoints.Map(app);", result.GeneratedSource);
    }

    [Fact]
    public void A_dependency_nobody_provides_stops_the_build_and_names_the_class_to_mark()
    {
        var d = Single(Wire("""
            public interface IStore { }
            public sealed class Store : IStore { }
            [Service(ServiceLifetime.Scoped)] public sealed class Orders(IStore store) { }
            """), WiringWriter.Missing);
        Assert.Equal(LaiSeverity.Error, d.Severity);
        Assert.Contains("'Orders' needs 'IStore', but nothing provides it. Mark 'Store'", d.Message);
        Assert.Equal(("File0.cs", 3), (d.File, d.Line));
    }

    [Fact]
    public void An_endpoint_that_uses_an_unregistered_service_is_found()
    {
        var d = Single(Wire("""
            [Endpoints] public static class E { public static void Map(IEndpointRouteBuilder app) => app.MapGet("/o", (Orders o) => "x"); }
            public sealed class Orders { }
            """), WiringWriter.Missing);
        Assert.Contains("This endpoint needs 'Orders'", d.Message);
    }

    [Fact]
    public void A_posted_body_is_not_mistaken_for_a_service()
    {
        Assert.Empty(Wire("""
            [Endpoints] public static class E { public static void Map(IEndpointRouteBuilder app) => app.MapPost("/o", (NewOrder o) => "x"); }
            public record NewOrder(string Title);
            """).Diagnostics);
    }

    [Theory]
    [InlineData("b.Services.AddSingleton<IStore, Store>();")]
    [InlineData("b.Services.AddSingleton<IStore>(_ => new Store());")]
    [InlineData("b.Services.AddSingleton<IStore>(new Store());")]
    [InlineData("b.Services.AddSingleton(typeof(IStore), typeof(Store));")]
    [InlineData("More.AddStore(b.Services);")]
    public void Registrations_written_by_hand_count(string registration)
    {
        Assert.Empty(Wire($$"""
            var b = WebApplication.CreateSlimBuilder(args);
            {{registration}}
            public interface IStore { }
            public sealed class Store : IStore { }
            [Service(ServiceLifetime.Scoped)] public sealed class Orders(IStore store) { }
            static class More { public static IServiceCollection AddStore(IServiceCollection s) => s.AddTransient<IStore, Store>(); }
            """).Diagnostics);
    }

    [Fact]
    public void A_class_registered_by_hand_is_checked_too()
    {
        var d = Single(Wire("""
            var b = WebApplication.CreateSlimBuilder(args);
            b.Services.AddScoped<Orders>();
            public interface IStore { }
            public sealed class Orders(IStore store) { }
            """), WiringWriter.Missing);
        Assert.Contains("'Orders' needs 'IStore'", d.Message);
    }

    [Fact]
    public void An_unreadable_registration_turns_the_error_into_a_warning_that_says_so()
    {
        var d = Single(Wire("""
            var b = WebApplication.CreateSlimBuilder(args);
            b.Services.Add(Make());
            static ServiceDescriptor Make() => ServiceDescriptor.Singleton<IStore, Store>();
            public interface IStore { }
            public sealed class Store : IStore { }
            [Service(ServiceLifetime.Scoped)] public sealed class Orders(IStore store) { }
            """), WiringWriter.Uncertain);
        Assert.Equal(LaiSeverity.Warning, d.Severity);
        Assert.Contains("cannot tell", d.Message);
    }

    [Fact]
    public void A_singleton_that_reaches_a_scoped_service_through_a_transient_is_refused()
    {
        var d = Single(Wire("""
            [Service(ServiceLifetime.Scoped)] public sealed class Session { }
            [Service(ServiceLifetime.Transient)] public sealed class Mailer(Session s) { }
            [Service(ServiceLifetime.Singleton)] public sealed class Cache(Mailer m) { }
            """), WiringWriter.Captive);
        Assert.Contains("Cache -> Mailer -> Session", d.Message);
    }

    [Fact]
    public void A_worker_with_a_scoped_service_is_told_about_the_scope_factory()
    {
        var d = Single(Wire("""
            [Service(ServiceLifetime.Scoped)] public sealed class Session { }
            [Worker] public sealed class W(Session s) : BackgroundService { protected override Task ExecuteAsync(CancellationToken t) => Task.CompletedTask; }
            """), WiringWriter.Captive);
        Assert.Contains("IServiceScopeFactory", d.Message);
    }

    [Theory]
    [InlineData("[Endpoints] public static class E { public static void Map(IEndpointRouteBuilder app) => app.MapGet(\"/o\", () => \"x\"); }", "[Endpoints]")]
    [InlineData("[Service(ServiceLifetime.Scoped)] public sealed class S { }", "[Service]")]
    [InlineData("[Worker] public sealed class W : BackgroundService { protected override Task ExecuteAsync(CancellationToken t) => Task.CompletedTask; }", "[Worker]")]
    public void A_mark_in_a_program_that_never_calls_CureApp_is_an_error(string marked, string mark)
    {
        const string own = "var app = WebApplication.CreateSlimBuilder(args).Build(); app.Run();";
        var d = Single(Wire(false, own, marked), WiringWriter.Unused);
        Assert.Equal(LaiSeverity.Error, d.Severity);
        Assert.StartsWith(mark + " has no effect", d.Message);
        Assert.Empty(Wire(false, own).Diagnostics);
        Assert.Empty(Wire(false, "var app = CureApp.Build(args); app.Run();", marked).Diagnostics);
    }

    [Fact]
    public void A_cycle_is_reported_once()
    {
        var d = Single(Wire("""
            [Service(ServiceLifetime.Scoped)] public sealed class A(B b) { }
            [Service(ServiceLifetime.Scoped)] public sealed class B(A a) { }
            [Service(ServiceLifetime.Scoped)] public sealed class Outside(A a) { }
            """), WiringWriter.Cycle);
        Assert.Contains("A -> B -> A", d.Message);
    }

    [Fact]
    public void Two_offers_are_an_error_for_one_and_fine_for_all_of_them()
    {
        const string two = """
            public interface IRule { }
            [Service<IRule>(ServiceLifetime.Singleton)] public sealed class R1 : IRule { }
            [Service<IRule>(ServiceLifetime.Singleton)] public sealed class R2 : IRule { }
            """;
        Assert.Contains("R1, R2", Single(Wire(two, "[Service(ServiceLifetime.Scoped)] public sealed class One(IRule r) { }"), WiringWriter.Ambiguous).Message);
        Assert.Empty(Wire(two, "[Service(ServiceLifetime.Scoped)] public sealed class All(IEnumerable<IRule> r) { }").Diagnostics);
    }

    [Theory]
    [InlineData("[Service(ServiceLifetime.Scoped)] public abstract class X { }")]
    [InlineData("[Service(ServiceLifetime.Scoped)] public sealed class X { private X() { } }")]
    [InlineData("[Service(ServiceLifetime.Scoped)] public sealed class X<T> { }")]
    [InlineData("public interface I { } [Service<I>(ServiceLifetime.Scoped)] public sealed class X { }")]
    [InlineData("[Worker] public sealed class X { }")]
    [InlineData("[Endpoints] public static class X { }")]
    public void A_mark_that_cannot_work_is_an_error_at_the_mark(string source) =>
        Assert.Equal(LaiSeverity.Error, Single(Wire(source), WiringWriter.Unusable).Severity);

    [Fact]
    public void Someone_elses_attribute_with_the_same_name_is_left_alone()
    {
        var result = Wire("namespace Other { class ServiceAttribute : Attribute { } [Service] public sealed class X { } }");
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain("AddScoped", result.GeneratedSource);
    }

    [Fact]
    public void Endpoints_in_a_feature_folder_reach_the_typed_client()
    {
        var result = ApiContractWriter.Write(new AutoImportRequest
        {
            Sources = new[]
            {
                new SourceInput("Usings.cs", Usings),
                new SourceInput("E.cs", "public static class E { public static void Map(IEndpointRouteBuilder app) => app.MapGet(\"/api/todo\", (Svc s) => s.All()); } public class Svc { public IEnumerable<Todo> All() => []; } public record Todo(int Id);"),
            },
            References = FullStackTests.WebReferences, Config = new AutoImportConfig(), AssemblyName = "P",
        });
        Assert.Empty(result.Diagnostics);
        Assert.Contains("getTodo(): Promise<Todo[]>", result.TypeScript);
    }

    // ---- JSON outside the web ------------------------------------------------------------------

    [Fact]
    public void Outside_the_web_the_json_context_stands_alone_and_writes_like_an_api()
    {
        var sources = new[] { new SourceInput("A.cs", "public record Todo(int Id);") };
        var plain = JsonContextWriter.Write(sources, Array.Empty<string>(), web: false).GeneratedSource;
        Assert.Contains("JsonSerializerDefaults.Web", plain);
        Assert.DoesNotContain("CureApp", plain);
        Assert.DoesNotContain("Guid", plain); // the built-ins of endpoints cost size and are not needed here
        Assert.DoesNotContain("class", JsonContextWriter.Write(Array.Empty<SourceInput>(), Array.Empty<string>(), web: false).GeneratedSource);
        Assert.Contains("partial class CureApp", JsonContextWriter.Write(sources, Array.Empty<string>()).GeneratedSource);
    }

    // ---- cure generate ---------------------------------------------------------------------------

    private sealed class Project : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("cure-gen-").FullName;
        public string File => Path.Combine(Root, "Shop.csproj");

        public Project(string sdk, string outputType = "", bool wire = true)
        {
            System.IO.File.WriteAllText(File, $"<Project Sdk=\"{sdk}\"><PropertyGroup><OutputType>{outputType}</OutputType><RootNamespace>Shop</RootNamespace></PropertyGroup><Import Project=\"cure\\Cure.App.targets\" /></Project>");
            if (!wire) return;
            Directory.CreateDirectory(Path.Combine(Root, "cure"));
            System.IO.File.WriteAllText(Path.Combine(Root, "cure", "CureWire.cs"), "");
        }

        public async Task<(int Code, string Out, string Err)> Run(string? typed, params string[] args)
        {
            var o = new StringWriter();
            var e = new StringWriter();
            var console = new CureConsole(o, e) { Interactive = typed is not null, Input = new StringReader(typed ?? "") };
            int code = await CliApp.RunAsync(args.Append("--project").Append(File).ToArray(), console);
            return (code, o.ToString(), e.ToString());
        }

        public string Read(string path) => System.IO.File.ReadAllText(Path.Combine(Root, path));
        public string[] Sources() => Directory.GetFiles(Root, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Root, f).Replace('\\', '/')).Where(f => !f.StartsWith("cure/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private const string Web = "Microsoft.NET.Sdk.Web", Worker = "Microsoft.NET.Sdk.Worker", Plain = "Microsoft.NET.Sdk";

    [Theory]
    [InlineData(Web, "", "Todo/Todo.cs Todo/TodoEndpoints.cs Todo/TodoService.cs")]
    [InlineData(Worker, "", "Todo/Todo.cs Todo/TodoService.cs Todo/TodoWorker.cs")]
    [InlineData(Plain, "Exe", "Todo/Todo.cs Todo/TodoCommand.cs Todo/TodoService.cs")]
    public async Task A_feature_has_the_same_core_and_the_door_of_its_project(string sdk, string output, string files)
    {
        using var p = new Project(sdk, output);
        var (code, _, err) = await p.Run(null, "g", "feature", "Todo");
        Assert.True(code == ExitCodes.Ok, err);
        Assert.Equal(files.Split(' '), p.Sources());
        Assert.Equal(sdk != Plain, p.Read("Todo/TodoService.cs").Contains("[Service(", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("todo-item", "TodoItem/TodoItem.cs")]
    [InlineData("Billing/Invoice", "Billing/Invoice.cs")]
    public async Task The_name_decides_the_folder(string name, string file)
    {
        using var p = new Project(Web);
        Assert.Equal(ExitCodes.Ok, (await p.Run(null, "generate", "model", name)).Code);
        Assert.Equal(new[] { file }, p.Sources());
        Assert.StartsWith("namespace Shop;", p.Read(file));
    }

    [Fact]
    public async Task A_suffix_that_was_typed_is_not_doubled()
    {
        using var p = new Project(Web);
        await p.Run(null, "g", "service", "TodoService");
        Assert.Equal(new[] { "Todo/TodoService.cs" }, p.Sources());
    }

    [Theory]
    [InlineData("../Outside")]
    [InlineData("C:/Temp/X")]
    [InlineData("/Todo")]
    [InlineData("To do")]
    [InlineData("1Todo")]
    [InlineData("Web")]
    [InlineData("cure/Todo")]
    [InlineData("Shop")]
    public async Task Names_that_leave_the_project_or_would_not_compile_are_refused(string name)
    {
        using var p = new Project(Web);
        Assert.Equal(ExitCodes.Usage, (await p.Run(null, "g", "model", name)).Code);
        Assert.Empty(p.Sources());
    }

    [Theory]
    [InlineData(Plain, "Exe", "endpoint")]
    [InlineData(Plain, "Exe", "worker")]
    [InlineData(Plain, "WinExe", "command")]
    [InlineData(Worker, "", "endpoint")]
    [InlineData(Web, "", "command")]
    [InlineData(Plain, "Library", "feature")]
    public async Task A_part_that_does_not_fit_the_project_is_refused_with_what_does(string sdk, string output, string kind)
    {
        using var p = new Project(sdk, output);
        var (code, _, err) = await p.Run(null, "g", kind, "Todo");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("here you can create: model, service", err);
        Assert.Empty(p.Sources());
    }

    [Fact]
    public async Task An_existing_file_is_never_overwritten_and_nothing_else_is_written()
    {
        using var p = new Project(Web);
        await p.Run(null, "g", "service", "Todo");
        File.WriteAllText(Path.Combine(p.Root, "Todo", "TodoService.cs"), "// mine");
        var (code, _, err) = await p.Run(null, "g", "feature", "Todo");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("already exists", err);
        Assert.Equal("// mine", p.Read("Todo/TodoService.cs"));
        Assert.Equal(new[] { "Todo/TodoService.cs" }, p.Sources());
    }

    [Fact]
    public async Task A_type_name_used_elsewhere_in_the_project_is_refused()
    {
        using var p = new Project(Web);
        await p.Run(null, "g", "model", "Billing/Invoice");
        var (code, _, err) = await p.Run(null, "g", "model", "Sales/Invoice");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("Billing/Invoice.cs", err);
    }

    [Fact]
    public async Task Dry_run_shows_the_files_and_writes_none()
    {
        using var p = new Project(Web);
        var (code, output, _) = await p.Run(null, "g", "feature", "Todo", "--dry-run");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("Todo/TodoEndpoints.cs", output);
        Assert.False(Directory.Exists(Path.Combine(p.Root, "Todo")));
    }

    [Fact]
    public async Task A_project_from_an_older_cure_is_told_what_to_do()
    {
        using var p = new Project(Web, wire: false);
        var (code, _, err) = await p.Run(null, "g", "service", "Todo");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("older cure", err);
        Assert.Equal(ExitCodes.Ok, (await p.Run(null, "g", "model", "Todo")).Code);
    }

    [Fact]
    public async Task At_a_terminal_only_what_fits_is_offered_and_elsewhere_nothing_is_asked()
    {
        using var p = new Project(Plain, "Exe");
        var (code, output, _) = await p.Run("3\nTodo\n", "g");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.DoesNotContain("endpoint", output);
        Assert.Equal(new[] { "Todo/TodoCommand.cs" }, p.Sources());
        Assert.Equal(ExitCodes.Usage, (await p.Run(null, "g")).Code);
    }

    [Fact]
    public async Task A_model_that_hides_a_platform_type_comes_with_a_warning()
    {
        using var p = new Project(Web);
        var (code, output, err) = await p.Run(null, "g", "model", "Task");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("System.Threading.Tasks.Task", output + err);
    }
}
