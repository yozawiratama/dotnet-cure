using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cure.Hosting;

public sealed class CureHostOptions
{
    /// <summary>Waktu yang diberikan ke layanan untuk berhenti dengan rapi.</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Log JSON terstruktur di luar Development. Matikan bila memakai penyedia log lain.</summary>
    public bool StructuredConsoleLogging { get; set; } = true;
}

/// <summary>
/// Default host yang beropini di atas <c>Microsoft.Extensions.Hosting</c>. Bukan host pengganti:
/// semua yang disetel di sini bisa ditimpa dengan API standar.
/// </summary>
public static class CureHostingExtensions
{
    public static TBuilder AddCureDefaults<TBuilder>(this TBuilder builder, Action<CureHostOptions>? configure = null)
        where TBuilder : IHostApplicationBuilder
    {
        var options = new CureHostOptions();
        configure?.Invoke(options);

        builder.Services.Configure<HostOptions>(host =>
        {
            host.ShutdownTimeout = options.ShutdownTimeout;
            // DP-05: layanan latar yang gagal menghentikan host, bukan mati diam-diam.
            host.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost;
        });

        if (options.StructuredConsoleLogging && !builder.Environment.IsDevelopment())
        {
            builder.Logging.ClearProviders();
            builder.Logging.AddJsonConsole(json => json.UseUtcTimestamp = true);
        }
        return builder;
    }

    /// <summary>
    /// Opsi yang divalidasi saat start. Validasi lewat delegasi, bukan refleksi,
    /// supaya tetap aman untuk trimming dan NativeAOT.
    /// </summary>
    /// <param name="validate">Mengembalikan pesan kesalahan, atau <c>null</c> bila sah.</param>
    public static IServiceCollection AddCureOptions<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
        this IServiceCollection services, Action<TOptions> configure, Func<TOptions, string?> validate)
        where TOptions : class
    {
        services.AddOptions<TOptions>().Configure(configure).ValidateOnStart();
        services.AddSingleton<IValidateOptions<TOptions>>(new DelegateValidator<TOptions>(validate));
        return services;
    }

    private sealed class DelegateValidator<TOptions>(Func<TOptions, string?> validate) : IValidateOptions<TOptions>
        where TOptions : class
    {
        public ValidateOptionsResult Validate(string? name, TOptions options)
        {
            var error = validate(options);
            return error is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
        }
    }
}

/// <summary>
/// Mode asap: <c>app --smoke</c> menyalakan host, memastikan ia sampai siap, lalu berhenti
/// dengan kode 0. Dipakai <c>cure smoke</c> untuk membuktikan artefak hidup di mesin target.
/// </summary>
public static class CureSmoke
{
    public const string Argument = "--smoke";

    public static bool IsRequested(string[] args) => args.Contains(Argument, StringComparer.Ordinal);

    public static async Task<int> RunOrSmokeAsync(this IHost host, string[] args, CancellationToken cancellationToken = default)
    {
        if (!IsRequested(args))
        {
            await host.RunAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        try
        {
            await host.StartAsync(cancellationToken).ConfigureAwait(false);
            await host.StopAsync(cancellationToken).ConfigureAwait(false);
            Console.Out.WriteLine("smoke: ok");
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine("smoke: failed - " + ex.Message);
            return 1;
        }
        finally
        {
            if (host is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            else host.Dispose();
        }
    }
}
