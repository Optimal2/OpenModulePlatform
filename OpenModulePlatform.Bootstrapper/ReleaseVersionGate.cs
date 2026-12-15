using System.Text;

namespace OpenModulePlatform.Bootstrapper;

/// <summary>One artifact identity as the pre-signing release gate sees it.</summary>
/// <param name="ComponentKey">Manifest component key, used in the refusal and bump command.</param>
/// <param name="Version">Version the release would ship.</param>
/// <param name="WillBeSigned">Whether this release must rebuild and sign the component.</param>
/// <param name="RegisteredVersion">Version returned by the exact omp.Artifacts identity lookup, or null.</param>
/// <param name="RegisteredSha256">omp.Artifacts.Sha256, or null for a legacy row without a hash.</param>
/// <param name="PackageSha256">Payload hash of a reused signed archive, when it was measured.</param>
/// <param name="Identity">Human-readable artifact identity for diagnostics.</param>
/// <param name="MeasurementFailure">Why a reused archive could not be measured.</param>
internal sealed record ReleaseVersionComponent(
    string ComponentKey,
    string Version,
    bool WillBeSigned,
    string? RegisteredVersion,
    string? RegisteredSha256,
    string? PackageSha256 = null,
    string? Identity = null,
    string? MeasurementFailure = null);

/// <summary>The release gate's decision, and why.</summary>
internal sealed record ReleaseVersionVerdict(bool MayProceed, string Message);

/// <summary>
/// Refuses a signed release whose new content would reuse an artifact version that is
/// already registered. The check runs before the first signature is spent.
/// </summary>
internal static class ReleaseVersionGate
{
    public static ReleaseVersionVerdict Evaluate(
        bool releaseSigning,
        IReadOnlyList<ReleaseVersionComponent> components,
        bool databaseChecked,
        string? databaseFailure)
    {
        ArgumentNullException.ThrowIfNull(components);

        if (!releaseSigning)
        {
            return new ReleaseVersionVerdict(true, "Release signing is off; the release identity gate was not invoked.");
        }

        if (!databaseChecked)
        {
            var reason = string.IsNullOrWhiteSpace(databaseFailure)
                ? "no reason was reported"
                : databaseFailure.Trim();
            return new ReleaseVersionVerdict(
                false,
                "Refusing release build before signing: the registered artifact state could not be read, " +
                $"so the release cannot prove that its component versions are free ({reason}). " +
                "No component was signed. Fix the host state connection and run the release again.");
        }

        var blocked = new List<ReleaseVersionComponent>();
        foreach (var component in components)
        {
            if (!IsRegisteredAtSourceVersion(component))
            {
                continue;
            }

            // Rebuilding always creates different signed bytes, so any existing
            // registration of this version is a conflict, including a legacy row
            // without a hash. A reused, fully signed archive is safe only when its
            // payload is exactly the content already registered.
            if (component.WillBeSigned || !HashesEqual(component.PackageSha256, component.RegisteredSha256))
            {
                blocked.Add(component);
            }
        }

        if (blocked.Count == 0)
        {
            return new ReleaseVersionVerdict(true, "Release identity check passed; no registered artifact version conflicts were found.");
        }

        var message = new StringBuilder();
        message.Append("Refusing release build before signing: one or more artifact versions are already registered. ")
               .Append("Signing changes artifact content, and the host agent import refuses changed content under an unchanged version. ")
               .Append("No component was signed.");

        foreach (var component in blocked)
        {
            message.Append(Environment.NewLine)
                   .Append("  - ")
                   .Append(component.ComponentKey)
                   .Append(": ")
                   .Append(component.Identity ?? component.Version)
                   .Append(" is already registered with ")
                   .Append(string.IsNullOrWhiteSpace(component.RegisteredSha256)
                       ? "legacy/no hash"
                       : "SHA-256 " + component.RegisteredSha256.Trim());

            if (component.WillBeSigned)
            {
                message.Append("; this component would be rebuilt and signed.");
            }
            else if (!string.IsNullOrWhiteSpace(component.MeasurementFailure))
            {
                message.Append("; the reused signed archive could not be measured (")
                       .Append(component.MeasurementFailure.Trim())
                       .Append(").");
            }
            else if (string.IsNullOrWhiteSpace(component.RegisteredSha256))
            {
                message.Append("; a reused archive cannot be matched to a legacy registration without a hash.");
            }
            else
            {
                message.Append("; the reused signed archive has SHA-256 ")
                       .Append(component.PackageSha256 ?? "unavailable")
                       .Append('.');
            }
        }

        message.Append(Environment.NewLine)
               .Append("Bump the affected component version(s) before signing:");
        if (components.Count > 1 && blocked.Count == components.Count)
        {
            message.Append(Environment.NewLine)
                   .Append(@"  .\scripts\omp\bump-version.ps1 -AllComponents");
        }
        else
        {
            foreach (var componentKey in blocked.Select(component => component.ComponentKey).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                message.Append(Environment.NewLine)
                       .Append(@"  .\scripts\omp\bump-version.ps1 -ComponentKey ")
                       .Append(componentKey);
            }
        }

        return new ReleaseVersionVerdict(false, message.ToString());
    }

    private static bool IsRegisteredAtSourceVersion(ReleaseVersionComponent component)
        => !string.IsNullOrWhiteSpace(component.Version)
           && !string.IsNullOrWhiteSpace(component.RegisteredVersion)
           && string.Equals(component.Version.Trim(), component.RegisteredVersion.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool HashesEqual(string? first, string? second)
        => !string.IsNullOrWhiteSpace(first)
           && !string.IsNullOrWhiteSpace(second)
           && string.Equals(first.Trim(), second.Trim(), StringComparison.OrdinalIgnoreCase);
}
