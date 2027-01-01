using System.Reflection;

namespace PowerHelper.Versioning;

/// <summary>
/// Reads the running application's Semantic Version from assembly metadata produced by MinVer.
/// Prefers <see cref="AssemblyInformationalVersionAttribute"/> (which retains pre-release tags
/// such as <c>0.2.0-dev.0.3</c>) and falls back to <see cref="AssemblyName.Version"/>.
/// </summary>
public static class AppVersion
{
    public static SemanticVersion FromAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (SemanticVersion.TryParse(informational, out var parsed))
        {
            return parsed;
        }

        return assembly.GetName().Version is { } assemblyVersion
            ? SemanticVersion.FromVersion(assemblyVersion)
            : new SemanticVersion(0, 0, 0);
    }
}
