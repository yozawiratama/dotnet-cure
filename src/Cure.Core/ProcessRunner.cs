using System.ComponentModel;
using System.Diagnostics;

namespace Cure.Core;

public sealed record ProcessResult(int ExitCode, IReadOnlyList<string> Output, bool Started = true)
{
    /// <summary>The program exists but could not be started (busy, blocked, damaged), which is not the same as missing.</summary>
    public bool Blocked { get; init; }
}

/// <summary>
/// Menjalankan proses anak (SDK resmi, toolchain) dengan argumen terpisah, tanpa shell,
/// sehingga tidak ada penyuntikan lewat nama berkas.
/// </summary>
public static class ProcessRunner
{
    public const int NotStartedExitCode = 127;

    public static async Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        Action<string>? onLine = null,
        IReadOnlyDictionary<string, string?>? environment = null,
        CancellationToken cancellationToken = default,
        bool redirectInput = false,
        System.Text.Encoding? outputEncoding = null)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // When the caller reads the keyboard itself, the child must not compete for it.
            RedirectStandardInput = redirectInput,
        };
        if (workingDirectory is not null) psi.WorkingDirectory = workingDirectory;
        // A child that writes UTF-8 whatever the console code page is (Node.js does) says so here.
        if (outputEncoding is not null)
        {
            psi.StandardOutputEncoding = outputEncoding;
            psi.StandardErrorEncoding = outputEncoding;
        }
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        // Target MSBuild Cure.AutoImport memanggil balik CLI ini. Jalurnya diwariskan lewat
        // variabel lingkungan (MSBuild membacanya sebagai properti), jadi 'cure build' bekerja
        // tanpa 'cure' harus ada di PATH.
        if (Environment.ProcessPath is { } self
            && Path.GetFileNameWithoutExtension(self).Equals(ProductInfo.CommandName, StringComparison.OrdinalIgnoreCase)
            && !psi.Environment.ContainsKey("CureCliCommand"))
        {
            psi.Environment["CureCliCommand"] = "\"" + self + "\"";
        }
        if (environment is not null)
        {
            foreach (var (k, v) in environment)
            {
                if (v is null) psi.Environment.Remove(k);
                else psi.Environment[k] = v;
            }
        }

        var lines = new List<string>();
        void Collect(string? line)
        {
            if (line is null) return;
            lock (lines) lines.Add(line);
            onLine?.Invoke(line);
        }

        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => Collect(e.Data);
        process.ErrorDataReceived += (_, e) => Collect(e.Data);

        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException or DirectoryNotFoundException)
        {
            return new ProcessResult(NotStartedExitCode, new[] { $"could not start '{fileName}': {ex.Message}" }, Started: false)
            {
                Blocked = ex is Win32Exception { NativeErrorCode: not (2 or 3) }, // file or path not found
            };
        }

        if (redirectInput) process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }

        // Pastikan pembaca keluaran asinkron sudah tuntas sebelum menyalin.
        process.WaitForExit();
        string[] snapshot;
        lock (lines) snapshot = lines.ToArray();
        return new ProcessResult(process.ExitCode, snapshot);
    }

    public static string Describe(string fileName, IEnumerable<string> arguments) =>
        fileName + " " + string.Join(" ", arguments.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a));
}
