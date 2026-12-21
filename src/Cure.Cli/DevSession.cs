using System.Diagnostics;
using System.Text.RegularExpressions;
using Cure.Core;

namespace Cure.Cli;

/// <summary>
/// 'cure dev' at a terminal, for a web project: the application's output is shown as it is, the
/// address it listens on is repeated in a short banner, and three keys work while it runs:
/// r restarts, o opens the browser, q quits. When the application stops with an error the
/// session stays, so the code can be fixed and r pressed. Without a terminal none of this runs.
/// </summary>
public static partial class DevSession
{
    /// <summary>Runs the application once; reports each output line; returns its exit code.</summary>
    public delegate Task<int> Launcher(Action<string> onLine, CancellationToken ct);

    [GeneratedRegex(@"Now listening on:\s*(\S+)")]
    private static partial Regex ListeningRegex();

    /// <summary>The address in an ASP.NET Core "Now listening on" line, when it is an http(s) URL.</summary>
    public static string? ListeningUrl(string line)
    {
        var m = ListeningRegex().Match(line);
        if (!m.Success) return null;
        // Only a well-formed http or https address is ever handed to the browser.
        return Uri.TryCreate(m.Groups[1].Value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.ToString() : null;
    }

    public static async Task<int> RunAsync(
        string projectName, Launcher launch, Func<CancellationToken, Task<char>> readKey,
        Action<string> openBrowser, CureConsole console, CancellationToken ct)
    {
        string keys = L.T("r restart | o open in browser | q quit", "r mulai ulang | o buka di browser | q keluar");
        while (true)
        {
            string? url = null;
            using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var app = launch(line =>
            {
                console.Plain(line);
                if (Volatile.Read(ref url) is null && ListeningUrl(line) is { } found)
                {
                    Volatile.Write(ref url, found);
                    console.Plain("");
                    console.Plain($"  {ProductInfo.CommandName} dev  {projectName}");
                    console.Plain($"  -> {found}");
                    console.Plain($"  {keys}");
                    console.Plain("");
                }
            }, run.Token);

            char action = '\0';
            while (action == '\0')
            {
                var key = readKey(run.Token);
                if (await Task.WhenAny(app, key).ConfigureAwait(false) == app)
                {
                    run.Cancel();
                    await Quietly(key).ConfigureAwait(false);
                    break;
                }
                char pressed;
                try { pressed = await key.ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    // Interrupted (Ctrl+C). Do not return until the application is really stopped,
                    // or it stays behind holding its port.
                    run.Cancel();
                    await Quietly(app).ConfigureAwait(false);
                    throw;
                }
                switch (char.ToLowerInvariant(pressed))
                {
                    case 'q': action = 'q'; break;
                    case 'r': action = 'r'; break;
                    case 'o':
                        if (Volatile.Read(ref url) is { } address) openBrowser(address);
                        else console.Info(L.T("The application has not reported an address yet.", "Aplikasi belum melaporkan alamatnya."));
                        break;
                }
            }

            if (action != '\0')
            {
                run.Cancel();
                await Quietly(app).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (action == 'q') return ExitCodes.Ok;
                console.Info(L.T("Restarting...", "Memulai ulang..."));
                continue;
            }

            int exit = await app.ConfigureAwait(false);
            if (exit == 0) return ExitCodes.Ok;

            console.Error(
                L.T($"The application stopped with exit code {exit}.", $"Aplikasi berhenti dengan kode keluar {exit}."),
                L.T("read the error above and fix it, then press r to run again, or q to quit.", "baca pesan error di atas dan perbaiki, lalu tekan r untuk menjalankan lagi, atau q untuk keluar."));
            while (true)
            {
                char k = char.ToLowerInvariant(await readKey(ct).ConfigureAwait(false));
                if (k == 'q') return exit;
                if (k == 'r') break;
            }
        }
    }

    private static async Task Quietly(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    public static async Task<char> ReadKeyAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (Console.KeyAvailable) return Console.ReadKey(intercept: true).KeyChar;
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    public static void OpenBrowser(string url, CureConsole console)
    {
        try
        {
            if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            else Process.Start(new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { ArgumentList = { url }, UseShellExecute = false })?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            console.Warn(L.T($"Could not open the browser: {ex.Message} Open {url} yourself.", $"Browser tidak bisa dibuka: {ex.Message} Buka {url} sendiri."));
        }
    }

    /// <summary>True when the project file uses the web SDK, the only kind that reports an address.</summary>
    public static bool IsWebProject(string projectPath)
    {
        try
        {
            using var reader = new StreamReader(projectPath);
            for (int i = 0; i < 5 && reader.ReadLine() is { } line; i++)
                if (line.Contains("<Project", StringComparison.Ordinal))
                    return line.Contains("Microsoft.NET.Sdk.Web", StringComparison.Ordinal);
        }
        catch (IOException) { }
        return false;
    }
}
