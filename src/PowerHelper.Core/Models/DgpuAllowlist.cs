namespace PowerHelper.Models;

/// <summary>
/// Normalization and matching rules for discrete-GPU allowlist entries.
///
/// <para>
/// An entry may be either a bare process/executable name (e.g. <c>blender</c> or
/// <c>blender.exe</c>) or a full executable path (e.g.
/// <c>C:\Program Files\Blender Foundation\Blender\blender.exe</c>). Keeping the logic here
/// in Core lets the Windows process monitor, UI, tray menu and unit tests all agree on how
/// entries are deduplicated, displayed and matched.
/// </para>
/// </summary>
public static class DgpuAllowlist
{
    public static string? NormalizeEntry(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim().Trim('"').Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    public static bool IsFullPath(string entry) =>
        entry.Contains('\\') || entry.Contains('/');

    /// <summary>
    /// Lowercase process name without a trailing <c>.exe</c>, used to match
    /// <see cref="System.Diagnostics.Process.ProcessName"/> and narrow WMI/process scans.
    /// </summary>
    public static string GetProcessNameKey(string entry)
    {
        var fileName = ExtractFileName(entry);
        if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            fileName = fileName[..^4];
        }

        return fileName.ToLowerInvariant();
    }

    /// <summary>
    /// Short human-readable name shown in the UI and tray menu (e.g. <c>blender.exe</c>).
    /// </summary>
    public static string GetDisplayName(string entry)
    {
        var fileName = ExtractFileName(entry);
        if (fileName.Length == 0)
        {
            return entry;
        }

        return fileName.Contains('.') ? fileName : $"{fileName}.exe";
    }

    /// <summary>
    /// Two entries are equivalent when they refer to the same full path (ignoring slash
    /// direction and case) or, when both are bare names, the same process-name key.
    /// </summary>
    public static bool AreEquivalent(string left, string right)
    {
        var leftIsPath = IsFullPath(left);
        var rightIsPath = IsFullPath(right);

        if (leftIsPath && rightIsPath)
        {
            return string.Equals(
                NormalizePathForComparison(left),
                NormalizePathForComparison(right),
                StringComparison.OrdinalIgnoreCase);
        }

        if (!leftIsPath && !rightIsPath)
        {
            return string.Equals(
                GetProcessNameKey(left),
                GetProcessNameKey(right),
                StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public static bool Matches(string entry, string processName, string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(entry))
        {
            return false;
        }

        if (IsFullPath(entry))
        {
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                return false;
            }

            return string.Equals(
                NormalizePathForComparison(entry),
                NormalizePathForComparison(executablePath),
                StringComparison.OrdinalIgnoreCase);
        }

        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        return string.Equals(
            GetProcessNameKey(entry),
            GetProcessNameKey(processName),
            StringComparison.OrdinalIgnoreCase);
    }

    public static List<string> NormalizeList(IEnumerable<string>? entries)
    {
        var result = new List<string>();
        if (entries is null)
        {
            return result;
        }

        foreach (var raw in entries)
        {
            var normalized = NormalizeEntry(raw);
            if (normalized is null)
            {
                continue;
            }

            if (!result.Any(existing => AreEquivalent(existing, normalized)))
            {
                result.Add(normalized);
            }
        }

        return result;
    }

    private static string ExtractFileName(string entry)
    {
        var trimmed = entry.TrimEnd('\\', '/');
        var separator = trimmed.LastIndexOfAny(['\\', '/']);
        return separator >= 0 ? trimmed[(separator + 1)..] : trimmed;
    }

    private static string NormalizePathForComparison(string path) =>
        path.Trim().Replace('/', '\\').TrimEnd('\\');
}
