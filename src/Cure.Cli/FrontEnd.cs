using Cure.Core;

namespace Cure.Cli;

/// <summary>The front end in web/: npm is only ever started with fixed arguments.</summary>
public static class FrontEnd
{
    /// <summary>cmd.exe and sh report "command not found" with these codes.</summary>
    private static bool NotFound(ProcessResult result) => !result.Started || result.ExitCode is 9009 or 127;

    public static Task<ProcessResult> NpmAsync(string webDir, IReadOnlyList<string> arguments, Action<string> onLine,
        IReadOnlyDictionary<string, string?>? environment, CancellationToken ct)
    {
        // On Windows npm is a .cmd file, which only the command interpreter can start.
        return OperatingSystem.IsWindows()
            ? ProcessRunner.RunAsync("cmd.exe", new[] { "/d", "/c", "npm" }.Concat(arguments), webDir, onLine, environment, ct, redirectInput: true, outputEncoding: System.Text.Encoding.UTF8)
            : ProcessRunner.RunAsync("npm", arguments, webDir, onLine, environment, ct, redirectInput: true, outputEncoding: System.Text.Encoding.UTF8);
    }

    /// <summary>Installs the packages when they are missing, then runs the dev server until cancelled.</summary>
    public static async Task<int> DevAsync(string webDir, string apiUrl, Action<string> onLine, CureConsole console, CancellationToken ct)
    {
        if (!Directory.Exists(Path.Combine(webDir, "node_modules")))
        {
            onLine(L.T("installing the front-end packages (npm install); this happens once...", "memasang paket front end (npm install); ini hanya sekali..."));
            var install = await NpmAsync(webDir, new[] { "install", "--no-fund" }, onLine, null, ct).ConfigureAwait(false);
            if (NotFound(install)) return Missing(console);
            if (install.ExitCode != 0)
            {
                console.Error(L.T($"'npm install' failed in {webDir} (code {install.ExitCode}).", $"'npm install' gagal di {webDir} (kode {install.ExitCode})."),
                    L.T("read the npm output above. The API keeps running; the front end is not started.", "baca keluaran npm di atas. API tetap berjalan; front end tidak dijalankan."));
                return install.ExitCode;
            }
        }

        var environment = new Dictionary<string, string?> { ["CURE_API_URL"] = apiUrl.TrimEnd('/') };
        var dev = await NpmAsync(webDir, new[] { "run", "dev" }, onLine, environment, ct).ConfigureAwait(false);
        if (NotFound(dev)) return Missing(console);
        if (dev.ExitCode != 0)
            console.Error(L.T($"The front-end dev server stopped (code {dev.ExitCode}).", $"Server dev front end berhenti (kode {dev.ExitCode})."),
                L.T("read the [web] lines above, then press r to start both again.", "baca baris [web] di atas, lalu tekan r untuk memulai keduanya lagi."));
        return dev.ExitCode;
    }

    private static int Missing(CureConsole console)
    {
        console.Error(L.T("This project has a front end in web/, but Node.js (npm) was not found on PATH.", "Proyek ini punya front end di web/, tetapi Node.js (npm) tidak ditemukan di PATH."),
            L.T("install Node.js and press r. The API keeps running; only the front end is missing.", "pasang Node.js lalu tekan r. API tetap berjalan; hanya front end yang belum ada."));
        return ProcessRunner.NotStartedExitCode;
    }
}
