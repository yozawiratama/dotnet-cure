using Cure.Publish;

namespace Cure.Tests;

/// <summary>Cross-OS NativeAOT is opt-in and limited to what has been proven.</summary>
public class CrossToolchainTests
{
    private static TargetInfo Target(string rid)
    {
        Assert.True(TargetInfo.TryParse(rid, out var target, out _));
        return target!;
    }

    [Fact]
    public void Without_the_flag_the_refusal_points_at_it()
    {
        var check = NativeToolchain.Check(new HostInfo("win", "x64", null), Target("linux-x64"));

        Assert.False(check.Ok);
        Assert.Contains("--cross", check.NextStep);
    }

    [Fact]
    public void With_the_flag_the_proven_pair_is_allowed_and_announced()
    {
        var check = NativeToolchain.Check(new HostInfo("win", "x64", null), Target("linux-x64"), cross: true);

        Assert.True(check.Ok);
        var warning = Assert.Single(check.Warnings);
        Assert.Contains("EXPERIMENTAL", warning);
        Assert.Contains("Vezel.Zig.Toolsets.win-x64", warning);
    }

    [Theory]
    [InlineData("win", "x64", null, "linux-arm64")]
    [InlineData("win", "x64", null, "linux-musl-x64")]
    [InlineData("win", "x64", null, "osx-arm64")]
    [InlineData("linux", "x64", "glibc", "win-x64")]
    public void With_the_flag_an_unproven_pair_is_still_refused(string os, string arch, string? libc, string rid)
    {
        var check = NativeToolchain.Check(new HostInfo(os, arch, libc), Target(rid), cross: true);

        Assert.False(check.Ok);
        Assert.Contains("proven only for linux-x64", check.Error);
    }

    [Fact]
    public void The_toolchain_is_added_through_a_targets_file_not_the_project()
    {
        var content = CrossToolchain.TargetsContent(new HostInfo("win", "x64", null));

        Assert.Contains("PackageReference Include=\"PublishAotCross\" Version=\"1.0.0\"", content);
        Assert.Contains("PackageReference Include=\"Vezel.Zig.Toolsets.win-x64\" Version=\"0.17.1.1\"", content);
        Assert.Contains("PrivateAssets=\"all\"", content);
        // Regression: a "--" inside the XML comment made MSBuild refuse the file (MSB4024).
        Assert.Equal("Project", System.Xml.Linq.XDocument.Parse(content).Root!.Name.LocalName);
    }
}
