using Cure.Cli;
using Cure.Core;
using Cure.Publish;
using Cure.SizeOptimization;

namespace Cure.Tests;

public class PublishTests
{
    private static (CureConsole Console, StringWriter Out, StringWriter Err) NewConsole()
    {
        var o = new StringWriter();
        var e = new StringWriter();
        return (new CureConsole(o, e), o, e);
    }

    private static PublishRequest Request(DeploymentMode mode, Action<List<string>>? _ = null, bool r2r = false, bool trim = true,
        OptimizationPolicy opt = OptimizationPolicy.Size, PackageShape package = PackageShape.Directory)
    {
        TargetInfo.TryParse("linux-x64", out var target, out var _e);
        return new PublishRequest
        {
            ProjectPath = "App.csproj", Target = target!, OutputDirectory = "out", Mode = mode,
            ReadyToRun = r2r, Trim = trim, Optimization = opt, Package = package,
        };
    }

    [Theory]
    [InlineData("linux-x64", "linux", "x64", "glibc", TargetSupport.Declared)]
    [InlineData("linux-arm64", "linux", "arm64", "glibc", TargetSupport.Declared)]
    [InlineData("win-x64", "win", "x64", null, TargetSupport.Declared)]
    [InlineData("linux-musl-x64", "linux", "x64", "musl", TargetSupport.Candidate)]
    [InlineData("osx-arm64", "osx", "arm64", null, TargetSupport.Unvalidated)]
    public void Rid_is_parsed_into_os_arch_and_libc(string rid, string os, string arch, string? libc, TargetSupport support)
    {
        Assert.True(TargetInfo.TryParse(rid, out var target, out var error), error);
        Assert.Equal((os, arch, libc, support), (target!.Os, target.Architecture, target.Libc, target.Support));
    }

    [Theory]
    [InlineData("linux")]
    [InlineData("plan9-x64")]
    [InlineData("linux-mips")]
    [InlineData("")]
    public void Unknown_rid_is_rejected(string rid)
    {
        Assert.False(TargetInfo.TryParse(rid, out _, out var error));
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData(ProbeStatus.NotFound, "neither WSL nor Docker", null)]
    [InlineData(ProbeStatus.TimedOut, "did not answer within 90 seconds", "wsl")]
    [InlineData(ProbeStatus.Refused, "could not start (exit code 5): the reason", "wsl")]
    public void A_wsl_that_does_not_answer_is_not_called_missing(ProbeStatus status, string expected, string? environment)
    {
        var problem = CleanTargetSmoke.WslProblem(new ProbeResult(status, 5, "the reason"))!;
        Assert.Equal("not-run", problem.Status);
        Assert.Equal(environment, problem.Environment);
        Assert.Contains(expected, problem.Detail);
    }

    [Theory]
    [InlineData(ProbeStatus.Refused, ProbeStatus.Works, ProbeStatus.Works, 2)]
    [InlineData(ProbeStatus.Refused, ProbeStatus.Refused, ProbeStatus.Refused, 2)]
    [InlineData(ProbeStatus.NotFound, ProbeStatus.Works, ProbeStatus.NotFound, 1)]
    [InlineData(ProbeStatus.Works, ProbeStatus.Refused, ProbeStatus.Works, 1)]
    public async Task Wsl_gets_one_second_chance_only_when_it_refuses(ProbeStatus first, ProbeStatus second, ProbeStatus expected, int calls)
    {
        int asked = 0;
        var result = await EnvironmentProbe.WslAsync(() => Task.FromResult(new ProbeResult(asked++ == 0 ? first : second)), TimeSpan.Zero);
        Assert.Equal(expected, result.Status);
        Assert.Equal(calls, asked);
    }

    [Fact]
    public async Task A_program_that_exists_but_cannot_start_is_not_called_missing()
    {
        var file = Path.Combine(Path.GetTempPath(), $"cure-blocked-{Guid.NewGuid():N}.exe");
        await File.WriteAllTextAsync(file, "not a program");
        try
        {
            Assert.Equal(ProbeStatus.Refused, (await EnvironmentProbe.ProbeAsync(TimeSpan.FromSeconds(20), file)).Status);
            Assert.Equal(ProbeStatus.NotFound, (await EnvironmentProbe.ProbeAsync(TimeSpan.FromSeconds(20), file + ".none")).Status);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData(ProbeStatus.Refused, 1, true)]
    [InlineData(ProbeStatus.Refused, -1, false)]
    [InlineData(ProbeStatus.TimedOut, 0, false)]
    [InlineData(ProbeStatus.NotFound, 127, false)]
    [InlineData(ProbeStatus.Works, 0, false)]
    public void Clean_needs_an_answer_that_dotnet_is_absent(ProbeStatus status, int exitCode, bool clean) =>
        Assert.Equal(clean, CleanTargetSmoke.ProvenAbsent(new ProbeResult(status, exitCode)));

    [Fact]
    public void NativeAot_across_operating_systems_is_refused_with_next_step()
    {
        TargetInfo.TryParse("linux-x64", out var target, out _);
        var check = NativeToolchain.Check(new HostInfo("win", "x64", null), target!);

        Assert.False(check.Ok);
        Assert.Contains("across operating systems", check.Error);
        Assert.Contains("WSL", check.NextStep);
    }

    [Fact]
    public void NativeAot_across_architectures_is_allowed_with_warning()
    {
        TargetInfo.TryParse("linux-arm64", out var target, out _);
        var check = NativeToolchain.Check(new HostInfo("linux", "x64", "glibc"), target!);

        Assert.True(check.Ok);
        Assert.Single(check.Warnings);
    }

    [Fact]
    public void Rid_intermediate_directory_is_a_real_path_whatever_separators_msbuild_returns()
    {
        // Bentuk persis yang dikembalikan MSBuild di Linux: campuran '\' dan '/'.
        var root = Path.Combine(Path.GetTempPath(), "cure-test-" + Guid.NewGuid().ToString("N"));
        var expected = Path.Combine(root, "obj", "Release", "net10.0", "linux-x64");
        Directory.CreateDirectory(expected);
        try
        {
            var resolved = EnvironmentProbe.ResolveRidIntermediateDirectory(Path.Combine(root, "App.csproj"), "obj\\Release/net10.0/linux-x64/", "linux-x64");
            Assert.NotNull(resolved);
            Assert.True(Directory.Exists(resolved), $"jalur hasil tidak menunjuk folder yang ada: {resolved}");
            Assert.Null(EnvironmentProbe.ResolveRidIntermediateDirectory(Path.Combine(root, "App.csproj"), "obj\\Release/net10.0/", "linux-x64"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Cross_architecture_native_build_on_linux_uses_target_objcopy()
    {
        TargetInfo.TryParse("linux-arm64", out var arm64, out _);
        TargetInfo.TryParse("linux-x64", out var x64, out _);
        var linux = new HostInfo("linux", "x64", "glibc");

        Assert.Equal(new[] { "-p:ObjCopyName=aarch64-linux-gnu-objcopy" },
            NativeToolchain.CrossArchitectureArguments(linux, arm64!, DeploymentMode.NativeAot));
        Assert.Empty(NativeToolchain.CrossArchitectureArguments(linux, x64!, DeploymentMode.NativeAot));       // arsitektur sama
        Assert.Empty(NativeToolchain.CrossArchitectureArguments(linux, arm64!, DeploymentMode.SelfContained)); // tanpa kompilasi native
        Assert.Empty(NativeToolchain.CrossArchitectureArguments(new HostInfo("win", "x64", null), arm64!, DeploymentMode.NativeAot));
    }

    [Fact]
    public void Native_mode_requests_aot_and_never_self_contained_flags()
    {
        var args = PublishPlanner.BuildArguments(Request(DeploymentMode.NativeAot, r2r: true), DeploymentMode.NativeAot);

        Assert.Contains("-p:PublishAot=true", args);
        Assert.DoesNotContain("-p:PublishReadyToRun=true", args); // R2R bukan bagian dari NativeAOT
        Assert.DoesNotContain("--self-contained", args);
        Assert.Equal(new[] { "-r", "linux-x64" }, args.SkipWhile(a => a != "-r").Take(2));
    }

    [Fact]
    public void Self_contained_mode_disables_aot_and_adds_r2r_only_on_request()
    {
        var plain = PublishPlanner.BuildArguments(Request(DeploymentMode.SelfContained), DeploymentMode.SelfContained);
        var r2r = PublishPlanner.BuildArguments(Request(DeploymentMode.SelfContained, r2r: true), DeploymentMode.SelfContained);

        Assert.Contains("-p:PublishAot=false", plain);
        Assert.Equal("true", plain[plain.ToList().IndexOf("--self-contained") + 1]);
        Assert.DoesNotContain("-p:PublishReadyToRun=true", plain);
        Assert.Contains("-p:PublishTrimmed=true", plain);
        Assert.Contains("-p:PublishTrimmed=false", PublishPlanner.BuildArguments(Request(DeploymentMode.SelfContained, trim: false), DeploymentMode.SelfContained));
        Assert.Contains("-p:PublishReadyToRun=true", r2r);
    }

    [Fact]
    public void Framework_dependent_mode_is_never_self_contained()
    {
        var args = PublishPlanner.BuildArguments(Request(DeploymentMode.FrameworkDependent), DeploymentMode.FrameworkDependent).ToList();

        Assert.Equal("false", args[args.IndexOf("--self-contained") + 1]);
        Assert.Contains("-p:PublishAot=false", args);
    }

    [Theory]
    [InlineData(OptimizationPolicy.Size, "-p:OptimizationPreference=Size")]
    [InlineData(OptimizationPolicy.Speed, "-p:OptimizationPreference=Speed")]
    public void Optimization_policy_maps_to_documented_property(OptimizationPolicy policy, string expected)
    {
        Assert.Contains(expected, PublishPlanner.BuildArguments(Request(DeploymentMode.NativeAot, opt: policy), DeploymentMode.NativeAot));
    }

    [Fact]
    public void Aot_warnings_are_parsed_and_deduplicated()
    {
        var lines = new[]
        {
            @"C:\app\Program.cs(14,19): warning IL2026: Using member 'JsonSerializer.Serialize' which has 'RequiresUnreferencedCodeAttribute'. [C:\app\App.csproj]",
            @"C:\app\Program.cs(14,19): warning IL2026: Using member 'JsonSerializer.Serialize' which has 'RequiresUnreferencedCodeAttribute'. [C:\app\App.csproj]",
            @"C:\app\Program.cs(14,19): warning IL3050: Using member 'JsonSerializer.Serialize' which has 'RequiresDynamicCodeAttribute'. [C:\app\App.csproj]",
            @"ILC : error IL1005: Something unrelated",
            @"  App -> C:\app\bin\App.dll",
            @"C:\app\Program.cs(3,1): warning CS8602: Dereference of a possibly null reference.",
        };

        var issues = AotWarningParser.Parse(lines);

        Assert.Equal(new[] { "IL2026", "IL3050", "IL1005" }, issues.Select(i => i.Code));
        Assert.Equal(@"C:\app\Program.cs(14,19)", issues[0].Origin);
        Assert.DoesNotContain("App.csproj", issues[0].Message);
        Assert.True(issues[2].IsError);
    }

    [Fact]
    public void Missing_toolchain_is_distinguished_from_incompatibility()
    {
        Assert.True(AotWarningParser.LooksLikeMissingToolchain(new[] { "error : Platform linker not found. Ensure you have all the required prerequisites" }));
        Assert.False(AotWarningParser.LooksLikeMissingToolchain(new[] { "warning IL2026: something" }));
    }

    [Fact]
    public void Compile_errors_are_not_mistaken_for_aot_incompatibility()
    {
        // Regresi: analyzer IL tetap melapor saat kompilasi gagal; itu build rusak (exit 6), bukan exit 3.
        Assert.True(AotWarningParser.HasNonAotErrors(new[]
        {
            @"C:\app\Program.cs(12,1): warning IL2026: Using member ...",
            @"C:\app\Program.cs(5,10): error CS1061: 'string[]' does not contain a definition for 'Contains'",
        }));
        Assert.False(AotWarningParser.HasNonAotErrors(new[]
        {
            @"C:\app\Program.cs(12,1): warning IL2026: Using member ...",
            @"ILC : error IL1005: Something",
            @"C:\app\Program.cs(3,1): warning CS8602: Dereference of a possibly null reference.",
        }));
    }

    [Fact]
    public void Profile_is_a_bundle_and_container_is_packaging_not_runtime()
    {
        Assert.True(ProfileResolver.TryResolve("lean-production", out var production, out _));
        Assert.Equal((DeploymentMode.NativeAot, QualityProfile.Production), (production!.Mode!.Value, production.Quality!.Value));

        Assert.True(ProfileResolver.TryResolve("container", out var container, out _));
        Assert.Null(container!.Mode);
        Assert.Equal(PackageShape.Container, container.Package);
        Assert.NotEmpty(container.Notes);

        Assert.False(ProfileResolver.TryResolve("lean-turbo", out _, out var error));
        Assert.Contains("lean-production", error);
    }

    [Fact]
    public void Publish_without_target_is_refused_and_target_is_not_inferred_from_host()
    {
        var (console, _, err) = NewConsole();

        var request = PublishCommand.BuildRequest(Array.Empty<string>(), console, projectOverride: "App.csproj");

        Assert.Null(request);
        Assert.Contains("--target is required", err.ToString());
    }

    [Fact]
    public void Default_production_intent_is_native_aot()
    {
        var (console, _, _) = NewConsole();
        var request = PublishCommand.BuildRequest(new[] { "--target", "linux-x64" }, console, projectOverride: @"C:\p\App.csproj");

        Assert.NotNull(request);
        Assert.Equal(DeploymentMode.NativeAot, request!.Mode);
        Assert.Equal(QualityProfile.Production, request.Quality);
        Assert.Null(request.AllowFallback);
    }

    private static PublishRequest FromCli(params string[] args)
    {
        var (console, _, err) = NewConsole();
        var request = PublishCommand.BuildRequest(new[] { "--target", "linux-x64" }.Concat(args).ToArray(), console, projectOverride: @"C:\p\App.csproj");
        Assert.True(request is not null, err.ToString());
        return request!;
    }

    [Theory]
    [InlineData]
    [InlineData("--profile", "lean-production")]
    [InlineData("--profile", "lean-strict")]
    [InlineData("--profile", "lean-native")]
    public void Small_is_the_default_for_native(params string[] args)
    {
        var request = FromCli(args);
        Assert.Contains("-p:OptimizationPreference=Size", PublishPlanner.BuildArguments(request, request.Mode));
    }

    [Theory]
    [InlineData("--mode", "self-contained")]
    [InlineData("--profile", "lean-self-contained")]
    public void Small_is_the_default_for_self_contained(params string[] args)
    {
        var request = FromCli(args);
        var built = PublishPlanner.BuildArguments(request, request.Mode);
        foreach (var expected in new[] { "-p:PublishTrimmed=true", "-p:TrimMode=full", "-p:PublishSingleFile=true", "-p:EnableCompressionInSingleFile=true" })
            Assert.Contains(expected, built);
    }

    [Fact]
    public void Every_part_of_small_can_be_switched_off()
    {
        Assert.DoesNotContain(PublishPlanner.BuildArguments(FromCli("--opt", "balanced"), DeploymentMode.NativeAot), a => a.Contains("OptimizationPreference"));

        var full = PublishPlanner.BuildArguments(FromCli("--mode", "self-contained", "--no-trim", "--no-compress"), DeploymentMode.SelfContained);
        Assert.Contains("-p:PublishTrimmed=false", full);
        Assert.Contains("-p:EnableCompressionInSingleFile=false", full);

        var folder = PublishPlanner.BuildArguments(FromCli("--mode", "self-contained", "--package", "dir"), DeploymentMode.SelfContained);
        Assert.DoesNotContain("-p:PublishSingleFile=true", folder);
        Assert.Equal(PackageShape.Directory, FromCli().Package); // NativeAOT is one program already
    }

    [Fact]
    public void Trim_and_no_trim_together_are_refused()
    {
        var (console, _, err) = NewConsole();
        Assert.Null(PublishCommand.BuildRequest(new[] { "--target", "linux-x64", "--trim", "--no-trim" }, console, projectOverride: "App.csproj"));
        Assert.Contains("contradict", err.ToString());
    }

    private static CompatibilityIssue Issue(string code) => new(code, "m", "o", false);

    [Fact]
    public void Self_contained_is_stopped_only_by_what_breaks_that_form()
    {
        var all = new[] { Issue("IL2026"), Issue("IL3000"), Issue("IL3050") };
        string[] Codes(PublishRequest r) => PublishPlanner.SelfContainedBlockers(r, all).Select(i => i.Code).ToArray();

        Assert.Equal(new[] { "IL2026", "IL3000" }, Codes(Request(DeploymentMode.SelfContained, package: PackageShape.SingleFile)));
        Assert.Equal(new[] { "IL2026" }, Codes(Request(DeploymentMode.SelfContained)));
        Assert.Equal(new[] { "IL3000" }, Codes(Request(DeploymentMode.SelfContained, trim: false, package: PackageShape.SingleFile)));
        Assert.Empty(Codes(Request(DeploymentMode.SelfContained, trim: false)));
    }

    [Fact]
    public void The_advice_names_only_the_switches_that_help()
    {
        Assert.Equal("", PublishPlanner.SwitchesWithout(new[] { Issue("IL3050") }));
        Assert.Equal(" --no-trim", PublishPlanner.SwitchesWithout(new[] { Issue("IL2026"), Issue("IL3050") }));
        Assert.Equal(" --no-trim --package dir", PublishPlanner.SwitchesWithout(new[] { Issue("IL2026"), Issue("IL3000") }));
    }

    [Fact]
    public void Fallback_gives_up_only_the_parts_the_warnings_name()
    {
        var native = Request(DeploymentMode.NativeAot);
        (bool, PackageShape) Shape(params CompatibilityIssue[] issues) { var r = PublishPlanner.ForFallback(native, issues); return (r.Trim, r.Package); }

        Assert.Equal((true, PackageShape.SingleFile), Shape());
        Assert.Equal((true, PackageShape.SingleFile), Shape(Issue("IL3050")));
        Assert.Equal((false, PackageShape.SingleFile), Shape(Issue("IL2026")));
        Assert.Equal((false, PackageShape.Directory), Shape(Issue("IL2026"), Issue("IL3000")));
    }

    [Fact]
    public void Unused_code_is_named_as_such_only_when_nothing_else_is_wrong()
    {
        const string unused = @"C:\app\A.cs(4,2): error IDE0051: Private member 'A.B' is unused [C:\app\App.csproj]";
        const string same = @"C:\app\A.cs(4,2): error CS0414: The field 'A.B' is assigned but its value is never used [C:\app\App.csproj]";
        const string broken = @"C:\app\A.cs(9,2): error CS1061: no such member [C:\app\App.csproj]";

        Assert.Equal(1, AotWarningParser.OnlyUnusedCodeErrors(new[] { unused, same, "App.cs(1,1): warning CS0219: x" }));
        Assert.Null(AotWarningParser.OnlyUnusedCodeErrors(new[] { unused, broken }));
        Assert.Null(AotWarningParser.OnlyUnusedCodeErrors(new[] { "all good" }));
    }

    [Fact]
    public void Unused_code_is_a_warning_while_working_and_an_error_at_publish()
    {
        string Rules(string profile) => File.ReadAllText(FullStackTests.RepoFile("eng", "build", $"cure-{profile}.globalconfig"));
        foreach (var code in new[] { "IDE0005", "IDE0051", "IDE0052", "IDE0059", "CA1806", "CA1823" })
        {
            Assert.Contains($"dotnet_diagnostic.{code}.severity = warning", Rules("dev"));
            Assert.Contains($"dotnet_diagnostic.{code}.severity = error", Rules("production"));
            Assert.Contains($"dotnet_diagnostic.{code}.severity = error", Rules("strict"));
        }
        foreach (var profile in new[] { "dev", "production", "strict" })
        {
            Assert.DoesNotContain("IDE0058", Rules(profile)); // blames ordinary endpoint registrations
            foreach (var unsure in new[] { "IDE0060", "CA1812" }) Assert.DoesNotContain($"{unsure}.severity = error", Rules(profile));
        }
    }

    [Fact]
    public void Explicit_axis_options_override_the_profile_bundle()
    {
        var (console, _, _) = NewConsole();
        var request = PublishCommand.BuildRequest(
            new[] { "--target", "win-x64", "--profile", "lean-production", "--mode", "self-contained", "--opt", "speed" },
            console, projectOverride: @"C:\p\App.csproj");

        Assert.Equal((DeploymentMode.SelfContained, QualityProfile.Production, OptimizationPolicy.Speed),
            (request!.Mode, request.Quality, request.Optimization));
    }

    [Fact]
    public void Framework_dependent_can_never_be_a_fallback()
    {
        var (console, _, err) = NewConsole();
        var request = PublishCommand.BuildRequest(
            new[] { "--target", "linux-x64", "--allow-fallback", "framework-dependent" }, console, projectOverride: "App.csproj");

        Assert.Null(request);
        Assert.Contains("self-contained", err.ToString());
    }

    [Fact]
    public void Manifest_round_trips_and_records_runtime_requirements()
    {
        var manifest = new PublishManifest
        {
            ApplicationName = "App", RuntimeIdentifier = "linux-x64", DeploymentMode = "native-aot",
            RequestedDeploymentMode = "native-aot", NativeAot = true, SelfContained = null,
            RequiresInstalledDotnetRuntime = false, RequiresCoreClr = false, RequiresJit = false,
            Artifacts = { new ManifestArtifact { Path = "App", Bytes = 10, Category = "MainExecutable", Sha256 = "ab" } },
            TotalBytes = 10,
        };

        var json = ManifestStore.Serialize(manifest);
        var back = ManifestStore.Deserialize(json)!;

        Assert.Contains("\"requiresInstalledDotnetRuntime\": false", json);
        Assert.Contains("\"selfContained\": null", json);
        Assert.Equal("native-aot", back.DeploymentMode);
        Assert.Equal("not-run", back.CleanEnvironmentTest.Status); // publish sukses bukan bukti portabel
        Assert.Single(back.Artifacts);
    }

    [Fact]
    public void Container_description_states_whether_a_runtime_is_inside()
    {
        TargetInfo.TryParse("linux-x64", out var glibc, out _);
        TargetInfo.TryParse("linux-musl-x64", out var musl, out _);

        var native = ContainerFile.Describe(glibc!, DeploymentMode.NativeAot);
        var fdd = ContainerFile.Describe(musl!, DeploymentMode.FrameworkDependent);

        Assert.False(native.IncludesDotnetRuntime);
        Assert.Contains("runtime-deps", native.BaseImage);
        Assert.True(fdd.IncludesDotnetRuntime);
        Assert.EndsWith("-alpine", fdd.BaseImage);
        Assert.Contains("USER $APP_UID", ContainerFile.Render(native, "App", DeploymentMode.NativeAot));
    }
}

public class SizeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cure-tests-" + Guid.NewGuid().ToString("N"));

    public SizeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private void Write(string relative, int bytes)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }

    [Fact]
    public void Inventory_measures_whole_directory_not_only_main_executable()
    {
        Write("App", 1000);
        Write("App.dbg", 300);
        Write("libe_sqlite3.so", 200);
        Write("libcoreclr.so", 50);
        Write("appsettings.json", 7);
        Write(ProductInfo.ManifestFileName, 999); // manifest sendiri tidak dihitung

        var files = ArtifactInventory.Scan(_dir, "App");
        var summary = SizeSummary.From(files);

        Assert.Equal(5, files.Count);
        Assert.Equal(1000, summary.MainExecutable);
        Assert.Equal(300, summary.Symbols);
        Assert.Equal(200, summary.NativeDependencies);
        Assert.Equal(50, summary.RuntimeComponents);
        Assert.Equal(7, summary.Other);
        Assert.Equal(1557, summary.Total);
        Assert.All(files, f => Assert.Equal(64, f.Sha256.Length));
    }

    [Fact]
    public void Report_shows_measured_delta_only_against_equivalent_baseline()
    {
        var summary = new SizeSummary(900, 0, 0, 0, 0, 0, 900, 1);
        SizeReportInput Input(SizeBaseline baseline) => new("App", "linux-x64", "native-aot", "note", summary, false,
            "not applicable (NativeAOT)", true, "full", "balanced", Array.Empty<string>(), baseline);

        var same = SizeReport.Render(Input(new SizeBaseline { RuntimeIdentifier = "linux-x64", DeploymentMode = "native-aot", TotalBytes = 1000 }));
        var different = SizeReport.Render(Input(new SizeBaseline { RuntimeIdentifier = "linux-x64", DeploymentMode = "framework-dependent", TotalBytes = 100 }));

        Assert.Contains("-10.00%", same);
        Assert.Contains("measured", same);
        Assert.Contains("NOT comparable", different);
        Assert.DoesNotContain("%", different.Split("NOT comparable")[1].Split('\n')[0]);
    }
}

public class CliTests
{
    private static async Task<(int Code, string Out, string Err)> Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        int code = await CliApp.RunAsync(args, new CureConsole(o, e));
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public async Task Help_lists_commands_and_exits_zero()
    {
        var (code, output, _) = await Run("--help");

        Assert.Equal(ExitCodes.Ok, code);
        foreach (var command in new[] { "new", "dev", "build", "test", "publish", "doctor", "diagnostics", "benchmark" })
            Assert.Contains(command, output);
    }

    [Theory]
    [InlineData("new")]
    [InlineData("dev")]
    [InlineData("build")]
    [InlineData("test")]
    [InlineData("publish")]
    [InlineData("smoke")]
    [InlineData("doctor")]
    [InlineData("diagnostics")]
    [InlineData("benchmark")]
    [InlineData("autoimport")]
    public async Task Every_command_supports_help(string command)
    {
        var (code, output, _) = await Run(command, "--help");

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains(command, output);
    }

    [Fact]
    public async Task Unknown_command_is_usage_error_with_next_step()
    {
        var (code, _, err) = await Run("frobnicate");

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("error:", err);
        Assert.Contains("next step", err);
    }

    [Fact]
    public async Task Unknown_option_is_usage_error()
    {
        var (code, _, err) = await Run("publish", "--target", "linux-x64", "--turbo");

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--turbo", err);
    }

    [Fact]
    public async Task New_rejects_unknown_kind_and_unsafe_name()
    {
        Assert.Equal(ExitCodes.Usage, (await Run("new", "webforms", "x")).Code);
        Assert.Equal(ExitCodes.Usage, (await Run("new", "api", "../evil")).Code);
        Assert.Equal(ExitCodes.Usage, (await Run("new", "api")).Code);
    }

    [Fact]
    public async Task Single_quotes_left_by_cmd_are_explained_before_the_sdk_runs()
    {
        var o = new StringWriter();
        var e = new StringWriter();
        int code = await CliApp.RunAsync(new[] { "build", "'-p:CureQualityProfile=strict'", "--no-incremental" }, new CureConsole(o, e));

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("cmd.exe", o.ToString() + e);
        Assert.Contains("without quotes: -p:CureQualityProfile=strict", o.ToString() + e);
    }

    [Fact]
    public void Arguments_after_separator_are_passed_through_untouched()
    {
        var reader = ArgReader.Parse(new[] { "--project", "a.csproj", "--", "--verbose", "x" },
            new[] { "project" }, Array.Empty<string>(), forwardUnknown: false, out var error);

        Assert.Null(error);
        Assert.Equal("a.csproj", reader!.Value("project"));
        Assert.Equal(new[] { "--verbose", "x" }, reader.Passthrough);
    }

    [Fact]
    public void Value_option_without_value_is_an_error()
    {
        var reader = ArgReader.Parse(new[] { "--target" }, new[] { "target" }, Array.Empty<string>(), forwardUnknown: false, out var error);

        Assert.Null(reader);
        Assert.Contains("--target", error);
    }

    [Theory]
    [InlineData("IL2026", "compatibility")]
    [InlineData("NU1903", "security")]
    [InlineData("CA1848", "performance")]
    [InlineData("CS8602", "correctness")]
    [InlineData("CURE1001", "correctness")]
    [InlineData("CURE3001", "compatibility")]
    public void Findings_are_kept_in_separate_categories(string code, string category)
    {
        Assert.Equal(category, SdkCommands.Categorize(code));
    }

    [Fact]
    public void Console_distinguishes_errors_warnings_and_info()
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var console = new CureConsole(o, e);

        console.Info("a");
        console.Warn("b");
        console.Error("c", "d");

        Assert.StartsWith("info: a", o.ToString());
        Assert.Contains("warning: b", e.ToString());
        Assert.Contains("error: c", e.ToString());
        Assert.Equal((1, 1), (console.ErrorCount, console.WarningCount));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("en", false)]
    [InlineData("en-US", false)]
    [InlineData("idaho", false)]
    [InlineData("id", true)]
    [InlineData("ID", true)]
    [InlineData("id-ID", true)]
    [InlineData("id_ID.UTF-8", true)]
    public void Language_is_english_unless_indonesian_is_asked_for(string? value, bool indonesian)
    {
        Assert.Equal(indonesian, L.Detect(value));
    }

    [Fact]
    public async Task Messages_are_english_by_default()
    {
        var (_, help, _) = await Run("--help");
        var (_, _, err) = await Run("publish");

        Assert.Contains("Usage: cure <command>", help);
        Assert.Contains("CURE_LANG=id", help);
        Assert.Contains("--target is required", err);
        Assert.DoesNotContain("wajib", err);
    }
}
