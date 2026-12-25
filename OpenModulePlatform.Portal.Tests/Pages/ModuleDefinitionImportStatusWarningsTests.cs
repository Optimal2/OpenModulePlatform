using OpenModulePlatform.Portal.Pages.Admin;
using OpenModulePlatform.Portal.Services;

namespace OpenModulePlatform.Portal.Tests.Pages;

/// <summary>
/// The import status line shows the warnings of the import, and stays short enough for the
/// cookie that carries it.
/// </summary>
public sealed class ModuleDefinitionImportStatusWarningsTests
{
    private const string DeferredWarning =
        "Definition SQL deferred: 1 artifact package(s) failed to import; "
        + "the SQL scripts run on the next import once every artifact imports cleanly.";

    [Fact]
    public Task DeferredSql_IsShownWithoutAnOutcomeSentence()
        => PageHandlerHarness.InEnglishAsync(() =>
        {
            var status = CreateModel().BuildImportStatus(CreateResult(null, [DeferredWarning]));

            Assert.Contains(DeferredWarning, status, StringComparison.Ordinal);
            return Task.CompletedTask;
        });

    [Fact]
    public Task IncompleteSchema_IsShownTogetherWithTheOutcomeSentence()
        => PageHandlerHarness.InEnglishAsync(() =>
        {
            const string outcome = "Definition SQL scripts executed: 1.";
            const string warning =
                "Schema repair INCOMPLETE for module 'example': re-executed 1 script(s), "
                + "but 1 required object(s) are STILL missing: table omp_example.Items.";

            var status = CreateModel().BuildImportStatus(CreateResult(outcome, [warning]));

            Assert.Contains(outcome, status, StringComparison.Ordinal);
            Assert.Contains(warning, status, StringComparison.Ordinal);
            return Task.CompletedTask;
        });

    [Fact]
    public Task ManyLongArtifactMessages_DoNotPushOutTheWarning()
        => PageHandlerHarness.InEnglishAsync(() =>
        {
            var artifacts = Enumerable.Range(1, 40)
                .Select(static index => new PortableModulePackageArtifactImportResult(
                    $"example__web__web-app__site__1.0.{index}.zip",
                    "Failed",
                    new string('x', 200),
                    null))
                .ToArray();

            var status = CreateModel().BuildImportStatus(CreateResult(null, [DeferredWarning], artifacts));

            Assert.Contains(DeferredWarning, status, StringComparison.Ordinal);
            Assert.True(status.Length <= 1800, $"The status text has {status.Length} characters.");
            return Task.CompletedTask;
        });

    private static ModuleDefinitionsModel CreateModel()
        => PageHandlerHarness.Prepare(new ModuleDefinitionsModel(
            PageHandlerHarness.AnonymousOptions(),
            null!,
            null!,
            null!));

    private static PortableModulePackageImportResult CreateResult(
        string? outcome,
        IReadOnlyList<string> warnings,
        IReadOnlyList<PortableModulePackageArtifactImportResult>? artifacts = null)
        => new(
            "example",
            "1.0.0",
            ModuleDefinitionDocumentId: 1,
            Applied: true,
            SqlRepairCount: 0,
            Artifacts: artifacts ?? [])
        {
            DefinitionSqlOutcome = outcome,
            Warnings = warnings
        };
}
