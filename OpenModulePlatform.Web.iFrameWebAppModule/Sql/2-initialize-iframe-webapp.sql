-- File: OpenModulePlatform.Web.iFrameWebAppModule/sql/2-initialize-iframe-webapp.sql
/*
Seeds default values and OMP registration rows for the iFrame Web App module.

Prerequisites:
- Run ../../sql/1-setup-openmoduleplatform.sql
- Run ../../sql/2-initialize-openmoduleplatform.sql
- Run 1-setup-iframe-webapp.sql
*/
USE [OpenModulePlatform];
GO

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET ARITHABORT ON;
SET NUMERIC_ROUNDABORT OFF;

-- Seed default iframe targets and sets
--
-- This script runs again on live installations. Targets, sets and set memberships are
-- administrator configuration once they exist, so they are only inserted when missing.
-------------------------------------------------------------------------------
SET IDENTITY_INSERT omp_iframe.urls ON;
GO

IF NOT EXISTS (SELECT 1 FROM omp_iframe.urls WHERE [id] = 1)
BEGIN
    INSERT INTO omp_iframe.urls([id], [url], [displayname], [allowed_roles], [enabled])
    VALUES(1, N'/', N'Portal', NULL, 1);
END
GO

-- The example targets are optional: they are seeded together with the 'examples' set and
-- are not recreated after an administrator has removed them.
IF NOT EXISTS (SELECT 1 FROM omp_iframe.url_sets WHERE [set_key] = N'examples')
   AND NOT EXISTS (SELECT 1 FROM omp_iframe.urls WHERE [id] = 2)
BEGIN
    INSERT INTO omp_iframe.urls([id], [url], [displayname], [allowed_roles], [enabled])
    VALUES(2, N'/ExampleWebAppModule', N'Example Web App Module', NULL, 1);
END
GO

IF NOT EXISTS (SELECT 1 FROM omp_iframe.url_sets WHERE [set_key] = N'examples')
   AND NOT EXISTS (SELECT 1 FROM omp_iframe.urls WHERE [id] = 3)
BEGIN
    INSERT INTO omp_iframe.urls([id], [url], [displayname], [allowed_roles], [enabled])
    VALUES(3, N'/ExampleServiceAppModule', N'Example Service App Module', NULL, 1);
END
GO

SET IDENTITY_INSERT omp_iframe.urls OFF;
GO

-- Default memberships belong to the creation of a set; an existing set keeps its own.
DECLARE @IFrameCreatedUrlSets TABLE
(
    [set_key] nvarchar(100) NOT NULL PRIMARY KEY
);

IF NOT EXISTS (SELECT 1 FROM omp_iframe.url_sets WHERE [set_key] = N'default')
BEGIN
    INSERT INTO omp_iframe.url_sets([set_key], [displayname], [enabled])
    VALUES(N'default', N'Default', 1);

    INSERT INTO @IFrameCreatedUrlSets([set_key]) VALUES(N'default');
END

IF NOT EXISTS (SELECT 1 FROM omp_iframe.url_sets WHERE [set_key] = N'portal')
BEGIN
    INSERT INTO omp_iframe.url_sets([set_key], [displayname], [enabled])
    VALUES(N'portal', N'Portal', 1);

    INSERT INTO @IFrameCreatedUrlSets([set_key]) VALUES(N'portal');
END

IF NOT EXISTS (SELECT 1 FROM omp_iframe.url_sets WHERE [set_key] = N'examples')
BEGIN
    INSERT INTO omp_iframe.url_sets([set_key], [displayname], [enabled])
    VALUES(N'examples', N'Examples', 1);

    INSERT INTO @IFrameCreatedUrlSets([set_key]) VALUES(N'examples');
END

INSERT INTO omp_iframe.url_set_urls([url_set_id], [url_id], [sort_order])
SELECT url_set.[id], target.[id], seed.[sort_order]
FROM
(
    VALUES
        (N'default', 1, 10),
        (N'default', 2, 20),
        (N'default', 3, 30),
        (N'portal', 1, 10),
        (N'examples', 2, 10),
        (N'examples', 3, 20)
) AS seed([set_key], [url_id], [sort_order])
INNER JOIN @IFrameCreatedUrlSets AS created
    ON created.[set_key] = seed.[set_key]
INNER JOIN omp_iframe.url_sets AS url_set
    ON url_set.[set_key] = seed.[set_key]
INNER JOIN omp_iframe.urls AS target
    ON target.[id] = seed.[url_id]
WHERE NOT EXISTS
(
    SELECT 1
    FROM omp_iframe.url_set_urls AS existing
    WHERE existing.[url_set_id] = url_set.[id]
      AND existing.[url_id] = target.[id]
);

-------------------------------------------------------------------------------
-- Register built-in iframe web app module
-------------------------------------------------------------------------------
DECLARE @InstanceId uniqueidentifier;
DECLARE @InstanceTemplateId int;
DECLARE @PortalAdminsRoleId int;
DECLARE @IFrameModuleId int;
DECLARE @IFrameModuleInstanceId uniqueidentifier = '11111111-1111-1111-1111-111111111221';
DECLARE @IFrameTemplateModuleInstanceId int;
DECLARE @IFrameAppId int;
DECLARE @IFrameAppInstanceId uniqueidentifier = '11111111-1111-1111-1111-111111111222';
DECLARE @IFrameViewPermissionId int;
DECLARE @IFrameAdminPermissionId int;

SELECT @InstanceId = InstanceId, @InstanceTemplateId = InstanceTemplateId
FROM omp.Instances
WHERE InstanceKey = N'default';

IF @InstanceId IS NULL
    THROW 50000, 'Default OMP instance not found. Run SQL_Setup_OpenModulePlatform.sql and SQL_Initialize_OpenModulePlatform.sql first.', 1;

SELECT @PortalAdminsRoleId = RoleId FROM omp.Roles WHERE Name = N'PortalAdmins';

-- iFrame Web App registration
--
-- IsEnabled, IsAllowed, DesiredState and host placement are seeded on INSERT only; a
-- re-run must not start or move an app that an administrator has stopped or placed.
-------------------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM omp.Permissions WHERE Name = N'IFrameWebAppModule.View')
    INSERT INTO omp.Permissions(Name, Description) VALUES(N'IFrameWebAppModule.View', N'Read access to the iFrame Web App');

IF NOT EXISTS (SELECT 1 FROM omp.Permissions WHERE Name = N'IFrameWebAppModule.Admin')
    INSERT INTO omp.Permissions(Name, Description)
    VALUES(
        N'IFrameWebAppModule.Admin',
        N'Administrative access to the iFrame Web App');

SELECT @IFrameViewPermissionId = PermissionId FROM omp.Permissions WHERE Name = N'IFrameWebAppModule.View';
SELECT @IFrameAdminPermissionId = PermissionId FROM omp.Permissions WHERE Name = N'IFrameWebAppModule.Admin';

IF EXISTS (SELECT 1 FROM omp.Modules WHERE ModuleKey = N'iframe_webapp')
BEGIN
    UPDATE omp.Modules
    SET DisplayName = N'iFrame Web App',
        ModuleType = N'WebAppModule',
        SchemaName = N'omp_iframe',
        Description = N'Razor wrapper app that renders database-backed iframe targets inside an OMP shell',
        SortOrder = 320,
        UpdatedUtc = SYSUTCDATETIME()
    WHERE ModuleKey = N'iframe_webapp';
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
        N'iframe_webapp',
        N'iFrame Web App',
        N'WebAppModule',
        N'omp_iframe',
        N'Razor wrapper app that renders database-backed iframe targets inside an OMP shell',
        1,
        320);
END

SELECT @IFrameModuleId = ModuleId FROM omp.Modules WHERE ModuleKey = N'iframe_webapp';

IF EXISTS (SELECT 1 FROM omp.Apps WHERE ModuleId = @IFrameModuleId AND AppKey = N'iframe_webapp_webapp')
BEGIN
    UPDATE omp.Apps
    SET DisplayName = N'iFrame Web App',
        AppType = N'WebApp',
        Description = N'Web app definition for the first-party iFrame wrapper module',
        SortOrder = 320,
        UpdatedUtc = SYSUTCDATETIME()
    WHERE ModuleId = @IFrameModuleId AND AppKey = N'iframe_webapp_webapp';
END
ELSE
BEGIN
    INSERT INTO omp.Apps(
        ModuleId,
        AppKey,
        DisplayName,
        AppType,
        Description,
        IsEnabled,
        SortOrder)
    VALUES(
        @IFrameModuleId,
        N'iframe_webapp_webapp',
        N'iFrame Web App',
        N'WebApp',
        N'Web app definition for the first-party iFrame wrapper module',
        1,
        320);
END

SELECT @IFrameAppId = AppId FROM omp.Apps WHERE ModuleId = @IFrameModuleId AND AppKey = N'iframe_webapp_webapp';

IF NOT EXISTS (SELECT 1 FROM omp.AppPermissions WHERE AppId = @IFrameAppId AND PermissionId = @IFrameViewPermissionId)
    INSERT INTO omp.AppPermissions(AppId, PermissionId, RequireAll) VALUES(@IFrameAppId, @IFrameViewPermissionId, 0);

IF @PortalAdminsRoleId IS NOT NULL
   AND NOT EXISTS
   (
       SELECT 1
       FROM omp.RolePermissions
       WHERE RoleId = @PortalAdminsRoleId
         AND PermissionId = @IFrameViewPermissionId
   )
    INSERT INTO omp.RolePermissions(RoleId, PermissionId)
    VALUES(@PortalAdminsRoleId, @IFrameViewPermissionId);

IF @PortalAdminsRoleId IS NOT NULL
   AND NOT EXISTS
   (
       SELECT 1
       FROM omp.RolePermissions
       WHERE RoleId = @PortalAdminsRoleId
         AND PermissionId = @IFrameAdminPermissionId
   )
    INSERT INTO omp.RolePermissions(RoleId, PermissionId)
    VALUES(@PortalAdminsRoleId, @IFrameAdminPermissionId);

IF NOT EXISTS (SELECT 1 FROM omp.ModuleInstances WHERE ModuleInstanceId = @IFrameModuleInstanceId)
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
        @IFrameModuleInstanceId,
        @InstanceId,
        @IFrameModuleId,
        N'iframe_webapp',
        N'iFrame Web App',
        N'First-party iframe wrapper app instance',
        1,
        320);
END
ELSE
BEGIN
    UPDATE omp.ModuleInstances
    SET InstanceId = @InstanceId,
        ModuleId = @IFrameModuleId,
        ModuleInstanceKey = N'iframe_webapp',
        DisplayName = N'iFrame Web App',
        Description = N'First-party iframe wrapper app instance',
        SortOrder = 320,
        UpdatedUtc = SYSUTCDATETIME()
    WHERE ModuleInstanceId = @IFrameModuleInstanceId;
END

IF NOT EXISTS
(
    SELECT 1
    FROM omp.InstanceTemplateModuleInstances
    WHERE InstanceTemplateId = @InstanceTemplateId
      AND ModuleInstanceKey = N'iframe_webapp'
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
        @IFrameModuleId,
        N'iframe_webapp',
        N'iFrame Web App',
        N'First-party iframe wrapper app instance in the default template',
        320);
END

SELECT @IFrameTemplateModuleInstanceId = InstanceTemplateModuleInstanceId
FROM omp.InstanceTemplateModuleInstances
WHERE InstanceTemplateId = @InstanceTemplateId
  AND ModuleInstanceKey = N'iframe_webapp';

IF NOT EXISTS (SELECT 1 FROM omp.AppInstances WHERE AppInstanceId = @IFrameAppInstanceId)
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
        @IFrameAppInstanceId,
        @IFrameModuleInstanceId,
        NULL,
        @IFrameAppId,
        N'iframe_webapp_webapp',
        N'iFrame Web App',
        N'Primary web app instance for the first-party iFrame module',
        N'iFrameWebAppModule',
        N'iframe-webapp',
        1,
        1,
        1,
        320);
END
ELSE
BEGIN
    UPDATE omp.AppInstances
    SET ModuleInstanceId = @IFrameModuleInstanceId,
        AppId = @IFrameAppId,
        AppInstanceKey = N'iframe_webapp_webapp',
        DisplayName = N'iFrame Web App',
        Description = N'Primary web app instance for the first-party iFrame module',
        RoutePath = N'iFrameWebAppModule',
        InstallationName = N'iframe-webapp',
        SortOrder = 320,
        UpdatedUtc = SYSUTCDATETIME()
    WHERE AppInstanceId = @IFrameAppInstanceId;
END

IF NOT EXISTS
(
    SELECT 1
    FROM omp.InstanceTemplateAppInstances
    WHERE InstanceTemplateModuleInstanceId = @IFrameTemplateModuleInstanceId
      AND AppInstanceKey = N'iframe_webapp_webapp'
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
        @IFrameTemplateModuleInstanceId,
        NULL,
        @IFrameAppId,
        N'iframe_webapp_webapp',
        N'iFrame Web App',
        N'Primary web app instance for the first-party iFrame module',
        N'iFrameWebAppModule',
        N'iframe-webapp',
        1,
        320);
END
GO
