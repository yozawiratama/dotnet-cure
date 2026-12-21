using Cure.Cli;
using Cure.Core;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

// A person at a terminal: neither end is redirected and this is not a CI run.
bool interactive = !Console.IsInputRedirected && !Console.IsOutputRedirected
    && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"));
return await CliApp.RunAsync(args, new CureConsole { Interactive = interactive }, cts.Token);
