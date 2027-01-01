using PowerHelper.Versioning;
using Xunit;

namespace PowerHelper.Core.Tests;

public sealed class SemanticVersionTests
{
    [Theory]
    [InlineData("0.1.2", 0, 1, 2, null, null)]
    [InlineData("v0.2.0", 0, 2, 0, null, null)]
    [InlineData("V1.2.3", 1, 2, 3, null, null)]
    [InlineData("0.3.0-rc.1", 0, 3, 0, "rc.1", null)]
    [InlineData("v0.1.3-dev.0.5+abc1234", 0, 1, 3, "dev.0.5", "abc1234")]
    [InlineData("1.0.0-alpha.1+build.42", 1, 0, 0, "alpha.1", "build.42")]
    public void TryParse_AcceptsValidSemVerStrings(
        string input,
        int major,
        int minor,
        int patch,
        string? preRelease,
        string? buildMetadata)
    {
        Assert.True(SemanticVersion.TryParse(input, out var version));
        Assert.NotNull(version);
        Assert.Equal(major, version.Major);
        Assert.Equal(minor, version.Minor);
        Assert.Equal(patch, version.Patch);
        Assert.Equal(preRelease, version.PreRelease);
        Assert.Equal(buildMetadata, version.BuildMetadata);
        Assert.Equal(preRelease is not null, version.IsPreRelease);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1.0")]
    [InlineData("01.0.0")]
    [InlineData("1.0.0.0")]
    [InlineData("1.0.0-")]
    [InlineData("1.0.0+")]
    [InlineData("1.0.0-01")]
    [InlineData("not-a-version")]
    public void TryParse_RejectsInvalidSemVerStrings(string? input)
    {
        Assert.False(SemanticVersion.TryParse(input, out var version));
        Assert.Null(version);
    }

    [Fact]
    public void CompareTo_FollowsSemVer2PrecedenceOrder()
    {
        // Canonical precedence chain from SemVer 2.0.0 section 11.
        string[] ordered =
        [
            "1.0.0-alpha",
            "1.0.0-alpha.1",
            "1.0.0-alpha.beta",
            "1.0.0-beta",
            "1.0.0-beta.2",
            "1.0.0-beta.11",
            "1.0.0-rc.1",
            "1.0.0",
            "1.0.1-dev.0.1",
            "1.0.1",
            "1.1.0",
            "2.0.0",
        ];

        var parsed = ordered.Select(SemanticVersion.Parse).ToArray();

        for (var i = 0; i < parsed.Length; i++)
        {
            Assert.Equal(0, parsed[i].CompareTo(parsed[i]));
            for (var j = i + 1; j < parsed.Length; j++)
            {
                Assert.True(parsed[i] < parsed[j], $"Expected {parsed[i]} < {parsed[j]}");
                Assert.True(parsed[j] > parsed[i], $"Expected {parsed[j]} > {parsed[i]}");
            }
        }
    }

    [Fact]
    public void CompareTo_IgnoresBuildMetadata()
    {
        var left = SemanticVersion.Parse("0.2.0-dev.0.3+aaa1111");
        var right = SemanticVersion.Parse("0.2.0-dev.0.3+bbb2222");

        Assert.Equal(0, left.CompareTo(right));
        Assert.True(left == right);
        Assert.Equal("0.2.0-dev.0.3", left.DisplayString);
        Assert.Equal("0.2.0-dev.0.3+aaa1111", left.ToFullString());
    }

    [Fact]
    public void DevBuild_IsLowerThanMatchingStableRelease()
    {
        var devBuild = SemanticVersion.Parse("0.2.0-dev.0.4+deadbeef");
        var stableRelease = SemanticVersion.Parse("v0.2.0");

        Assert.True(stableRelease > devBuild);
    }

    [Fact]
    public void AppVersion_ResolvesMinVerVersionFromCoreAssembly()
    {
        var version = AppVersion.FromAssembly(typeof(SemanticVersion).Assembly);

        // On any commit after v0.1.2, MinVer stamps at least 0.1.2 (or 0.1.3-dev.0.N).
        Assert.True(version >= new SemanticVersion(0, 1, 2));
    }
}
