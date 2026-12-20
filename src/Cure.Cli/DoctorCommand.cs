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
            if (nextStep is not null && level != Level.Ok) console.Plain($"       langkah berikutnya: {nextStep}");
            if (level == Level.Fail) failures++;
        }

        var host = HostInfo.Current;
        console.Plain($"{ProductInfo.ProductName} doctor - host {host.Rid}");

        // SDK
        var sdk = await ProcessRunner.RunAsync("dotnet", new[] { "--version" }, cancellationToken: ct).ConfigureAwait(false);
        string? sdkVersion = sdk.Started && sdk.ExitCode == 0 && sdk.Output.Count > 0 ? sdk.Output[0].Trim() : null;
        if (sdkVersion is null)
        {
            var detail = sdk.Started ? string.Join(" ", sdk.Output.Take(3)) : "tidak ada di PATH";
            Report(Level.Fail, $".NET SDK tidak bisa dipakai ({detail}).", "pasang .NET SDK yang cocok dengan global.json, lalu ulangi.");
        }
        else
        {
            Report(Level.Ok, $".NET SDK {sdkVersion}");
            if (!sdkVersion.StartsWith("10.", StringComparison.Ordinal))
                Report(Level.Warn, $"{ProductInfo.ProductName} 0.1 divalidasi pada SDK 10.x; SDK {sdkVersion} belum diuji.");
        }

        // Pin global.json
        var globalJson = FindUpwards(Directory.GetCurrentDirectory(), "global.json");
        if (globalJson is null)
        {
            Report(Level.Warn, "Tidak ada global.json; versi SDK tidak dipin.", "tambahkan global.json agar build bisa diulang persis.");
        }
        else
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(globalJson));
                var pinned = doc.RootElement.GetProperty("sdk").GetProperty("version").GetString();
                Report(Level.Ok, $"global.json mem-pin SDK {pinned} ({globalJson})");
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                Report(Level.Fail, $"global.json tidak bisa dibaca: {globalJson}", "perbaiki JSON dan pastikan ada sdk.version.");
            }
        }

        // Proyek dan target framework
        var projectPath = reader.Value("project");
        string? project = projectPath is not null && File.Exists(projectPath)
            ? Path.GetFullPath(projectPath)
            : Directory.GetFiles(Directory.GetCurrentDirectory(), "*.csproj").FirstOrDefault();
        if (project is null)
        {
            Report(Level.Ok, "Tidak ada proyek di folder ini; pemeriksaan proyek dilewati.");
        }
        else if (sdkVersion is not null)
        {
            var facts = await EnvironmentProbe.ReadProjectAsync(project, ct).ConfigureAwait(false);
            if (facts is null)
                Report(Level.Fail, $"Proyek tidak bisa dievaluasi: {project}", "jalankan 'dotnet restore' dan periksa error MSBuild.");
            else if (!facts.TargetFramework.StartsWith("net", StringComparison.Ordinal) || facts.TargetFramework.Length == 0)
                Report(Level.Fail, $"Target framework '{facts.TargetFramework}' tidak dikenali di {Path.GetFileName(project)}.", "setel <TargetFramework>net10.0</TargetFramework>.");
            else
                Report(Level.Ok, $"Proyek {facts.AssemblyName}: {facts.TargetFramework}");
        }

        // Workload
        if (sdkVersion is not null)
        {
            var workloads = await ProcessRunner.RunAsync("dotnet", new[] { "workload", "list" }, cancellationToken: ct).ConfigureAwait(false);
            Report(workloads.ExitCode == 0 ? Level.Ok : Level.Warn,
                workloads.ExitCode == 0 ? "Daftar workload terbaca (NativeAOT tidak butuh workload tambahan)." : "Daftar workload tidak terbaca.");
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
                found ? "Toolchain C++ (MSVC) ada: NativeAOT untuk target win-* bisa dibangun." : "Toolchain C++ (MSVC) tidak ditemukan: NativeAOT untuk win-* tidak bisa dibangun.",
                "pasang workload 'Desktop development with C++' lewat Visual Studio Installer.");

            bool wsl = await EnvironmentProbe.CommandWorksAsync("wsl", "-e", "true").ConfigureAwait(false);
            if (!wsl)
            {
                Report(Level.Warn, "WSL tidak tersedia: NativeAOT untuk linux-* butuh host Linux (NativeAOT tidak lintas OS).",
                    "pasang WSL (wsl --install) atau bangun di CI/host Linux.");
            }
            else
            {
                // WSL yang hidup belum berarti bisa membangun: periksa isinya, jangan diasumsikan.
                Report(Level.Ok, "WSL tersedia: artefak linux-* bisa diuji di sana.");
                bool wslDotnet = await EnvironmentProbe.CommandWorksAsync("wsl", "-e", "sh", "-lc", "command -v dotnet").ConfigureAwait(false);
                bool wslClang = await EnvironmentProbe.CommandWorksAsync("wsl", "-e", "sh", "-lc", "command -v clang").ConfigureAwait(false);
                Report(wslDotnet && wslClang ? Level.Ok : Level.Warn,
                    wslDotnet && wslClang
                        ? "WSL punya .NET SDK dan clang: NativeAOT untuk linux-* bisa dibangun di sana."
                        : $"WSL belum bisa membangun NativeAOT linux-* (.NET SDK: {(wslDotnet ? "ada" : "tidak ada")}, clang: {(wslClang ? "ada" : "tidak ada")}). Self-contained linux-* tetap bisa dipublish dari Windows.",
                    "di dalam WSL: pasang .NET SDK, lalu 'sudo apt install clang zlib1g-dev'.");
                bool qemu = await EnvironmentProbe.CommandWorksAsync("wsl", "-e", "sh", "-lc", "command -v qemu-aarch64-static || command -v qemu-aarch64").ConfigureAwait(false);
                Report(qemu ? Level.Ok : Level.Warn,
                    qemu ? "Emulator arm64 ada di WSL: artefak linux-arm64 bisa diuji." : "Emulator arm64 tidak ada di WSL: artefak linux-arm64 tidak bisa diuji di mesin ini.",
                    "di dalam WSL: sudo apt install qemu-user-static");
            }
        }
        else
        {
            bool clang = await EnvironmentProbe.CommandWorksAsync("clang", "--version").ConfigureAwait(false);
            Report(clang ? Level.Ok : Level.Warn,
                clang ? "clang ada: NativeAOT bisa dibangun." : "clang tidak ditemukan: NativeAOT tidak bisa dibangun.",
                "Debian/Ubuntu: sudo apt install clang zlib1g-dev");
        }

        bool docker = await EnvironmentProbe.CommandWorksAsync("docker", "version").ConfigureAwait(false);
        Report(docker ? Level.Ok : Level.Warn,
            docker ? "Docker aktif: uji mesin bersih dan kemasan container tersedia." : "Docker tidak aktif: uji mesin bersih memakai WSL/host, dan image container tidak bisa dibangun.",
            "nyalakan Docker bila butuh image container atau lingkungan uji yang benar-benar bersih.");

        console.Plain("");
        if (failures > 0)
        {
            console.Error($"{failures} masalah menghalangi.", "kerjakan langkah berikutnya pada baris [FAIL] di atas.");
            return ExitCodes.Failure;
        }
        console.Plain("Tidak ada masalah yang menghalangi.");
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
