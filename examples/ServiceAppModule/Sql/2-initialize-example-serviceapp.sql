-- File: examples/ServiceAppModule/Sql/2-initialize-example-serviceapp.sql
/*
Seeds default values and OMP registration rows for the example Service App module.

Prerequisites:
- Run ../../sql/1-setup-openmoduleplatform.sql
- Run ../../sql/2-initialize-openmoduleplatform.sql
- Run 1-setup-example-serviceapp.sql
*/
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET ARITHABORT ON;
SET NUMERIC_ROUNDABORT OFF;

IF NOT EXISTS (SELECT 1 FROM omp_example_serviceapp.Configurations WHERE VersionNo = 0)
BEGIN
    /*
    scanBatchSize is intentionally seeded as 1 for the canonical example dataset.
    This keeps the sample worker behavior deterministic and easy to observe during local evaluation,
    screenshots, demos and troubleshooting. It is not a production recommendation.
    Increase this value in the service configuration for real environments after validation.
    */
    INSERT INTO omp_example_serviceapp.Configurations(VersionNo, ConfigJson, Comment, CreatedBy)
    VALUES(0, N'{"scanBatchSize": 1, "sampleMode": true}', N'Initial example service configuration', N'install-script');
END
GO

DECLARE @InstanceId uniqueidentifier;
DECLARE @InstanceTemplateId int;
DECLARE @SampleHostId uniqueidentifier;
DECLARE @SampleTemplateHostId int;
DECLARE @PortalAdminsRoleId int;
DECLARE @ServiceModuleId int;
DECLARE @ServiceModuleInstanceId uniqueidentifier = '11111111-1111-1111-1111-111111111301';
DECLARE @ServiceTemplateModuleInstanceId int;
DECLARE @ServiceWebAppId int;
DECLARE @ServiceWebAppInstanceId uniqueidentifier = '11111111-1111-1111-1111-111111111302';
DECLARE @ServiceAppId int;
DECLARE @ServiceAppInstanceId uniqueidentifier = '11111111-1111-1111-1111-111111111303';
DECLARE @ServiceViewPermissionId int;
DECLARE @ServiceAdminPermissionId int;
DECLARE @InitialServiceConfigId int;

SELECT @InstanceId = InstanceId, @InstanceTemplateId = InstanceTemplateId
FROM omp.Instances
WHERE InstanceKey = N'default';

IF @InstanceId IS NULL
    THROW 50000, 'Default OMP instance not found. Run the core SQL setup/init scripts first.', 1;

SELECT @PortalAdminsRoleId = RoleId FROM omp.Roles WHERE Name = N'PortalAdmins';
SELECT @SampleHostId = HostId FROM omp.Hosts WHERE InstanceId = @InstanceId AND HostKey = N'sample-host';
SELECT @SampleTemplateHostId = InstanceTemplateHostId
FROM omp.InstanceTemplateHosts
WHERE InstanceTemplateId = @InstanceTemplateId
  AND HostKey = N'sample-host';
SELECT TOP (1) @InitialServiceConfigId = ConfigId
FROM omp_example_serviceapp.Configurations
WHERE VersionNo = 0
ORDER BY ConfigId DESC;

-- Example ServiceApp registration
-------------------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM omp.Permissions WHERE Name = N'ExampleServiceAppModule.View')
    INSERT INTO omp.Permissions(Name, Description) VALUES(N'ExampleServiceAppModule.View', N'Read access to the Example ServiceApp');

IF NOT EXISTS (SELECT 1 FROM omp.Permissions WHERE Name = N'ExampleServiceAppModule.Admin')
    INSERT INTO omp.Permissions(Name, Description)
    VALUES(
        N'ExampleServiceAppModule.Admin',
        N'Administrative access to the Example ServiceApp');

SELECT @ServiceViewPermissionId = PermissionId FROM omp.Permissions WHERE Name = N'ExampleServiceAppModule.View';
SELECT @ServiceAdminPermissionId = PermissionId FROM omp.Permissions WHERE Name = N'ExampleServiceAppModule.Admin';

IF EXISTS (SELECT 1 FROM omp.Modules WHERE ModuleKey = N'example_serviceapp')
BEGIN
    UPDATE omp.Modules
    SET DisplayName = N'Example ServiceApp',
        ModuleType = N'HostAppModule',
        SchemaName = N'omp_example_serviceapp',
        Description = N'Combined web app and service app example for OpenModulePlatform',
        -- IsEnabled is seeded on INSERT only, here and in the updates below; a
        -- re-run must not turn on what an operator has turned off.
        SortOrder = 400,
        UpdatedUtc = SYSUTCDATETIME()
    WHERE ModuleKey = N'example_serviceapp';
END
ELSE
BEGIN
    INSERT INTO omp.Modules(
        ModuleKey,
        DisplayName,
        ModuleType,
        SchemaName,
        Description,
        IsEnabled,
        SortOrder)
    VALUES(
        N'example_serviceapp',
        N'Example ServiceApp',
        N'HostAppModule',
        N'omp_example_serviceapp',
        N'Combined web app and service app example for OpenModulePlatform',
        1,
        400);
END

SELECT @ServiceModuleId = ModuleId FROM omp.Modules WHERE ModuleKey = N'example_serviceapp';

IF EXISTS (SELECT 1 FROM omp.Apps WHERE ModuleId = @ServiceModuleId AND AppKey = N'example_serviceapp_webapp')
BEGIN
    UPDATE omp.Apps
    SET DisplayName = N'Example ServiceApp',
        AppType = N'WebApp',
        Description = N'Web app definition for the example HostAppModule',
        SortOrder = 400,
        UpdatedUtc = SYSUTCDATETIME()
    WHERE ModuleId = @ServiceModuleId AND AppKey = N'example_serviceapp_webapp';
END
ELSE
BEGIN
    INSERT INTO omp.Apps(ModuleId, AppKey, DisplayName, AppType, Description, IsEnabled, SortOrder)
    VALUES(
        @ServiceModuleId,
        N'example_serviceapp_webapp',
        N'Example ServiceApp',
        N'WebApp',
        N'Web app definition for the example HostAppModule',
        1,
        400);
END

IF EXISTS (SELECT 1 FROM omp.Apps WHERE ModuleId = @ServiceModuleId AND AppKey = N'example_serviceapp_service')
BEGIN
    UPDATE omp.Apps
    SET DisplayName = N'Example Service Worker',
        AppType = N'ServiceApp',
        Description = N'Service app definition for the example HostAppModule',
        SortOrder = 401,
        UpdatedUtc = SYSUTCDATETIME()
    WHERE ModuleId = @ServiceModuleId AND AppKey = N'example_serviceapp_service';
END
ELSE
BEGIN
    INSERT INTO omp.Apps(ModuleId, AppKey, DisplayName, AppType, Description, IsEnabled, SortOrder)
    VALUES(
        @ServiceModuleId,
        N'example_serviceapp_service',
        N'Example Service Worker',
        N'ServiceApp',
        N'Service app definition for the example HostAppModule',
        1,
        401);
END

SELECT @ServiceWebAppId = AppId FROM omp.Apps WHERE ModuleId = @ServiceModuleId AND AppKey = N'example_serviceapp_webapp';
SELECT @ServiceAppId = AppId FROM omp.Apps WHERE ModuleId = @ServiceModuleId AND AppKey = N'example_serviceapp_service';

IF NOT EXISTS (SELECT 1 FROM omp.AppPermissions WHERE AppId = @ServiceWebAppId AND PermissionId = @ServiceViewPermissionId)
    INSERT INTO omp.AppPermissions(AppId, PermissionId, RequireAll) VALUES(@ServiceWebAppId, @ServiceViewPermissionId, 0);

IF @PortalAdminsRoleId IS NOT NULL
   AND NOT EXISTS
   (
       SELECT 1
       FROM omp.RolePermissions
       WHERE RoleId = @PortalAdminsRoleId
         AND PermissionId = @ServiceViewPermissionId
   )
    INSERT INTO omp.RolePermissions(RoleId, PermissionId)
    VALUES(@PortalAdminsRoleId, @ServiceViewPermissionId);

IF @PortalAdminsRoleId IS NOT NULL
   AND NOT EXISTS
   (
       SELECT 1
       FROM omp.RolePermissions
       WHERE RoleId = @PortalAdminsRoleId
         AND PermissionId = @ServiceAdminPermissionId
   )
    INSERT INTO omp.RolePermissions(RoleId, PermissionId)
    VALUES(@PortalAdminsRoleId, @ServiceAdminPermissionId);

SELECT @ServiceModuleInstanceId = COALESCE(
    (
        SELECT ModuleInstanceId
        FROM omp.ModuleInstances
        WHERE InstanceId = @InstanceId
          AND ModuleInstanceKey = N'example_serviceapp'
    ),
    @ServiceModuleInstanceId);

IF NOT EXISTS (SELECT 1 FROM omp.ModuleInstances WHERE ModuleInstanceId = @ServiceModuleInstanceId)
BEGIN
    INSERT INTO omp.ModuleInstances(
        ModuleInstanceId,
        InstanceId,
        ModuleId,
        ModuleInstanceKey,
        DisplayName,
        Description,
        IsEnabled,
        SortOrder)
    VALUES(
        @ServiceModuleInstanceId,
        @InstanceId,
        @ServiceModuleId,
        N'example_serviceapp',
        N'Example ServiceApp',
        N'Example module instance with both web and service apps',
        1,
        400);
END
ELSE
BEGIN
    UPDATE omp.ModuleInstances
    SET InstanceId = @InstanceId,
        ModuleId = @ServiceModuleId,
        ModuleInstanceKey = N'example_serviceapp',
        DisplayName = N'Example ServiceApp',
        Description = N'Example module instance with both web and service apps',
        SortOrder = 400,
        UpdatedUtc = SYSUTCDATETIME()
    WHERE ModuleInstanceId = @ServiceModuleInstanceId;
END

IF NOT EXISTS
(
    SELECT 1
    FROM omp.InstanceTemplateModuleInstances
    WHERE InstanceTemplateId = @InstanceTemplateId
      AND ModuleInstanceKey = N'example_serviceapp'
)
BEGIN
    INSERT INTO omp.InstanceTemplateModuleInstances(
        InstanceTemplateId,
        ModuleId,
        ModuleInstanceKey,
        DisplayName,
        Description,
        SortOrder)
    VALUES(
        @InstanceTemplateId,
        @ServiceModuleId,
        N'example_serviceapp',
        N'Example ServiceApp',
        N'Example module instance with both web and service apps',
        400);
END

SELECT @ServiceTemplateModuleInstanceId = InstanceTemplateModuleInstanceId
FROM omp.InstanceTemplateModuleInstances
WHERE InstanceTemplateId = @InstanceTemplateId
  AND ModuleInstanceKey = N'example_serviceapp';

SELECT @ServiceWebAppInstanceId = COALESCE(
    (
        SELECT AppInstanceId
        FROM omp.AppInstances
        WHERE ModuleInstanceId = @ServiceModuleInstanceId
          AND AppInstanceKey = N'example_serviceapp_webapp'
    ),
    @ServiceWebAppInstanceId);

IF NOT EXISTS (SELECT 1 FROM omp.AppInstances WHERE AppInstanceId = @ServiceWebAppInstanceId)
BEGIN
    INSERT INTO omp.AppInstances(
        AppInstanceId,
        ModuleInstanceId,
        HostId,
        AppId,
        AppInstanceKey,
        DisplayName,
        Description,
        RoutePath,
        InstallationName,
        IsEnabled,
        IsAllowed,
        DesiredState,
        SortOrder)
    VALUES(
        @ServiceWebAppInstanceId,
        @ServiceModuleInstanceId,
        @SampleHostId,
        @ServiceWebAppId,
        N'example_serviceapp_webapp',
        N'Example ServiceApp',
        N'Primary web app instance for the example HostAppModule',
        N'ExampleServiceAppModule',
        N'webapp',
        1,
        1,
        1,
        400);
END
ELSE
BEGIN
    UPDATE omp.AppInstances
    SET ModuleInstanceId = @ServiceModuleInstanceId,
        -- Direct host placement and template placement are mutually exclusive
        -- (CK_omp_AppInstances_OneHostPlacement). A re-run against a live
        -- installation must not fail on -- or steal -- a placement the row
        -- already has (a template-placed row carries TargetHostTemplateId, and
        -- assigning HostId then violates the constraint and aborts the whole
        -- definition import; observed 2026-08-20). Only assign the sample host
        -- when the row is not placed at all.
        HostId = CASE WHEN HostId IS NULL AND TargetHostTemplateId IS NULL THEN @SampleHostId ELSE HostId END,
        AppId = @ServiceWebAppId,
        AppInstanceKey = N'example_serviceapp_webapp',
        DisplayName = N'Example ServiceApp',
        Description = N'Primary web app instance for the example HostAppModule',
        RoutePath = COALESCE(NULLIF(RoutePath, N''), N'ExampleServiceAppModule'),
        InstallationName = COALESCE(NULLIF(InstallationName, N''), N'webapp'),
        -- IsEnabled/IsAllowed/DesiredState are seeded on INSERT only; a re-run
        -- must not start an app instance an operator has stopped.
        SortOrder = 400,
        UpdatedUtc = SYSUTCDATETIME()
    WHERE AppInstanceId = @ServiceWebAppInstanceId;
END

IF NOT EXISTS
(
    SELECT 1
    FROM omp.InstanceTemplateAppInstances
    WHERE InstanceTemplateModuleInstanceId = @ServiceTemplateModuleInstanceId
      AND AppInstanceKey = N'example_serviceapp_webapp'
)
BEGIN
    INSERT INTO omp.InstanceTemplateAppInstances(
        InstanceTemplateModuleInstanceId,
        InstanceTemplateHostId,
        AppId,
        AppInstanceKey,
        DisplayName,
        Description,
        RoutePath,
        InstallationName,
        DesiredState,
        SortOrder)
    VALUES(
        @ServiceTemplateModuleInstanceId,
        @SampleTemplateHostId,
        @ServiceWebAppId,
        N'example_serviceapp_webapp',
        N'Example ServiceApp',
        N'Primary web app instance for the example HostAppModule',
        N'ExampleServiceAppModule',
        N'webapp',
        1,
        400);
END

SELECT @ServiceAppInstanceId = COALESCE(
    (
        SELECT AppInstanceId
        FROM omp.AppInstances
        WHERE ModuleInstanceId = @ServiceModuleInstanceId
          AND AppInstanceKey = N'example_serviceapp_service'
    ),
    @ServiceAppInstanceId);

IF NOT EXISTS (SELECT 1 FROM omp.AppInstances WHERE AppInstanceId = @ServiceAppInstanceId)
BEGIN
    INSERT INTO omp.AppInstances(
        AppInstanceId,
        ModuleInstanceId,
        HostId,
        AppId,
        AppInstanceKey,
        DisplayName,
        Description,
        InstallPath,
        InstallationName,
        ConfigId,
        ExpectedLogin,
        ExpectedClientHostName,
        ExpectedClientIp,
        IsEnabled,
        IsAllowed,
        DesiredState,
        SortOrder)
    VALUES(
        @ServiceAppInstanceId,
        @ServiceModuleInstanceId,
        @SampleHostId,
        @ServiceAppId,
        N'example_serviceapp_service',
        N'Example Service Worker',
        N'Primary service app instance for the example HostAppModule',
        N'ExampleServiceAppModule',
        N'OMP.Service.ExampleServiceAppModule',
        @InitialServiceConfigId,
        /*
        Example identity placeholders below are descriptive on purpose so the expected format is obvious.
        Replace them with the real service account, host name and client IP before starting the worker.
        */
        N'DOMAIN\\ServiceAccountName',
        N'hostname.example.com',
        N'192.168.1.100',
        1,
        1,
        1,
        401);
END
ELSE
BEGIN
    UPDATE omp.AppInstances
    SET ModuleInstanceId = @ServiceModuleInstanceId,
        -- Placement-preserving for the same reason as the webapp row above
        -- (CK_omp_AppInstances_OneHostPlacement).
        HostId = CASE WHEN HostId IS NULL AND TargetHostTemplateId IS NULL THEN @SampleHostId ELSE HostId END,
        AppId = @ServiceAppId,
        AppInstanceKey = N'example_serviceapp_service',
        DisplayName = N'Example Service Worker',
        Description = N'Primary service app instance for the example HostAppModule',
        InstallPath = N'ExampleServiceAppModule',
        InstallationName = N'OMP.Service.ExampleServiceAppModule',
        -- ExpectedLogin/ExpectedClientHostName/ExpectedClientIp are seeded as
        -- descriptive placeholders on INSERT only; a re-run must not overwrite
        -- identity values an operator has configured on a live installation.
        -- ConfigId/IsEnabled/IsAllowed/DesiredState are seeded on INSERT only for
        -- the same reason. NULL is a valid ConfigId choice (default options).
        SortOrder = 401,
        UpdatedUtc = SYSUTCDATETIME()
    WHERE AppInstanceId = @ServiceAppInstanceId;
END

IF NOT EXISTS
(
    SELECT 1
    FROM omp.InstanceTemplateAppInstances
    WHERE InstanceTemplateModuleInstanceId = @ServiceTemplateModuleInstanceId
      AND AppInstanceKey = N'example_serviceapp_service'
)
BEGIN
    INSERT INTO omp.InstanceTemplateAppInstances(
        InstanceTemplateModuleInstanceId,
        InstanceTemplateHostId,
        AppId,
        AppInstanceKey,
        DisplayName,
        Description,
        InstallPath,
        InstallationName,
        DesiredConfigId,
        ExpectedLogin,
        ExpectedClientHostName,
        ExpectedClientIp,
        DesiredState,
        SortOrder)
    VALUES(
        @ServiceTemplateModuleInstanceId,
        @SampleTemplateHostId,
        @ServiceAppId,
        N'example_serviceapp_service',
        N'Example Service Worker',
        N'Primary service app instance for the example HostAppModule',
        N'ExampleServiceAppModule',
        N'OMP.Service.ExampleServiceAppModule',
        @InitialServiceConfigId,
        N'DOMAIN\\ServiceAccountName',
        N'hostname.example.com',
        N'192.168.1.100',
        1,
        401);
END

UPDATE omp.InstanceTemplateAppInstances
SET InstallationName = N'OMP.Service.ExampleServiceAppModule'
WHERE InstanceTemplateModuleInstanceId = @ServiceTemplateModuleInstanceId
  AND AppInstanceKey = N'example_serviceapp_service';


-------------------------------------------------------------------------------
-- Seed sample jobs for the service-backed example
-------------------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM omp_example_serviceapp.Jobs)
BEGIN
    INSERT INTO omp_example_serviceapp.Jobs(RequestType, PayloadJson, Status, RequestedUtc, RequestedBy)
    VALUES
        (N'sample.run', N'{"message":"hello from OMP"}', 0, SYSUTCDATETIME(), N'install-script'),
        (N'sample.run', N'{"message":"second sample job"}', 0, SYSUTCDATETIME(), N'install-script');
END
GO


-------------------------------------------------------------------------------
GO
