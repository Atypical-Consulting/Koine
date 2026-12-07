using System.Globalization;

namespace Koine.Compiler.Extensions;

/// <summary>
/// The extension-API versions this host accepts (issue #1939, ADR 0020): an extension is loadable iff
/// <c>MinVersion &lt;= apiVersion &lt;= MaxVersion</c>. Modelled on Zed's host, whose lower bound is a
/// constant while only the ceiling moves: old extensions never break, only extensions written
/// against a newer API than this host knows are refused (KOI5013, "requires a newer Koine").
/// </summary>
public static class KoineExtensionApi
{
    /// <summary>
    /// The compatibility floor. A constant that is <b>never raised</b>: raising it would break every
    /// published extension at once (<c>ExtensionApiVersionTests.TheCompatibilityFloorIsNeverRaised</c>).
    /// </summary>
    public static readonly Version MinVersion = new(0, 1, 0);

    /// <summary>The newest extension API this host implements. Raised when the contract grows.</summary>
    public static readonly Version MaxVersion = new(0, 1, 0);

    /// <summary>True when <paramref name="apiVersion"/> lies within <c>[MinVersion, MaxVersion]</c>.</summary>
    public static bool IsSupported(Version apiVersion) =>
        Normalize(apiVersion) >= MinVersion && Normalize(apiVersion) <= MaxVersion;

    /// <summary>
    /// Parse a manifest's semver <c>apiVersion</c> to its <c>MAJOR.MINOR.PATCH</c> core, ignoring any
    /// pre-release or build suffix. Returns <see langword="null"/> when it is not semver (KOI5002 then
    /// reports it).
    /// </summary>
    public static Version? ParseApiVersion(string apiVersion)
    {
        string core = apiVersion.Split('-', '+')[0];
        string[] parts = core.Split('.');
        return parts.Length == 3
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int major)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int minor)
            && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int patch)
                ? new Version(major, minor, patch)
                : null;
    }

    // System.Version treats an unset Build as -1, so 0.1 < 0.1.0; compare on three components only.
    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));
}
