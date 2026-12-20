if (args.Contains("--smoke"))
{
    // Smoke mode for `cure smoke`: proof that the executable runs on the target machine.
    Console.WriteLine("smoke: ok");
    return 0;
}

Console.WriteLine($"__NAME__ ({Cure.Generated.CureBuildInfo.QualityProfile} profile) ready.");
return 0;
