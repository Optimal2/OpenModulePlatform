using OpenModulePlatform.ModuleDefinitions;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// How applied definitions are bound to omp.Modules. The definition row of a removed module stays
/// applied; it must not stop the platform's own deletes for every other module.
/// </summary>
public sealed class ModuleRuntimeMaintenanceBindingTests
{
    [Fact]
    public void RemovedModule_ContributesNoStepAndDoesNotStopOtherModules()
    {
        var bound = Bind(
            Definition("removed_mod", registeredSchema: null),
            Definition("active_mod", registeredSchema: "omp_active_mod"));

        Assert.Empty(bound.Failures);
        var step = Assert.Single(bound.Steps);
        Assert.Equal("active_mod", step.ModuleKey);
    }

    [Fact]
    public void UnregisteredModule_WhoseKeyAnotherModuleClaims_IsRefused()
    {
        AssertRefused(Definition("removed_mod", registeredSchema: null, otherClaimants: 1), "not registered in omp.Modules");
    }

    [Fact]
    public void RegisteredModule_WithAnotherSchema_IsRefused()
    {
        AssertRefused(Definition("active_mod", registeredSchema: "omp_other_mod"), "registers schema 'omp_other_mod'");
    }

    [Fact]
    public void RemovedModule_WhoseDocumentDeclaresAnotherKey_IsRefused()
    {
        var definition = Definition("removed_mod", registeredSchema: null) with { ModuleKey = "renamed_mod" };

        AssertRefused(definition, "declares moduleKey 'removed_mod'");
    }

    [Fact]
    public void RemovedModule_WithACorruptDocument_IsRefused()
    {
        AssertRefused(
            new ModuleRuntimeMaintenanceExecutor.AppliedDefinition("removed_mod", "{ not json", null, 0),
            ModuleRuntimeMaintenance.RuleId);
    }

    private static void AssertRefused(ModuleRuntimeMaintenanceExecutor.AppliedDefinition definition, string expectedReason)
    {
        var bound = Bind(definition);

        Assert.Empty(bound.Steps);
        var failure = Assert.Single(bound.Failures);
        Assert.Equal(definition.ModuleKey, failure.ModuleKey);
        Assert.Contains(expectedReason, failure.Reason, StringComparison.Ordinal);
    }

    private static ModuleRuntimeMaintenanceExecutor.BoundEvent Bind(
        params ModuleRuntimeMaintenanceExecutor.AppliedDefinition[] definitions)
        => ModuleRuntimeMaintenanceExecutor.Bind(definitions, ModuleRuntimeMaintenance.HostRemoved);

    private static ModuleRuntimeMaintenanceExecutor.AppliedDefinition Definition(
        string moduleKey,
        string? registeredSchema,
        int otherClaimants = 0)
    {
        var json = $$"""
            {
              "formatVersion": 1,
              "moduleKey": "{{moduleKey}}",
              "definitionVersion": "1.0.0",
              "module": { "displayName": "Module", "schemaName": "omp_{{moduleKey}}" },
              "runtimeMaintenance": {
                "steps": [
                  {
                    "key": "release-leases",
                    "event": "host-removed",
                    "execution": "idempotent",
                    "inlineSql": "IF OBJECT_ID(N'omp_{{moduleKey}}.Leases', N'U') IS NOT NULL DELETE FROM omp_{{moduleKey}}.Leases WHERE HostId = @HostId;"
                  }
                ]
              }
            }
            """;
        return new ModuleRuntimeMaintenanceExecutor.AppliedDefinition(moduleKey, json, registeredSchema, otherClaimants);
    }
}
