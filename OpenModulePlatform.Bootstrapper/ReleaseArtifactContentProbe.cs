using OpenModulePlatform.Artifacts;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.Bootstrapper;

/// <summary>
/// Measures a reused signed artifact archive with the host import's extractor and
/// payload hash, without changing the import or hash implementations.
/// </summary>
internal static class ReleaseArtifactContentProbe
{
    public static async Task<string> MeasureAsync(
        string packagePath,
        string registeredSha256,
        string workRoot,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(registeredSha256);
        ArgumentException.ThrowIfNullOrWhiteSpace(workRoot);

        var workPath = Path.Join(workRoot, "release-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workPath);
        try
        {
            var package = new ArtifactPackageExtractor().Extract(packagePath, Path.Join(workPath, "content"));
            var canonicalSha256 = await ArtifactHash.ComputeSha256Async(package.ArtifactContentPath, cancellationToken);
            var match = await ArtifactRegisteredHash.MatchAsync(
                package.ArtifactContentPath,
                canonicalSha256,
                registeredSha256,
                cancellationToken);
            return match == ArtifactRegisteredHashMatch.LegacyPathOrdering
                ? registeredSha256.Trim()
                : canonicalSha256;
        }
        finally
        {
            try
            {
                Directory.Delete(workPath, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leftover work folder must not turn a successful measurement
                // into a release failure.
            }
        }
    }
}
