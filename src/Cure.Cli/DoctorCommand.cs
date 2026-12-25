using System.Text.Json;
using Cure.Core;
using Cure.Publish;

namespace Cure.Cli;

/// <summary>CLI-006: laporkan masalah SDK, target framework, toolchain, dan lingkungan.</summary>
public static class DoctorCommand
{
    private enum Level { Ok, Warn, Fail }

    public static async Task<int> RunAsync(IReadOnlyList<string> args, CureConsole console, CancellationToken ct)
    {
        var reader = CliApp.ParseOrReport(args, new[] { "project" }, Array.Empty<string>(), forwardUnknown: false, console, "doctor");
        if (reader is null) return ExitCodes.Usage;

        int failures = 0;
        void Report(Level level, string what, string? nextStep = null)
        {
            string tag = level switch { Level.Ok => "[ ok ]", Level.Warn => "[warn]", _ => "[FAIL]" };
            console.Plain($"{tag} {what}");
            if (nextStep is not null && level != Level.Ok) console.Plain(L.T("       next step: ", "       langkah berikutnya: ") + nextStep);
            if (level == Level.Fail) failures++;
        }

        var host = HostInfo.Current;
        console.Plain($"{ProductInfo.ProductName} doctor - host {host.Rid}");

        // SDK
        var sdk = await ProcessRunner.RunAsync("dotnet", new[] { "--version" }, cancellationToken: ct).ConfigureAwait(false);
        string? sdkVersion = sdk.Started && sdk.ExitCode == 0 && sdk.Output.Count > 0 ? sdk.Output[0].Trim() : null;
        if (sdkVersion is null)
        {
            var detail = sdk.Started ? string.Join(" ", sdk.Output.Take(3)) : L.T("not on PATH", "tidak ada di PATH");
            Report(Level.Fail, L.T($"The .NET SDK is not usable ({detail}).", $".NET SDK tidak bisa dipakai ({detail})."), L.T("install a .NET SDK that matches global.json, then try again.", "pasang .NET SDK yang cocok dengan global.json, lalu ulangi."));
        }
        else
        {
            Report(Level.Ok, $".NET SDK {sdkVersion}");
            if (!sdkVersion.StartsWith("10.", StringComparison.Ordinal))
                Report(Level.Warn, L.T($"{ProductInfo.ProductName} 0.1 is validated on SDK 10.x; SDK {sdkVersion} is untested.", $"{ProductInfo.ProductName} 0.1 divalidasi pada SDK 10.x; SDK {sdkVersion} belum diuji."));
        }

        // Pin global.json
        var globalJson = FindUpwards(Directory.GetCurrentDirectory(), "global.json");
        if (globalJson is null)
        {
            Report(Level.Warn, L.T("No global.json; the SDK version is not pinned.", "Tidak ada global.json; versi SDK tidak dipin."), L.T("add a global.json so the build can be repeated exactly.", "tambahkan global.json agar build bisa diulang persis."));
        }
        else
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(globalJson));
                var pinned = doc.RootElement.GetProperty("sdk").GetProperty("version").GetString();
                Report(Level.Ok, L.T($"global.json pins SDK {pinned} ({globalJson})", $"global.json mem-pin SDK {pinned} ({globalJson})"));
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                Report(Level.Fail, L.T($"global.json could not be read: {globalJson}", $"global.json tidak bisa dibaca: {globalJson}"), L.T("fix the JSON and make sure sdk.version is present.", "perbaiki JSON dan pastikan ada sdk.version."));
            }
        }

        // Proyek dan target framework
        var projectPath = reader.Value("project");
        string? project = projectPath is not null && File.Exists(projectPath)
            ? Path.GetFullPath(projectPath)
            : Directory.GetFiles(Directory.GetCurrentDirectory(), "*.csproj").FirstOrDefault();
        if (project is null)
        {
            Report(Level.Ok, L.T("No project in this folder; project checks skipped.", "Tidak ada proyek di folder ini; pemeriksaan proyek dilewati."));
        }
        else if (sdkVersion is not null)
        {
            var facts = await EnvironmentProbe.ReadProjectAsync(project, ct).ConfigureAwait(false);
            if (facts is null)
                Report(Level.Fail, L.T($"The project could not be evaluated: {project}", $"Proyek tidak bisa dievaluasi: {project}"), L.T("run 'dotnet restore' and check the MSBuild errors.", "jalankan 'dotnet restore' dan periksa error MSBuild."));
            else if (!facts.TargetFramework.StartsWith("net", StringComparison.Ordinal) || facts.TargetFramework.Length == 0)
                Report(Level.Fail, L.T($"Target framework '{facts.TargetFramework}' is not recognised in {Path.GetFileName(project)}.", $"Target framework '{facts.TargetFramework}' tidak dikenali di {Path.GetFileName(project)}."), L.T("set <TargetFramework>net10.0</TargetFramework>.", "setel <TargetFramework>net10.0</TargetFramework>."));
            else
                Report(Level.Ok, L.T($"Project {facts.AssemblyName}: {facts.TargetFramework}", $"Proyek {facts.AssemblyName}: {facts.TargetFramework}"));
        }

        // Workload
        if (sdkVersion is not null)
        {
            var workloads = await ProcessRunner.RunAsync("dotnet", new[] { "workload", "list" }, cancellationToken: ct).ConfigureAwait(false);
            Report(workloads.ExitCode == 0 ? Level.Ok : Level.Warn,
                workloads.ExitCode == 0 ? L.T("Workload list read (NativeAOT needs no extra workload).", "Daftar workload terbaca (NativeAOT tidak butuh workload tambahan).") : L.T("The workload list could not be read.", "Daftar workload tidak terbaca."));
        }

        // Toolchain native untuk NativeAOT
        if (host.Os == "win")
        {
            var vswhere = Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? @"C:\Program Files (x86)", "Microsoft Visual Studio", "Installer", "vswhere.exe");
            bool found = false;
            if (File.Exists(vswhere))
            {
                var vs = await ProcessRunner.RunAsync(vswhere, new[] { "-products", "*", "-requires", "Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "-property", "displayName" }, cancellationToken: ct).ConfigureAwait(false);
                found = vs.ExitCode == 0 && vs.Output.Any(l => l.Trim().Length > 0);
            }
            Report(found ? Level.Ok : Level.Warn,
                found ? L.T("C++ toolchain (MSVC) found: NativeAOT for win-* targets can be built.", "Toolchain C++ (MSVC) ada: NativeAOT untuk target win-* bisa dibangun.") : L.T("C++ toolchain (MSVC) not found: NativeAOT for win-* cannot be built.", "Toolchain C++ (MSVC) tidak ditemukan: NativeAOT untuk win-* tidak bisa dibangun."),
                L.T("install the 'Desktop development with C++' workload through the Visual Studio Installer.", "pasang workload 'Desktop development with C++' lewat Visual Studio Installer."));

            var wsl = await EnvironmentProbe.WslAsync().ConfigureAwait(false);
            if (wsl.Status is ProbeStatus.TimedOut or ProbeStatus.Refused)
            {
                var said = wsl.Output ?? L.T("no answer in time", "tidak menjawab tepat waktu");
                Report(Level.Warn, L.T($"WSL is installed but did not start: {said}", $"WSL terpasang tetapi tidak menyala: {said}"),
                    L.T("run 'wsl -e true' until it returns without an error, then run doctor again. No Linux yet? wsl --install", "jalankan 'wsl -e true' sampai selesai tanpa error, lalu ulangi doctor. Belum ada Linux? wsl --install"));
            }
            else if (!wsl.Works)
            {
                Report(Level.Warn, L.T("WSL is not available: NativeAOT for linux-* needs a Linux host (NativeAOT does not cross operating systems).", "WSL tidak tersedia: NativeAOT untuk linux-* butuh host Linux (NativeAOT tidak lintas OS)."),
                    L.T("install WSL (wsl --install) or build on a Linux host or CI.", "pasang WSL (wsl --install) atau bangun di CI/host Linux."));
            }
            else
            {
                // WSL yang hidup belum berarti bisa membangun: periksa isinya, jangan diasumsikan.
                Report(Level.Ok, L.T("WSL is available: linux-* artifacts can be tested there.", "WSL tersedia: artefak linux-* bisa diuji di sana."));
                bool wslDotnet = await EnvironmentProbe.CommandWorksAsync("wsl", "-e", "sh", "-lc", "command -v dotnet").ConfigureAwait(false);
                bool wslClang = await EnvironmentProbe.CommandWorksAsync("wsl", "-e", "sh", "-lc", "command -v clang").ConfigureAwait(false);
                Report(wslDotnet && wslClang ? Level.Ok : Level.Warn,
                    wslDotnet && wslClang
                        ? L.T("WSL has the .NET SDK and clang: NativeAOT for linux-* can be built there.", "WSL punya .NET SDK dan clang: NativeAOT untuk linux-* bisa dibangun di sana.")
                        : L.T($"WSL cannot build NativeAOT for linux-* yet (.NET SDK: {(wslDotnet ? "found" : "missing")}, clang: {(wslClang ? "found" : "missing")}). Self-contained linux-* can still be published from Windows.", $"WSL belum bisa membangun NativeAOT linux-* (.NET SDK: {(wslDotnet ? "ada" : "tidak ada")}, clang: {(wslClang ? "ada" : "tidak ada")}). Self-contained linux-* tetap bisa dipublish dari Windows."),
                    L.T("inside WSL: install the .NET SDK, then 'sudo apt install clang zlib1g-dev'.", "di dalam WSL: pasang .NET SDK, lalu 'sudo apt install clang zlib1g-dev'."));
                bool qemu = await EnvironmentProbe.CommandWorksAsync("wsl", "-e", "sh", "-lc", "command -v qemu-aarch64-static || command -v qemu-aarch64").ConfigureAwait(false);
                Report(qemu ? Level.Ok : Level.Warn,
                    qemu ? L.T("arm64 emulator found in WSL: linux-arm64 artifacts can be tested.", "Emulator arm64 ada di WSL: artefak linux-arm64 bisa diuji.") : L.T("No arm64 emulator in WSL: linux-arm64 artifacts cannot be tested on this machine.", "Emulator arm64 tidak ada di WSL: artefak linux-arm64 tidak bisa diuji di mesin ini."),
                    L.T("inside WSL: sudo apt install qemu-user-static", "di dalam WSL: sudo apt install qemu-user-static"));
            }
        }
        else
        {
            bool clang = await EnvironmentProbe.CommandWorksAsync("clang", "--version").ConfigureAwait(false);
            Report(clang ? Level.Ok : Level.Warn,
                clang ? L.T("clang found: NativeAOT can be built.", "clang ada: NativeAOT bisa dibangun.") : L.T("clang not found: NativeAOT cannot be built.", "clang tidak ditemukan: NativeAOT tidak bisa dibangun."),
                host.Os == "osx" ? "macOS: xcode-select --install" : "Debian/Ubuntu: sudo apt install clang zlib1g-dev");
        }

        bool docker = await EnvironmentProbe.CommandWorksAsync("docker", "version").ConfigureAwait(false);
        Report(docker ? Level.Ok : Level.Warn,
            docker ? L.T("Docker is running: clean-machine tests and container packaging are available.", "Docker aktif: uji mesin bersih dan kemasan container tersedia.") : L.T("Docker is not running: clean-machine tests use WSL or the host, and container images cannot be built.", "Docker tidak aktif: uji mesin bersih memakai WSL/host, dan image container tidak bisa dibangun."),
            L.T("start Docker when you need a container image or a truly clean test environment.", "nyalakan Docker bila butuh image container atau lingkungan uji yang benar-benar bersih."));

        console.Plain("");
        if (failures > 0)
        {
            console.Error(L.T($"{failures} blocking problem(s).", $"{failures} masalah menghalangi."), L.T("follow the next step on each [FAIL] line above.", "kerjakan langkah berikutnya pada baris [FAIL] di atas."));
            return ExitCodes.Failure;
        }
        console.Plain(L.T("Nothing is blocking.", "Tidak ada masalah yang menghalangi."));
        return ExitCodes.Ok;
    }

    private static string? FindUpwards(string start, string fileName)
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, fileName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
