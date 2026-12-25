using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.Portal.Options;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Web.Shared.Services;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// The Portal import must process the platform core definition before the definitions whose
/// scripts depend on its schema, whatever order the package lists them in.
/// </summary>
public sealed class PortableModulePackageDefinitionOrderTests
{
    [Fact]
    public async Task ImportUniversalPackage_ProcessesPlatformCoreBeforeOtherDefinitions()
    {
        var workRoot = Path.Join(Path.GetTempPath(), "omp-portal-definition-order-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workRoot);
        try
        {
            var packagePath = Path.Join(workRoot, "omp-universal__order__1.0.0.zip");
            using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
            {
                WriteEntry(archive, "omp-universal-package.json",
                    """{"formatVersion":1,"packageKey":"definition-order","packageVersion":"1.0.0"}""");

                // Unreadable on purpose: each definition is reported as failed in processing
                // order before the import needs a database.
                WriteEntry(archive, "module-definitions/omp_auth.module-definition.json", "not json");
                WriteEntry(archive, "module-definitions/omp_core.module-definition.json", "not json");
                WriteEntry(archive, "module-definitions/omp_portal.module-definition.json", "not json");
            }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
            var factory = new SqlConnectionFactory(configuration);
            var service = new PortableModulePackageService(
                new OmpAdminRepository(factory),
                Microsoft.Extensions.Options.Options.Create(new ArtifactUploadOptions()),
                new PortalDashboardWidgetPackageService(factory),
                new PortalWidgetRuntimeDataPackageService(factory),
                NullLogger<PortableModulePackageService>.Instance);

            await using var stream = File.OpenRead(packagePath);
            var result = await service.ImportUniversalPackageUploadAsync(
                new FormFile(stream, 0, stream.Length, "packageFile", Path.GetFileName(packagePath)),
                new PortableModulePackageImportOptions(
                    ApplyModuleDefinition: true,
                    ExecuteSqlRepairs: true,
                    AllowTemporaryIncompatibleArtifacts: false,
                    ReplaceExistingModuleDefinition: false,
                    ReplaceExistingArtifacts: false,
                    ReplaceExistingDashboardWidgets: false,
                    CopyConfigurationFilesFromPreviousVersion: true,
                    UseArtifactsImmediately: true),
                replaceExistingConfigObjects: false,
                CancellationToken.None);

            Assert.Equal(
                [
                    "omp_core.module-definition.json",
                    "omp_auth.module-definition.json",
                    "omp_portal.module-definition.json"
                ],
                result.Items.Select(static item => Path.GetFileName(item.Path)).ToArray());
        }
        finally
        {
            Directory.Delete(workRoot, recursive: true);
        }
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
