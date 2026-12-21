namespace Cure.Core;

/// <summary>Keluaran CLI yang membedakan error, warning dan info (CLI-008).</summary>
public sealed class CureConsole
{
    private readonly TextWriter _out;
    private readonly TextWriter _err;
    private readonly object _gate = new();

    public CureConsole(TextWriter? output = null, TextWriter? error = null, bool verbose = false)
    {
        _out = output ?? Console.Out;
        _err = error ?? Console.Error;
        Verbose = verbose;
    }

    public bool Verbose { get; set; }

    /// <summary>
    /// True only when a person is at a terminal. Cure asks a question only then; with a pipe, a
    /// file, CI, or --no-input it never asks and fails with the usage message instead.
    /// </summary>
    public bool Interactive { get; set; }

    /// <summary>Where answers are read from (the terminal by default; a reader in tests).</summary>
    public TextReader? Input { get; init; }

    public string? ReadLine() => (Input ?? Console.In).ReadLine();

    /// <summary>Writes a prompt without a line break.</summary>
    public void Ask(string prompt)
    {
        lock (_gate)
        {
            _out.Write(prompt);
            _out.Flush();
        }
    }
    public int ErrorCount { get; private set; }
    public int WarningCount { get; private set; }

    public void Plain(string message)
    {
        lock (_gate) _out.WriteLine(message);
    }

    public void Info(string message)
    {
        lock (_gate) _out.WriteLine("info: " + message);
    }

    public void Warn(string message)
    {
        lock (_gate)
        {
            WarningCount++;
            _err.WriteLine("warning: " + message);
        }
    }

    /// <param name="message">Apa yang gagal dan kemungkinan sebabnya.</param>
    /// <param name="nextStep">Langkah yang bisa langsung dikerjakan pengguna.</param>
    public void Error(string message, string? nextStep = null)
    {
        lock (_gate)
        {
            ErrorCount++;
            _err.WriteLine("error: " + message);
            if (!string.IsNullOrWhiteSpace(nextStep)) _err.WriteLine(L.T("  next step: ", "  langkah berikutnya: ") + nextStep);
        }
    }

    public void Detail(string message)
    {
        if (!Verbose) return;
        lock (_gate) _out.WriteLine("verbose: " + message);
    }
}
