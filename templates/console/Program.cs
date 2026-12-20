if (args.Contains("--smoke"))
{
    // Mode asap untuk `cure smoke`: bukti bahwa executable hidup di mesin target.
    Console.WriteLine("smoke: ok");
    return 0;
}

Console.WriteLine($"__NAME__ (profil {Cure.Generated.CureBuildInfo.QualityProfile}) siap.");
return 0;
