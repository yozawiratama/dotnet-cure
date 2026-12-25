using Cure.Core;

namespace Cure.Publish;

/// <summary>
/// Uji asap di lingkungan target (DEP-013, PUB-008). Jujur soal kebersihan:
/// "passed-clean" hanya bila terbukti tidak ada .NET di lingkungan uji;
/// selain itu "passed-unclean". Publish yang sukses tidak pernah dianggap portabel (PUB-009).
/// </summary>
public sealed class CleanTargetSmoke
{
    private readonly CureConsole _console;
    private readonly HostInfo _host;

    public CleanTargetSmoke(CureConsole console, HostInfo? host = null)
    {
        _console = console;
        _host = host ?? HostInfo.Current;
    }

    public async Task<int> RunAsync(string publishDirectory, TimeSpan timeout, IReadOnlyList<string> appArguments, CancellationToken ct = default)
    {
        var manifestPath = Path.Combine(publishDirectory, ProductInfo.ManifestFileName);
        var manifest = ManifestStore.Load(manifestPath);
        if (manifest is null)
        {
            _console.Error(L.T($"No manifest found in {publishDirectory}.", $"Manifest tidak ditemukan di {publishDirectory}."), L.T($"run '{ProductInfo.CommandName} publish' first.", $"jalankan '{ProductInfo.CommandName} publish' dulu."));
            return ExitCodes.Usage;
        }

        var result = await ExecuteAsync(publishDirectory, manifest, timeout, appArguments, ct).ConfigureAwait(false);
        manifest.CleanEnvironmentTest = result;
        result.AtUtc = DateTime.UtcNow.ToString("O");
        ManifestStore.Save(manifestPath, manifest);

        switch (result.Status)
        {
            case "passed-clean":
                _console.Info(L.T($"PASSED in a clean environment: {result.Environment}", $"LULUS di lingkungan bersih: {result.Environment}"));
                return ExitCodes.Ok;
            case "passed-unclean":
                _console.Warn(L.T($"The application ran, but the test environment is NOT proven clean: {result.Environment}. {result.Detail}", $"Aplikasi jalan, tetapi lingkungan uji TIDAK terbukti bersih: {result.Environment}. {result.Detail}"));
                return ExitCodes.Ok;
            case "not-applicable":
                _console.Warn(L.T($"The clean-machine test does not apply: {result.Detail}", $"Uji mesin bersih tidak berlaku: {result.Detail}"));
                return ExitCodes.Ok;
            case "not-run" when result.Environment == "wsl":
                _console.Error(L.T($"The test could not be run: {result.Detail}", $"Uji tidak bisa dijalankan: {result.Detail}"), L.T("run 'wsl -e true' until it returns without an error, then try again.", "jalankan 'wsl -e true' sampai selesai tanpa error, lalu ulangi."));
                return ExitCodes.SmokeFailed;
            case "not-run":
                _console.Error(L.T($"The test could not be run: {result.Detail}", $"Uji tidak bisa dijalankan: {result.Detail}"), L.T("prepare a matching target environment (WSL, Docker, or the target machine), then try again.", "siapkan lingkungan target yang cocok (WSL, Docker, atau mesin target), lalu ulangi."));
                return ExitCodes.SmokeFailed;
            default:
                if (result.Detail?.Contains("ICU", StringComparison.Ordinal) == true)
                    _console.Error(L.T($"FAILED in {result.Environment}: the target environment has no libicu.", $"GAGAL di {result.Environment}: lingkungan target tidak punya libicu."),
                        L.T("install libicu on the target, or publish again with --invariant-globalization.", "pasang libicu di target, atau publish ulang dengan --invariant-globalization."));
                else if (result.Detail?.Contains("libssl", StringComparison.Ordinal) == true)
                    _console.Error(L.T($"FAILED in {result.Environment}: the target environment has no OpenSSL (libssl).", $"GAGAL di {result.Environment}: lingkungan target tidak punya OpenSSL (libssl)."),
                        L.T("install OpenSSL on the target; applications that use cryptography or HTTPS need it.", "pasang OpenSSL di target; aplikasi yang memakai kriptografi/HTTPS membutuhkannya."));
                else
                    _console.Error(L.T($"FAILED in {result.Environment}: {result.Detail}", $"GAGAL di {result.Environment}: {result.Detail}"));
                return ExitCodes.SmokeFailed;
        }
    }

    private async Task<CleanEnvironmentTest> ExecuteAsync(string dir, PublishManifest m, TimeSpan timeout, IReadOnlyList<string> appArgs, CancellationToken ct)
    {
        if (m.RequiresInstalledDotnetRuntime)
            return new CleanEnvironmentTest { Status = "not-applicable", Detail = "framework-dependent mode requires a .NET Runtime on the target by design." };

        var exe = m.Artifacts.FirstOrDefault(a => a.Category == "MainExecutable");
        if (exe is null)
            return new CleanEnvironmentTest { Status = "not-run", Detail = "the main executable is not in the manifest." };
        var exePath = Path.Combine(dir, exe.Path);
        var args = appArgs.Count > 0 ? appArgs : new[] { "--smoke" };

        // 1) Docker: lingkungan paling bersih bila tersedia.
        if (m.Os == "linux" && await EnvironmentProbe.CommandWorksAsync("docker", "version").ConfigureAwait(false))
        {
            string image = m.Libc == "musl" ? "alpine:3.21" : "debian:bookworm-slim";
            var dockerArgs = new List<string> { "run", "--rm", "--platform", m.Architecture == "arm64" ? "linux/arm64" : "linux/amd64",
                "-v", Path.GetFullPath(dir) + ":/app:ro", image, "/app/" + exe.Path };
            dockerArgs.AddRange(args);
            return await RunAndJudgeAsync("docker", dockerArgs, $"docker:{image}", clean: true, timeout, ct).ConfigureAwait(false);
        }

        // 2) Target Linux dari host Windows: WSL.
        if (m.Os == "linux" && _host.Os == "win")
        {
            if (WslProblem(await EnvironmentProbe.WslAsync().ConfigureAwait(false)) is { } problem) return problem;
            if (m.Libc == "musl")
                return new CleanEnvironmentTest { Status = "not-run", Detail = "a musl target needs a musl environment (Alpine); the default WSL distro uses glibc." };
            var wslExe = await EnvironmentProbe.ToWslPathAsync(exePath).ConfigureAwait(false);
            if (wslExe is null) return new CleanEnvironmentTest { Status = "not-run", Detail = "the WSL path of the executable could not be determined." };

            var dotnet = await EnvironmentProbe.ProbeAsync(EnvironmentProbe.WslStartTimeout, "wsl", "-e", "sh", "-c", "command -v dotnet || ls /usr/share/dotnet /usr/lib/dotnet 2>/dev/null | grep -q .").ConfigureAwait(false);
            var wslArgs = new List<string> { "-e" };
            if (m.Architecture != _host.Architecture)
            {
                if (!await EnvironmentProbe.CommandWorksAsync("wsl", "-e", "sh", "-c", "command -v qemu-aarch64-static || command -v qemu-aarch64").ConfigureAwait(false))
                    return new CleanEnvironmentTest { Status = "not-run", Detail = $"target {m.RuntimeIdentifier} has a different architecture and the qemu-user emulator is not installed in WSL." };
                wslArgs.AddRange(new[] { "sh", "-c", "exec $(command -v qemu-aarch64-static || command -v qemu-aarch64) -L /usr/aarch64-linux-gnu \"$0\" \"$@\"", wslExe });
            }
            else
            {
                wslArgs.Add(wslExe);
            }
            wslArgs.AddRange(args);
            string env = "wsl" + (m.Architecture != _host.Architecture ? "+qemu" : "");
            var r = await RunAndJudgeAsync("wsl", wslArgs, env, clean: ProvenAbsent(dotnet), timeout, ct).ConfigureAwait(false);
            if (r.Status == "passed-unclean")
                r.Detail = dotnet.Works
                    ? ".NET is installed in this WSL distro, so cleanliness is not proven."
                    : "WSL did not say whether .NET is installed, so cleanliness is not proven.";
            return r;
        }

        // 3) Target sama dengan host: jalankan dengan lingkungan yang disterilkan dari .NET.
        if (m.Os == _host.Os && m.Architecture == _host.Architecture)
        {
            var env = new Dictionary<string, string?>
            {
                ["DOTNET_ROOT"] = null, ["DOTNET_ROOT_X64"] = null, ["DOTNET_ROOT_ARM64"] = null,
                ["DOTNET_HOST_PATH"] = null, ["MSBuildSDKsPath"] = null,
                ["PATH"] = string.Join(Path.PathSeparator, (Environment.GetEnvironmentVariable("PATH") ?? "")
                    .Split(Path.PathSeparator)
                    .Where(p => p.Length > 0 && !p.Contains("dotnet", StringComparison.OrdinalIgnoreCase))),
            };
            var r = await RunAndJudgeAsync(exePath, args, "host (.NET variables removed)", clean: false, timeout, ct, env).ConfigureAwait(false);
            if (r.Status == "passed-unclean") r.Detail = "this host has the .NET SDK installed; it is not a clean machine, only a process without .NET variables.";
            return r;
        }

        return new CleanEnvironmentTest { Status = "not-run", Detail = $"no environment can run target {m.RuntimeIdentifier} from host {_host.Rid}." };
    }

    /// <summary>Hanya jawaban "tidak ketemu" (kode 1) yang membuktikan ketiadaan. Tidak menjawab bukan bukti.</summary>
    public static bool ProvenAbsent(ProbeResult lookup) => lookup is { Status: ProbeStatus.Refused, ExitCode: 1 };

    /// <summary>Null bila WSL menjawab. Selain itu: sebab yang sebenarnya, bukan selalu "tidak ada".</summary>
    public static CleanEnvironmentTest? WslProblem(ProbeResult wsl) => wsl.Status switch
    {
        ProbeStatus.Works => null,
        ProbeStatus.NotFound => new CleanEnvironmentTest { Status = "not-run", Detail = "the target is linux but neither WSL nor Docker is available on this host." },
        ProbeStatus.TimedOut => new CleanEnvironmentTest { Status = "not-run", Environment = "wsl", Detail = $"WSL is installed but did not answer within {EnvironmentProbe.WslStartTimeout.TotalSeconds:0} seconds." },
        _ => new CleanEnvironmentTest { Status = "not-run", Environment = "wsl", Detail = $"WSL is installed but could not start (exit code {wsl.ExitCode}): {wsl.Output ?? "no message"}" },
    };

    private async Task<CleanEnvironmentTest> RunAndJudgeAsync(
        string file, IReadOnlyList<string> args, string environment, bool clean, TimeSpan timeout, CancellationToken ct,
        IReadOnlyDictionary<string, string?>? env = null)
    {
        _console.Detail(ProcessRunner.Describe(file, args));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            var r = await ProcessRunner.RunAsync(file, args, onLine: l => _console.Detail(EnvironmentProbe.StripNul(l)), environment: env, cancellationToken: cts.Token).ConfigureAwait(false);
            if (!r.Started)
                return new CleanEnvironmentTest { Status = "not-run", Environment = environment, Detail = r.Output.FirstOrDefault() };
            if (r.ExitCode == 0)
                return new CleanEnvironmentTest { Status = clean ? "passed-clean" : "passed-unclean", Environment = environment };
            // Baris sebab ("Process terminated. ...") ada di awal keluaran, bukan di ekornya.
            var cause = r.Output.FirstOrDefault(l => l.Contains("Process terminated", StringComparison.Ordinal)
                || l.Contains("No usable version of libssl", StringComparison.Ordinal));
            var tail = (cause is null ? "" : EnvironmentProbe.StripNul(cause) + " | ")
                + string.Join(" | ", r.Output.TakeLast(5).Select(EnvironmentProbe.StripNul));
            return new CleanEnvironmentTest { Status = "failed", Environment = environment, Detail = $"exit code {r.ExitCode}. {tail}" };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new CleanEnvironmentTest { Status = "failed", Environment = environment, Detail = $"did not finish within {timeout.TotalSeconds:0} seconds." };
        }
    }
}
