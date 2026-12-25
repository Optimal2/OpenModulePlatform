using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.Portal.Models;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.TestSupport;
using PortalSqlConnectionFactory = OpenModulePlatform.Web.Shared.Services.SqlConnectionFactory;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// Verifies, against the real core schema, that host deletion, module definition apply and
/// desired app edits keep placement, runtime state, artifact pointers and configuration that an
/// operator has set.
/// </summary>
public sealed class OmpAdminRepositoryOperatorStatePreservationTests
    : IClassFixture<OperatorStatePreservationTestFixture>
{
    private const string OperatorUrl = "https://operator.example.test/site";

    private readonly OperatorStatePreservationTestFixture _fixture;
    private readonly OmpAdminRepository _repository;

    public OmpAdminRepositoryOperatorStatePreservationTests(OperatorStatePreservationTestFixture fixture)
    {
        _fixture = fixture;
        _repository = fixture.CreatePortalRepository();
    }

    [Fact]
    public async Task DeleteHost_DisablesPinnedAppInsteadOfMakingItRunOnEveryHost()
    {
        var topology = await _fixture.CreateTopologyAsync("WebApp");
        var appInstanceId = await _fixture.InsertAppInstanceAsync(topology, "site-a", topology.HostId);

        Assert.True(await _repository.DeleteHostAsync(topology.HostId, CancellationToken.None));

        Assert.Equal((null, false), await _fixture.GetAppPlacementAsync(appInstanceId));
    }

    [Fact]
    public async Task DeleteHost_WhenSameAppIsPinnedToAnotherHost_DeletesHostAndLeavesOtherRowAlone()
    {
        var topology = await _fixture.CreateTopologyAsync("WebApp");
        var otherHostId = await _fixture.InsertHostAsync(topology);
        var releasedId = await _fixture.InsertAppInstanceAsync(topology, "site-a", topology.HostId);
        var otherId = await _fixture.InsertAppInstanceAsync(topology, "site-b", otherHostId);

        Assert.True(await _repository.DeleteHostAsync(topology.HostId, CancellationToken.None));

        Assert.Equal((null, false), await _fixture.GetAppPlacementAsync(releasedId));
        Assert.Equal(((Guid?)otherHostId, true), await _fixture.GetAppPlacementAsync(otherId));
    }

    [Fact]
    public async Task DeleteHost_DisablesWorkerThatWouldMoveToTheHostOfItsApp()
    {
        var topology = await _fixture.CreateTopologyAsync("Worker");
        var otherHostId = await _fixture.InsertHostAsync(topology);
        var appInstanceId = await _fixture.InsertAppInstanceAsync(topology, "worker", otherHostId);
        await _fixture.ExecuteAsync(
            @"
INSERT INTO omp.WorkerInstances (WorkerInstanceId, AppInstanceId, HostId, WorkerInstanceKey, DisplayName)
VALUES (NEWID(), @appInstanceId, @hostId, N'worker-a', N'worker-a');",
            ("@appInstanceId", appInstanceId),
            ("@hostId", topology.HostId));

        Assert.True(await _repository.DeleteHostAsync(topology.HostId, CancellationToken.None));

        Assert.Equal(1, await _fixture.IntAsync(
            "SELECT COUNT(*) FROM omp.WorkerInstances WHERE AppInstanceId = @id AND HostId IS NULL AND IsEnabled = 0;",
            ("@id", appInstanceId)));
        Assert.Equal(((Guid?)otherHostId, true), await _fixture.GetAppPlacementAsync(appInstanceId));
    }

    [Fact]
    public async Task ApplyDefinition_KeepsOperatorStateOfExistingAppInstance()
    {
        var definition = await CreateAppliedDefinitionAsync();
        await _fixture.ExecuteAsync(
            @"
UPDATE ai
SET HostId = @hostId, PublicUrl = @url, RoutePath = N'/operator', InstallPath = N'E:/Operator',
    InstallationName = N'operator', IsEnabled = 0, IsAllowed = 0, DesiredState = 2
FROM omp.AppInstances ai
INNER JOIN omp.ModuleInstances mi ON mi.ModuleInstanceId = ai.ModuleInstanceId
WHERE mi.InstanceId = @instanceId;",
            ("@hostId", definition.Topology.HostId),
            ("@url", OperatorUrl),
            ("@instanceId", definition.Topology.InstanceId));

        await ApplyAsync(definition.DocumentId);

        Assert.Equal(1, await _fixture.IntAsync(
            @"
SELECT COUNT(*)
FROM omp.AppInstances ai
INNER JOIN omp.ModuleInstances mi ON mi.ModuleInstanceId = ai.ModuleInstanceId
WHERE mi.InstanceId = @instanceId
  AND ai.HostId = @hostId AND ai.TargetHostTemplateId IS NULL
  AND ai.PublicUrl = @url AND ai.RoutePath = N'/operator' AND ai.InstallPath = N'E:/Operator'
  AND ai.InstallationName = N'operator'
  AND ai.IsEnabled = 0 AND ai.IsAllowed = 0 AND ai.DesiredState = 2;",
            ("@hostId", definition.Topology.HostId),
            ("@url", OperatorUrl),
            ("@instanceId", definition.Topology.InstanceId)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApplyDefinition_KeepsPlacementAndPublicUrlOfExistingTemplateRow(bool pinToHost)
    {
        var definition = await CreateAppliedDefinitionAsync();
        int? templateHostId = pinToHost ? definition.Topology.InstanceTemplateHostId : null;
        int? hostTemplateId = pinToHost ? null : definition.Topology.HostTemplateId;
        await _fixture.ExecuteAsync(
            @"
UPDATE tai
SET InstanceTemplateHostId = @templateHostId, TargetHostTemplateId = @hostTemplateId, PublicUrl = @url
FROM omp.InstanceTemplateAppInstances tai
INNER JOIN omp.Apps a ON a.AppId = tai.AppId
INNER JOIN omp.Modules m ON m.ModuleId = a.ModuleId
WHERE m.ModuleKey = @moduleKey;",
            ("@templateHostId", templateHostId),
            ("@hostTemplateId", hostTemplateId),
            ("@url", OperatorUrl),
            ("@moduleKey", definition.ModuleKey));

        await ApplyAsync(definition.DocumentId);

        Assert.Equal(1, await _fixture.IntAsync(
            @"
SELECT COUNT(*)
FROM omp.InstanceTemplateAppInstances tai
INNER JOIN omp.Apps a ON a.AppId = tai.AppId
INNER JOIN omp.Modules m ON m.ModuleId = a.ModuleId
WHERE m.ModuleKey = @moduleKey
  AND ISNULL(tai.InstanceTemplateHostId, -1) = ISNULL(@templateHostId, -1)
  AND ISNULL(tai.TargetHostTemplateId, -1) = ISNULL(@hostTemplateId, -1)
  AND tai.PublicUrl = @url;",
            ("@templateHostId", templateHostId),
            ("@hostTemplateId", hostTemplateId),
            ("@url", OperatorUrl),
            ("@moduleKey", definition.ModuleKey)));
    }

    [Fact]
    public async Task ApplyDefinition_FillsEmptyPointersWithNewestCompatibleArtifactAndLeavesSetPointersAlone()
    {
        var definition = await CreateAppliedDefinitionAsync();
        var appId = await GetAppIdAsync(definition.ModuleKey);
        var pinnedArtifactId = await _fixture.InsertArtifactAsync(appId, "1.0.0", "web-app");
        var compatibleArtifactId = await _fixture.InsertArtifactAsync(appId, "2.0.0", "web-app");
        await _fixture.InsertArtifactAsync(appId, "3.0.0", "web-app");

        await ApplyAsync(definition.DocumentId);
        Assert.Equal((compatibleArtifactId, compatibleArtifactId), await _fixture.GetPointersAsync(appId));

        await _fixture.ExecuteAsync(
            @"
UPDATE omp.AppInstances SET ArtifactId = @artifactId WHERE AppId = @appId;
UPDATE omp.InstanceTemplateAppInstances SET DesiredArtifactId = @artifactId WHERE AppId = @appId;",
            ("@artifactId", pinnedArtifactId),
            ("@appId", appId));

        await ApplyAsync(definition.DocumentId);
        Assert.Equal((pinnedArtifactId, pinnedArtifactId), await _fixture.GetPointersAsync(appId));
    }

    [Fact]
    public async Task ApplyLatestModuleArtifacts_IgnoresNewerMetadataPackageOfTheSameApp()
    {
        var topology = await _fixture.CreateTopologyAsync("Worker");
        var appInstanceId = await _fixture.InsertAppInstanceAsync(topology, "worker", topology.HostId);
        var workerArtifactId = await _fixture.InsertArtifactAsync(topology.AppId, "1.0.0", "worker");
        await _fixture.InsertArtifactAsync(topology.AppId, "2.0.0", "channel-type");

        await _repository.ApplyLatestModuleArtifactsAsync(topology.Key, CancellationToken.None);

        Assert.Equal(1, await _fixture.IntAsync(
            "SELECT COUNT(*) FROM omp.AppInstances WHERE AppInstanceId = @id AND ArtifactId = @artifactId;",
            ("@id", appInstanceId),
            ("@artifactId", workerArtifactId)));
    }

    [Theory]
    [InlineData("1.0.0", "1.0.1", false, true)]
    [InlineData("1.0.0", "1.0.1", true, false)]
    [InlineData("1.0.1", "1.0.0", false, false)]
    public async Task SaveTemplateApp_CarriesOperatorConfigurationOnlyToNewerArtifact(
        string currentVersion,
        string desiredVersion,
        bool packageChangesFile,
        bool expectCarried)
    {
        const string packaged = "{ \"Theme\": \"default\" }";
        const string edited = "{ \"Theme\": \"operator\" }";
        var desiredPackaged = packageChangesFile ? "{ \"Theme\": \"new\" }" : packaged;
        var topology = await _fixture.CreateTopologyAsync("WebApp");
        var currentArtifactId = await _fixture.InsertArtifactAsync(topology.AppId, currentVersion, "web-app");
        var desiredArtifactId = await _fixture.InsertArtifactAsync(topology.AppId, desiredVersion, "web-app");
        await _fixture.InsertConfigurationFileAsync(currentArtifactId, edited, packaged);
        await _fixture.InsertConfigurationFileAsync(desiredArtifactId, desiredPackaged, desiredPackaged);
        var templateAppId = await _fixture.IntAsync(
            @"
INSERT INTO omp.InstanceTemplateAppInstances
    (InstanceTemplateModuleInstanceId, AppId, AppInstanceKey, DisplayName, DesiredArtifactId)
VALUES (@templateModuleId, @appId, N'site', N'site', @artifactId);
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@templateModuleId", topology.InstanceTemplateModuleInstanceId),
            ("@appId", topology.AppId),
            ("@artifactId", currentArtifactId));

        var input = await _repository.GetInstanceTemplateAppInstanceAsync(templateAppId, CancellationToken.None);
        Assert.NotNull(input);
        input!.DesiredArtifactId = desiredArtifactId;
        var (savedId, carryForward, configurationCarryMessage) =
            await _repository.SaveInstanceTemplateAppInstanceAsync(input, CancellationToken.None);

        Assert.Equal(templateAppId, savedId);
        if (expectCarried)
        {
            Assert.Contains("appsettings.Site.json", configurationCarryMessage, StringComparison.Ordinal);
        }
        else if (packageChangesFile)
        {
            Assert.Equal(currentVersion, carryForward.SourceVersion);
            Assert.Equal(
                new ArtifactConfigurationCarryForwardItem(
                    "appsettings.Site.json",
                    ArtifactConfigurationCarryForwardOutcome.Conflict),
                Assert.Single(carryForward.Items));
        }
        else
        {
            Assert.Same(ArtifactConfigurationCarryForwardResult.Empty, carryForward);
            Assert.Null(configurationCarryMessage);
        }

        Assert.Equal(1, await _fixture.IntAsync(
            "SELECT COUNT(*) FROM omp.InstanceTemplateAppInstances WHERE InstanceTemplateAppInstanceId = @id AND DesiredArtifactId = @artifactId;",
            ("@id", templateAppId),
            ("@artifactId", desiredArtifactId)));
        Assert.Equal(1, await _fixture.IntAsync(
            "SELECT COUNT(*) FROM omp.ArtifactConfigurationFiles WHERE ArtifactId = @artifactId AND FileContent = @content;",
            ("@artifactId", desiredArtifactId),
            ("@content", expectCarried ? edited : desiredPackaged)));
    }

    [Fact]
    public async Task DeleteHost_ReleasesFindingsThatReferToItsJobs()
    {
        var topology = await _fixture.CreateTopologyAsync("WebApp");
        var findingId = await _fixture.IntAsync(
            @"
DECLARE @jobId bigint;
INSERT INTO omp.HostAgentJobs (HostId, JobType) VALUES (@hostId, N'MaintenanceCleanup');
SET @jobId = SCOPE_IDENTITY();
INSERT INTO omp.MaintenanceFindings
    (FindingKey, Scope, Category, TargetKind, TargetIdentifier, Title, ActionJson, Status, DetectedByHostAgentJobId, CleanupHostAgentJobId)
VALUES (@key, N'Global', N'Test', N'DatabaseRow', @key, N'Test finding', N'{}', 2, @jobId, @jobId);
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@hostId", topology.HostId),
            ("@key", topology.Key));

        Assert.True(await _repository.DeleteHostAsync(topology.HostId, CancellationToken.None));

        Assert.Equal(1, await _fixture.IntAsync(
            @"
SELECT COUNT(*) FROM omp.MaintenanceFindings
WHERE MaintenanceFindingId = @id AND DetectedByHostAgentJobId IS NULL AND CleanupHostAgentJobId IS NULL;",
            ("@id", findingId)));
        Assert.Equal(1, await _repository.IgnoreMaintenanceFindingsAsync([findingId], "tester", CancellationToken.None));
    }

    [Fact]
    public async Task ApplyDefinition_KeepsDisabledModuleAppAndModuleInstances()
    {
        var definition = await CreateAppliedDefinitionAsync();
        await _fixture.ExecuteAsync(
            @"
DECLARE @moduleId int = (SELECT ModuleId FROM omp.Modules WHERE ModuleKey = @moduleKey);
UPDATE omp.Modules SET IsEnabled = 0 WHERE ModuleId = @moduleId;
UPDATE omp.Apps SET IsEnabled = 0 WHERE ModuleId = @moduleId;
UPDATE omp.ModuleInstances SET IsEnabled = 0 WHERE ModuleId = @moduleId;
UPDATE omp.InstanceTemplateModuleInstances SET IsEnabled = 0 WHERE ModuleId = @moduleId;",
            ("@moduleKey", definition.ModuleKey));

        await ApplyAsync(definition.DocumentId);

        Assert.Equal(4, await _fixture.IntAsync(
            @"
DECLARE @moduleId int = (SELECT ModuleId FROM omp.Modules WHERE ModuleKey = @moduleKey);
SELECT (SELECT COUNT(*) FROM omp.Modules WHERE ModuleId = @moduleId AND IsEnabled = 0)
     + (SELECT COUNT(*) FROM omp.Apps WHERE ModuleId = @moduleId AND IsEnabled = 0)
     + (SELECT COUNT(*) FROM omp.ModuleInstances WHERE ModuleId = @moduleId AND IsEnabled = 0)
     + (SELECT COUNT(*) FROM omp.InstanceTemplateModuleInstances WHERE ModuleId = @moduleId AND IsEnabled = 0);",
            ("@moduleKey", definition.ModuleKey)));
    }

    [Fact]
    public async Task ApplyDefinition_WithoutSlotsFillsEmptyPointersWithNewestArtifact()
    {
        var definition = await CreateAppliedDefinitionAsync();
        var appId = await GetAppIdAsync(definition.ModuleKey);
        await _fixture.ExecuteAsync(
            "DELETE FROM omp.ModuleDefinitionArtifactCompatibility WHERE ModuleDefinitionDocumentId = @id;",
            ("@id", definition.DocumentId));
        await _fixture.InsertArtifactAsync(appId, "1.0.0", "web-app");
        var newestArtifactId = await _fixture.InsertArtifactAsync(appId, "5.0.0", "web-app");

        await ApplyAsync(definition.DocumentId);

        Assert.Equal((newestArtifactId, newestArtifactId), await _fixture.GetPointersAsync(appId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyDefinition_MovesArtifactOutsideTheRangeOnlyOnDisabledRows(bool isEnabled)
    {
        var definition = await CreateAppliedDefinitionAsync();
        var appId = await GetAppIdAsync(definition.ModuleKey);
        var allowedArtifactId = await _fixture.InsertArtifactAsync(appId, "2.0.0", "web-app");
        var otherArtifactId = await _fixture.InsertArtifactAsync(appId, "3.0.0", "web-app");
        await _fixture.ExecuteAsync(
            @"
UPDATE omp.AppInstances SET ArtifactId = @artifactId, IsEnabled = @isEnabled WHERE AppId = @appId;
UPDATE omp.InstanceTemplateAppInstances SET DesiredArtifactId = @artifactId, IsEnabled = @isEnabled WHERE AppId = @appId;",
            ("@artifactId", otherArtifactId),
            ("@isEnabled", isEnabled),
            ("@appId", appId));

        await ApplyAsync(definition.DocumentId);

        var expected = isEnabled ? otherArtifactId : allowedArtifactId;
        Assert.Equal((expected, expected), await _fixture.GetPointersAsync(appId));
    }

    [Fact]
    public async Task SaveAndApply_WhenApplyFails_LeavesStoredDefinitionUnchanged()
    {
        var definition = await CreateAppliedDefinitionAsync();
        var input = await CreateReplacementAsync(definition.ModuleKey, definition.DocumentId, "1.0.0", static json =>
        {
            // Two entries for one existing app make the apply fail after the save.
            var apps = json["apps"]!.AsArray();
            apps.Add(apps[0]!.DeepClone());
        });

        await Assert.ThrowsAsync<SqlException>(() => _repository.SaveAndApplyModuleDefinitionDocumentAsync(
            input,
            replaceExisting: true,
            allowTemporaryIncompatibleArtifacts: true,
            CancellationToken.None));

        Assert.True(await IsOriginalDefinitionAppliedAsync(definition.DocumentId));
    }

    [Fact]
    public async Task SaveAndApply_WhenAppliedDefinitionWouldNotFitCurrentArtifacts_StoresNothing()
    {
        var definition = await CreateAppliedDefinitionAsync();
        var appId = await GetAppIdAsync(definition.ModuleKey);
        await _fixture.InsertArtifactAsync(appId, "1.0.0", "web-app");
        await ApplyAsync(definition.DocumentId);
        var input = await CreateReplacementAsync(definition.ModuleKey, definition.DocumentId, "2.0.0", static _ => { });

        var (save, apply) = await _repository.SaveAndApplyModuleDefinitionDocumentAsync(
            input,
            replaceExisting: true,
            allowTemporaryIncompatibleArtifacts: false,
            CancellationToken.None);

        Assert.Null(save);
        Assert.False(apply.Applied);
        Assert.NotEmpty(apply.IncompatibleReferences);
        Assert.True(await IsOriginalDefinitionAppliedAsync(definition.DocumentId));
    }

    [Fact]
    public async Task SaveAndApply_StoresAndAppliesReplacement()
    {
        var definition = await CreateAppliedDefinitionAsync();
        var input = await CreateReplacementAsync(
            definition.ModuleKey,
            definition.DocumentId,
            "1.0.0",
            static json => json["module"]!["displayName"] = "Replaced module");

        var (save, apply) = await _repository.SaveAndApplyModuleDefinitionDocumentAsync(
            input,
            replaceExisting: true,
            allowTemporaryIncompatibleArtifacts: false,
            CancellationToken.None);

        Assert.True(save?.Replaced);
        Assert.True(apply.Applied);
        Assert.Equal(1, await _fixture.IntAsync(
            @"
SELECT COUNT(*)
FROM omp.Modules m
INNER JOIN omp.ModuleDefinitionDocuments d ON d.ModuleKey = m.ModuleKey
WHERE m.ModuleKey = @moduleKey AND m.DisplayName = N'Replaced module'
  AND d.DefinitionSha256 = N'replacement' AND d.IsApplied = 1;",
            ("@moduleKey", definition.ModuleKey)));
    }

    [Fact]
    public async Task UpgradeTemplateArtifact_MovesOnlyEnabledWorkersOnTheReplacedArtifact()
    {
        var topology = await _fixture.CreateTopologyAsync("Worker");
        var olderArtifactId = await _fixture.InsertArtifactAsync(topology.AppId, "1.0.0", "worker");
        var currentArtifactId = await _fixture.InsertArtifactAsync(topology.AppId, "1.1.0", "worker");
        var targetArtifactId = await _fixture.InsertArtifactAsync(topology.AppId, "1.2.0", "worker");
        var appInstanceId = await _fixture.InsertAppInstanceAsync(topology, "worker", topology.HostId);
        var templateAppId = await _fixture.IntAsync(
            @"
INSERT INTO omp.ModuleDefinitionDocuments (ModuleKey, DefinitionVersion, DefinitionJson, DefinitionSha256, IsApplied)
VALUES (@key, N'1.0.0', N'{}', N'test', 1);
INSERT INTO omp.ModuleDefinitionArtifactCompatibility
    (ModuleDefinitionDocumentId, AppKey, PackageType, TargetName, MinArtifactVersion, MaxArtifactVersion)
VALUES (SCOPE_IDENTITY(), N'app', N'worker', N'target', N'1.0.0', N'1.9.9');
INSERT INTO omp.WorkerInstances (WorkerInstanceId, AppInstanceId, ArtifactId, WorkerInstanceKey, DisplayName, IsEnabled)
VALUES (NEWID(), @appInstanceId, @currentArtifactId, N'moved', N'moved', 1),
       (NEWID(), @appInstanceId, @currentArtifactId, N'disabled', N'disabled', 0),
       (NEWID(), @appInstanceId, @olderArtifactId, N'pinned', N'pinned', 1);
INSERT INTO omp.InstanceTemplateAppInstances
    (InstanceTemplateModuleInstanceId, AppId, AppInstanceKey, DisplayName, DesiredArtifactId)
VALUES (@templateModuleId, @appId, N'worker', N'worker', @currentArtifactId);
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@key", topology.Key),
            ("@appInstanceId", appInstanceId),
            ("@currentArtifactId", currentArtifactId),
            ("@olderArtifactId", olderArtifactId),
            ("@templateModuleId", topology.InstanceTemplateModuleInstanceId),
            ("@appId", topology.AppId));

        await _repository.UpgradeInstanceTemplateAppArtifactAsync(templateAppId, targetArtifactId, CancellationToken.None);

        Assert.Equal(3, await _fixture.IntAsync(
            @"
SELECT COUNT(*)
FROM omp.WorkerInstances
WHERE AppInstanceId = @appInstanceId
  AND ArtifactId = CASE WorkerInstanceKey
                       WHEN N'moved' THEN @targetArtifactId
                       WHEN N'disabled' THEN @currentArtifactId
                       ELSE @olderArtifactId
                   END;",
            ("@appInstanceId", appInstanceId),
            ("@targetArtifactId", targetArtifactId),
            ("@currentArtifactId", currentArtifactId),
            ("@olderArtifactId", olderArtifactId)));
    }

    [Fact]
    public async Task SaveModule_WhenDefinitionDeclaresMaintenanceSteps_RequiresTheDerivedSchema()
    {
        var moduleKey = "steps" + Guid.NewGuid().ToString("N");
        var schemaName = "omp_" + moduleKey;
        var table = schemaName + ".Leases";
        var json = JsonSerializer.Serialize(new
        {
            moduleKey,
            module = new { displayName = "Module with steps", schemaName },
            runtimeMaintenance = new
            {
                steps = new[]
                {
                    new
                    {
                        key = "release-leases",
                        @event = "host-removed",
                        execution = "idempotent",
                        inlineSql = $"IF OBJECT_ID(N'{table}', N'U') IS NOT NULL DELETE FROM {table} WHERE HostId = @HostId;"
                    }
                }
            }
        });
        var moduleId = await InsertModuleWithAppliedDefinitionAsync(moduleKey, schemaName, json);
        var input = await _repository.GetModuleAsync(moduleId, CancellationToken.None);
        Assert.NotNull(input);

        input!.SchemaName = "omp_other";
        var ex = await Assert.ThrowsAsync<SqlException>(() => _repository.SaveModuleAsync(input, CancellationToken.None));
        Assert.Equal(53241, ex.Number);

        input.SchemaName = schemaName;
        input.DisplayName = "Renamed";
        await _repository.SaveModuleAsync(input, CancellationToken.None);
        Assert.Equal(1, await _fixture.IntAsync(
            "SELECT COUNT(*) FROM omp.Modules WHERE ModuleId = @id AND SchemaName = @schema AND DisplayName = N'Renamed';",
            ("@id", moduleId),
            ("@schema", schemaName)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteModule_ReleasesAppliedDefinitionOnlyWhenTheModuleIsDeleted(bool hasApp)
    {
        var moduleKey = "deleted-" + Guid.NewGuid().ToString("N");
        var moduleId = await InsertModuleWithAppliedDefinitionAsync(moduleKey, "omp", "{}");
        if (hasApp)
        {
            await _fixture.ExecuteAsync(
                "INSERT INTO omp.Apps (ModuleId, AppKey, DisplayName, AppType) VALUES (@id, N'app', N'app', N'WebApp');",
                ("@id", moduleId));
            await Assert.ThrowsAsync<SqlException>(() => _repository.DeleteModuleAsync(moduleId, CancellationToken.None));
        }
        else
        {
            await _repository.DeleteModuleAsync(moduleId, CancellationToken.None);
        }

        var expected = hasApp ? 1 : 0;
        Assert.Equal(expected, await _fixture.IntAsync(
            "SELECT COUNT(*) FROM omp.Modules WHERE ModuleId = @id;",
            ("@id", moduleId)));
        Assert.Equal(expected, await _fixture.IntAsync(
            "SELECT COUNT(*) FROM omp.ModuleDefinitionDocuments WHERE ModuleKey = @moduleKey AND IsApplied = 1;",
            ("@moduleKey", moduleKey)));
    }

    private Task<int> InsertModuleWithAppliedDefinitionAsync(string moduleKey, string schemaName, string definitionJson)
        => _fixture.IntAsync(
            @"
INSERT INTO omp.ModuleDefinitionDocuments (ModuleKey, DefinitionVersion, DefinitionJson, DefinitionSha256, IsApplied)
VALUES (@moduleKey, N'1.0.0', @json, N'test', 1);
INSERT INTO omp.Modules (ModuleKey, DisplayName, ModuleType, SchemaName)
VALUES (@moduleKey, @moduleKey, N'WebAppModule', @schemaName);
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@moduleKey", moduleKey),
            ("@json", definitionJson),
            ("@schemaName", schemaName));

    private Task<int> GetAppIdAsync(string moduleKey)
        => _fixture.IntAsync(
            "SELECT a.AppId FROM omp.Apps a INNER JOIN omp.Modules m ON m.ModuleId = a.ModuleId WHERE m.ModuleKey = @moduleKey;",
            ("@moduleKey", moduleKey));

    private async Task<bool> IsOriginalDefinitionAppliedAsync(int documentId)
        => await _fixture.IntAsync(
            @"
SELECT COUNT(*)
FROM omp.ModuleDefinitionDocuments d
INNER JOIN omp.ModuleDefinitionArtifactCompatibility c ON c.ModuleDefinitionDocumentId = d.ModuleDefinitionDocumentId
WHERE d.ModuleDefinitionDocumentId = @id AND d.DefinitionSha256 = N'test' AND d.IsApplied = 1
  AND c.MinArtifactVersion = N'1.0.0' AND c.MaxArtifactVersion = N'2.9.9';",
            ("@id", documentId)) == 1;

    /// <summary>Builds an upload with the key and version of the stored definition but other content.</summary>
    private async Task<ModuleDefinitionDocumentEditData> CreateReplacementAsync(
        string moduleKey,
        int documentId,
        string minArtifactVersion,
        Action<JsonObject> change)
    {
        var stored = await _repository.GetModuleDefinitionDocumentAsync(documentId, CancellationToken.None);
        var json = JsonNode.Parse(stored!.DefinitionJson!)!.AsObject();
        change(json);
        return new ModuleDefinitionDocumentEditData
        {
            ModuleKey = moduleKey,
            DefinitionVersion = "1.0.0",
            FormatVersion = 1,
            DefinitionJson = json.ToJsonString(),
            DefinitionSha256 = "replacement",
            SourceName = "test",
            CompatibleArtifacts =
            [
                new ModuleDefinitionCompatibilityEditData
                {
                    AppKey = "site",
                    PackageType = "web-app",
                    TargetName = "target",
                    MinArtifactVersion = minArtifactVersion,
                    MaxArtifactVersion = "2.9.9"
                }
            ]
        };
    }

    private async Task ApplyAsync(int documentId)
    {
        var result = await _repository.ApplyModuleDefinitionDocumentAsync(
            documentId,
            allowTemporaryIncompatibleArtifacts: true,
            CancellationToken.None);
        Assert.True(result.Applied);
    }

    private async Task<(OperatorStatePreservationTestFixture.Topology Topology, string ModuleKey, int DocumentId)> CreateAppliedDefinitionAsync()
    {
        var topology = await _fixture.CreateTopologyAsync("WebApp");
        var moduleKey = "defined-" + Guid.NewGuid().ToString("N");
        var json = JsonSerializer.Serialize(new
        {
            module = new { displayName = "Defined module", moduleType = "WebAppModule", schemaName = "omp" },
            apps = new[] { new { appKey = "site", displayName = "Site", appType = "WebApp" } },
            integrity = new
            {
                requiredOmpRows = new
                {
                    moduleInstances = new[] { new { instanceKey = topology.Key, moduleInstanceKey = "defined" } },
                    instanceTemplateModuleInstances = new[] { new { instanceTemplateKey = topology.Key, moduleInstanceKey = "defined" } },
                    appInstances = new[]
                    {
                        new
                        {
                            instanceKey = topology.Key,
                            moduleInstanceKey = "defined",
                            appInstanceKey = "site",
                            appKey = "site",
                            hostBinding = "host-neutral",
                            routePath = "/seed",
                            publicUrl = "https://seed.example.test/site"
                        }
                    },
                    instanceTemplateAppInstances = new[]
                    {
                        new
                        {
                            instanceTemplateKey = topology.Key,
                            moduleInstanceKey = "defined",
                            appInstanceKey = "site",
                            appKey = "site",
                            hostBinding = "host-neutral",
                            routePath = "/seed",
                            publicUrl = "https://seed.example.test/site"
                        }
                    }
                }
            }
        });

        var documentId = await _fixture.IntAsync(
            @"
DECLARE @documentId int;
INSERT INTO omp.ModuleDefinitionDocuments
    (ModuleKey, DefinitionVersion, FormatVersion, DefinitionJson, DefinitionSha256, SourceName, IsApplied)
VALUES (@moduleKey, N'1.0.0', 1, @json, N'test', N'test', 0);
SET @documentId = CAST(SCOPE_IDENTITY() AS int);
INSERT INTO omp.ModuleDefinitionArtifactCompatibility
    (ModuleDefinitionDocumentId, AppKey, PackageType, TargetName, MinArtifactVersion, MaxArtifactVersion)
VALUES (@documentId, N'site', N'web-app', N'target', N'1.0.0', N'2.9.9');
SELECT @documentId;",
            ("@moduleKey", moduleKey),
            ("@json", json));
        await ApplyAsync(documentId);
        return (topology, moduleKey, documentId);
    }
}

/// <summary>
/// Local SQL Server test database provisioned with the real core setup script
/// (sql/1-setup-openmoduleplatform.sql). Every topology uses its own keys.
/// </summary>
public sealed class OperatorStatePreservationTestFixture : IAsyncLifetime
{
    // Per-process name (pid + start time) so concurrent test hosts never share a
    // database; stale copies from crashed runs are swept by the provisioner.
    public static readonly string DatabaseName = OmpTestDatabaseNames.ForPortalTests("OperatorState");

    public string ConnectionString { get; } = TestSqlConnection.ForDatabase(DatabaseName);

    /// <summary>One instance with its template, host, module and app. Key is every natural key.</summary>
    public sealed record Topology(
        string Key,
        Guid InstanceId,
        Guid HostId,
        Guid ModuleInstanceId,
        int AppId,
        int HostTemplateId,
        int InstanceTemplateHostId,
        int InstanceTemplateModuleInstanceId);

    public async Task InitializeAsync()
    {
        var master = new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" };
        await OmpTestDatabaseProvisioner.CreateDatabaseAsync(
            master.ConnectionString,
            $"IF DB_ID(N'{DatabaseName}') IS NULL CREATE DATABASE [{DatabaseName}];");
        await CoreSetupScript.ApplyAsync(ConnectionString);
    }

    public async Task DisposeAsync()
    {
        var master = new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" };
        await using var conn = new SqlConnection(master.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            $@"
ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
DROP DATABASE [{DatabaseName}];",
            conn);
        try
        {
            await cmd.ExecuteNonQueryAsync();
        }
        catch (SqlException ex)
        {
            OmpTestCleanupLog.RecordFailure(
                nameof(OperatorStatePreservationTestFixture),
                $"Could not drop test database '{DatabaseName}': {ex.Message}");
        }
    }

    public OmpAdminRepository CreatePortalRepository()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:OmpDb"] = ConnectionString
            })
            .Build();
        return new OmpAdminRepository(new PortalSqlConnectionFactory(configuration));
    }

    public async Task<Topology> CreateTopologyAsync(string appType)
    {
        var key = "state-" + Guid.NewGuid().ToString("N");
        var instanceId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var moduleInstanceId = Guid.NewGuid();

        var templateId = await IntAsync(
            "INSERT INTO omp.InstanceTemplates (TemplateKey, DisplayName) VALUES (@key, @key); SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@key", key));
        var hostTemplateId = await IntAsync(
            "INSERT INTO omp.HostTemplates (TemplateKey, DisplayName) VALUES (@key, @key); SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@key", key));
        var templateHostId = await IntAsync(
            @"
INSERT INTO omp.InstanceTemplateHosts (InstanceTemplateId, HostTemplateId, HostKey) VALUES (@templateId, @hostTemplateId, @key);
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@templateId", templateId),
            ("@hostTemplateId", hostTemplateId),
            ("@key", key));
        var moduleId = await IntAsync(
            @"
INSERT INTO omp.Modules (ModuleKey, DisplayName, ModuleType, SchemaName) VALUES (@key, @key, N'core', N'omp');
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@key", key));
        var appId = await IntAsync(
            @"
INSERT INTO omp.Apps (ModuleId, AppKey, DisplayName, AppType) VALUES (@moduleId, N'app', N'app', @appType);
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@moduleId", moduleId),
            ("@appType", appType));
        var templateModuleId = await IntAsync(
            @"
INSERT INTO omp.InstanceTemplateModuleInstances (InstanceTemplateId, ModuleId, ModuleInstanceKey, DisplayName)
VALUES (@templateId, @moduleId, N'main', N'main');
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@templateId", templateId),
            ("@moduleId", moduleId));
        await ExecuteAsync(
            @"
INSERT INTO omp.Instances (InstanceId, InstanceKey, DisplayName, InstanceTemplateId) VALUES (@instanceId, @key, @key, @templateId);
INSERT INTO omp.Hosts (HostId, InstanceId, HostKey) VALUES (@hostId, @instanceId, @key);
INSERT INTO omp.ModuleInstances (ModuleInstanceId, InstanceId, ModuleId, ModuleInstanceKey, DisplayName)
VALUES (@moduleInstanceId, @instanceId, @moduleId, N'main', N'main');",
            ("@instanceId", instanceId),
            ("@key", key),
            ("@templateId", templateId),
            ("@hostId", hostId),
            ("@moduleInstanceId", moduleInstanceId),
            ("@moduleId", moduleId));

        return new Topology(
            key,
            instanceId,
            hostId,
            moduleInstanceId,
            appId,
            hostTemplateId,
            templateHostId,
            templateModuleId);
    }

    public async Task<Guid> InsertHostAsync(Topology topology)
    {
        var hostId = Guid.NewGuid();
        await ExecuteAsync(
            "INSERT INTO omp.Hosts (HostId, InstanceId, HostKey) VALUES (@hostId, @instanceId, @key);",
            ("@hostId", hostId),
            ("@instanceId", topology.InstanceId),
            ("@key", "host-" + hostId.ToString("N")));
        return hostId;
    }

    public async Task<Guid> InsertAppInstanceAsync(Topology topology, string appInstanceKey, Guid hostId)
    {
        var appInstanceId = Guid.NewGuid();
        await ExecuteAsync(
            @"
INSERT INTO omp.AppInstances
    (AppInstanceId, ModuleInstanceId, HostId, AppId, AppInstanceKey, DisplayName, IsEnabled, IsAllowed, DesiredState)
VALUES (@appInstanceId, @moduleInstanceId, @hostId, @appId, @key, @key, 1, 1, 1);",
            ("@appInstanceId", appInstanceId),
            ("@moduleInstanceId", topology.ModuleInstanceId),
            ("@hostId", hostId),
            ("@appId", topology.AppId),
            ("@key", appInstanceKey));
        return appInstanceId;
    }

    public Task<int> InsertArtifactAsync(int appId, string version, string packageType)
        => IntAsync(
            @"
INSERT INTO omp.Artifacts (AppId, Version, PackageType, TargetName, RelativePath, Sha256, IsEnabled)
VALUES (@appId, @version, @packageType, N'target', CONCAT(@packageType, N'/', @appId, N'/', @version), REPLICATE(N'a', 64), 1);
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@appId", appId),
            ("@version", version),
            ("@packageType", packageType));

    public Task InsertConfigurationFileAsync(int artifactId, string content, string packageContent)
        => ExecuteAsync(
            @"
INSERT INTO omp.ArtifactConfigurationFiles (ArtifactId, RelativePath, FileContent, PackageFileContent, IsEnabled)
VALUES (@artifactId, N'appsettings.Site.json', @content, @packageContent, 1);",
            ("@artifactId", artifactId),
            ("@content", content),
            ("@packageContent", packageContent));

    public async Task<(Guid? HostId, bool IsEnabled)> GetAppPlacementAsync(Guid appInstanceId)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = CreateCommand(
            conn,
            "SELECT HostId, IsEnabled FROM omp.AppInstances WHERE AppInstanceId = @id;",
            ("@id", appInstanceId));
        await using var rdr = await cmd.ExecuteReaderAsync();
        Assert.True(await rdr.ReadAsync());
        return (rdr.IsDBNull(0) ? null : rdr.GetGuid(0), rdr.GetBoolean(1));
    }

    /// <summary>Returns the runtime and template artifact pointers of an app; 0 when unset.</summary>
    public async Task<(int Runtime, int Template)> GetPointersAsync(int appId)
        => (
            await IntAsync("SELECT ISNULL(ArtifactId, 0) FROM omp.AppInstances WHERE AppId = @appId;", ("@appId", appId)),
            await IntAsync("SELECT ISNULL(DesiredArtifactId, 0) FROM omp.InstanceTemplateAppInstances WHERE AppId = @appId;", ("@appId", appId)));

    public async Task ExecuteAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = CreateCommand(conn, sql, parameters);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<int> IntAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = CreateCommand(conn, sql, parameters);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private static SqlCommand CreateCommand(
        SqlConnection conn,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        var cmd = new SqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
        {
            // Every nullable value these tests bind is an int; an untyped NULL would be nvarchar.
            if (value is null)
            {
                cmd.Parameters.Add(name, System.Data.SqlDbType.Int).Value = DBNull.Value;
            }
            else
            {
                cmd.Parameters.AddWithValue(name, value);
            }
        }

        return cmd;
    }
}
