using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace PowerHelper.Versioning;

/// <summary>
/// A Semantic Versioning 2.0.0 version (MAJOR.MINOR.PATCH[-PRERELEASE][+BUILD]).
///
/// <para>
/// <see cref="Version"/> cannot parse SemVer pre-release identifiers or build metadata
/// (such as <c>0.2.0-dev.0.3+abc1234</c> or <c>0.3.0-rc.1</c>) and therefore cannot compare
/// pre-releases against stable releases. This type implements SemVer 2.0.0 parsing and
/// precedence rules (section 11) with zero external dependencies.
/// </para>
/// </summary>
public sealed partial class SemanticVersion : IComparable<SemanticVersion>, IEquatable<SemanticVersion>
{
    // Official SemVer 2.0.0 grammar (https://semver.org/#is-there-a-suggested-regular-expression-regex-to-check-a-semver-string).
    [GeneratedRegex(
        @"^(?<major>0|[1-9]\d*)\.(?<minor>0|[1-9]\d*)\.(?<patch>0|[1-9]\d*)(?:-(?<prerelease>(?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*)(?:\.(?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*))*))?(?:\+(?<build>[0-9a-zA-Z-]+(?:\.[0-9a-zA-Z-]+)*))?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex SemVerRegex();

    private readonly string[] _preReleaseIdentifiers;

    public SemanticVersion(int major, int minor, int patch, string? preRelease = null, string? buildMetadata = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(major);
        ArgumentOutOfRangeException.ThrowIfNegative(minor);
        ArgumentOutOfRangeException.ThrowIfNegative(patch);

        Major = major;
        Minor = minor;
        Patch = patch;
        PreRelease = string.IsNullOrEmpty(preRelease) ? null : preRelease;
        BuildMetadata = string.IsNullOrEmpty(buildMetadata) ? null : buildMetadata;
        _preReleaseIdentifiers = PreRelease is null ? [] : PreRelease.Split('.');
    }

    public int Major { get; }

    public int Minor { get; }

    public int Patch { get; }

    public string? PreRelease { get; }

    public string? BuildMetadata { get; }

    public bool IsPreRelease => PreRelease is not null;

    /// <summary>
    /// Display string without build metadata (e.g. <c>0.2.0</c> or <c>0.2.0-rc.1</c>),
    /// suitable for UI labels and release comparison output.
    /// </summary>
    public string DisplayString => PreRelease is null
        ? $"{Major}.{Minor}.{Patch}"
        : $"{Major}.{Minor}.{Patch}-{PreRelease}";

    public static bool TryParse(string? value, [NotNullWhen(true)] out SemanticVersion? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        var match = SemVerRegex().Match(trimmed);
        if (!match.Success)
        {
            return false;
        }

        if (!int.TryParse(match.Groups["major"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(match.Groups["minor"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            || !int.TryParse(match.Groups["patch"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
        {
            return false;
        }

        var preRelease = match.Groups["prerelease"].Success ? match.Groups["prerelease"].Value : null;
        var build = match.Groups["build"].Success ? match.Groups["build"].Value : null;

        result = new SemanticVersion(major, minor, patch, preRelease, build);
        return true;
    }

    public static SemanticVersion Parse(string value) =>
        TryParse(value, out var parsed)
            ? parsed
            : throw new FormatException($"'{value}' is not a valid Semantic Version 2.0.0 string.");

    public static SemanticVersion FromVersion(Version version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return new SemanticVersion(
            Math.Max(0, version.Major),
            Math.Max(0, version.Minor),
            Math.Max(0, version.Build));
    }

    /// <summary>
    /// Compares precedence per SemVer 2.0.0 section 11. Build metadata is ignored when
    /// determining precedence.
    /// </summary>
    public int CompareTo(SemanticVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var major = Major.CompareTo(other.Major);
        if (major != 0)
        {
            return major;
        }

        var minor = Minor.CompareTo(other.Minor);
        if (minor != 0)
        {
            return minor;
        }

        var patch = Patch.CompareTo(other.Patch);
        if (patch != 0)
        {
            return patch;
        }

        // A normal version has higher precedence than a pre-release version (1.0.0-alpha < 1.0.0).
        if (!IsPreRelease && !other.IsPreRelease)
        {
            return 0;
        }

        if (!IsPreRelease)
        {
            return 1;
        }

        if (!other.IsPreRelease)
        {
            return -1;
        }

        var minLength = Math.Min(_preReleaseIdentifiers.Length, other._preReleaseIdentifiers.Length);
        for (var i = 0; i < minLength; i++)
        {
            var comparison = ComparePreReleaseIdentifier(_preReleaseIdentifiers[i], other._preReleaseIdentifiers[i]);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        // A larger set of pre-release fields has higher precedence when all preceding identifiers are equal.
        return _preReleaseIdentifiers.Length.CompareTo(other._preReleaseIdentifiers.Length);
    }

    private static int ComparePreReleaseIdentifier(string left, string right)
    {
        var leftNumeric = TryParseUnsignedInt(left, out var leftNumber);
        var rightNumeric = TryParseUnsignedInt(right, out var rightNumber);

        if (leftNumeric && rightNumeric)
        {
            return leftNumber.CompareTo(rightNumber);
        }

        // Numeric identifiers always have lower precedence than non-numeric identifiers.
        if (leftNumeric)
        {
            return -1;
        }

        if (rightNumeric)
        {
            return 1;
        }

        return string.CompareOrdinal(left, right);
    }

    private static bool TryParseUnsignedInt(string identifier, out ulong value)
    {
        for (var i = 0; i < identifier.Length; i++)
        {
            if (identifier[i] is < '0' or > '9')
            {
                value = 0;
                return false;
            }
        }

        return ulong.TryParse(identifier, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    public bool Equals(SemanticVersion? other) =>
        other is not null && CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is SemanticVersion other && Equals(other);

    public override int GetHashCode() =>
        HashCode.Combine(Major, Minor, Patch, PreRelease);

    public override string ToString() => DisplayString;

    public string ToFullString() => BuildMetadata is null
        ? DisplayString
        : $"{DisplayString}+{BuildMetadata}";

    public static bool operator ==(SemanticVersion? left, SemanticVersion? right) =>
        Equals(left, right);

    public static bool operator !=(SemanticVersion? left, SemanticVersion? right) =>
        !Equals(left, right);

    public static bool operator <(SemanticVersion left, SemanticVersion right) =>
        left.CompareTo(right) < 0;

    public static bool operator <=(SemanticVersion left, SemanticVersion right) =>
        left.CompareTo(right) <= 0;

    public static bool operator >(SemanticVersion left, SemanticVersion right) =>
        left.CompareTo(right) > 0;

    public static bool operator >=(SemanticVersion left, SemanticVersion right) =>
        left.CompareTo(right) >= 0;
}
