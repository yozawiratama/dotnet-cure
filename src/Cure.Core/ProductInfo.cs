namespace Cure.Core;

/// <summary>
/// Satu-satunya tempat nama produk hidup. Nama masih sementara (eksperimental);
/// menggantinya cukup di sini dan di Directory.Build.props.
/// </summary>
public static class ProductInfo
{
    public const string ProductName = ".NET Cure";
    public const string PackageId = "dotnet-cure";
    public const string CommandName = "cure";
    public const string ProfilePrefix = "lean-";
    public const string ManifestFileName = "cure-publish.json";
    public const string ConfigFileName = "cure.json";
    public const string SizeBaselineFileName = "cure-size-baseline.json";

    public static string Version =>
        typeof(ProductInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}

/// <summary>Kode keluar CLI. Stabil: skrip CI boleh bergantung padanya.</summary>
public static class ExitCodes
{
    public const int Ok = 0;
    public const int Failure = 1;
    public const int Usage = 2;
    public const int AotIncompatible = 3;
    public const int UnsupportedTarget = 4;
    public const int MissingToolchain = 5;
    public const int BuildFailed = 6;
    public const int SmokeFailed = 7;
}
