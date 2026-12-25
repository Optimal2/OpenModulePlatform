-- File: OpenModulePlatform.Portal/sql/2-initialize-omp-portal.sql
-- IMPORTANT: use the HostAgent-first installer for automated local installs, or
-- replace the bootstrap literal below manually with a single-quote-escaped
-- Windows principal.
/*
Seeds default values and OMP registration rows for the OMP Portal.

Prerequisites:
- Run ../../sql/1-setup-openmoduleplatform.sql
- Run ../../sql/2-initialize-openmoduleplatform.sql
- Run 1-setup-omp-portal.sql
  receive the initial PortalAdmins role. Prefer the HostAgent-first installer
  for local installs because it escapes the value before running SQL.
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

DECLARE @DefaultInstanceId uniqueidentifier;
DECLARE @DefaultPortalModuleInstanceId uniqueidentifier;
DECLARE @DefaultPortalAppInstanceId uniqueidentifier;
DECLARE @PortalModuleId int;
DECLARE @PortalAppId int;
DECLARE @PortalViewPermissionId int;
DECLARE @PortalAdminPermissionId int;
DECLARE @PortalUserLogPermissionId int;
DECLARE @PortalSystemLogPermissionId int;
DECLARE @PortalAdminsRoleId int;
DECLARE @DefaultInstanceTemplateId int;
DECLARE @DefaultTemplatePortalModuleInstanceId int;
DECLARE @BootstrapPortalAdminPrincipal nvarchar(256) = N'__BOOTSTRAP_PORTAL_ADMIN_PRINCIPAL__';

IF @BootstrapPortalAdminPrincipal = N'__BOOTSTRAP_PORTAL_ADMIN_PRINCIPAL__'
BEGIN
    THROW 51000, 'Set @BootstrapPortalAdminPrincipal before running this script, or use the HostAgent-first installer profile bootstrapPortalAdminPrincipal setting to let the bootstrapper safely patch it.', 1;
END

SELECT @DefaultInstanceId = InstanceId,
       @DefaultInstanceTemplateId = InstanceTemplateId
FROM omp.Instances
WHERE InstanceKey = N'default';

IF @DefaultInstanceTemplateId IS NULL
    THROW 50000, 'Default OMP instance not found. Run the core SQL setup/init scripts first.', 1;

IF NOT EXISTS (SELECT 1 FROM omp.Permissions WHERE Name = N'OMP.Portal.View')
    INSERT INTO omp.Permissions(Name, Description) VALUES(N'OMP.Portal.View', N'Read access to the OMP Portal');

IF NOT EXISTS (SELECT 1 FROM omp.Permissions WHERE Name = N'OMP.Portal.Admin')
    INSERT INTO omp.Permissions(Name, Description) VALUES(N'OMP.Portal.Admin', N'Administrative access to the OMP Portal');

-- Read access to the user log (the audit trail) on its own, for auditors and
-- reviewers who must not get the rest of the admin area. PortalAdmins hold it
-- too, so the page never disappears for an administrator.
IF NOT EXISTS (SELECT 1 FROM omp.Permissions WHERE Name = N'OMP.Portal.UserLog.View')
    INSERT INTO omp.Permissions(Name, Description) VALUES(N'OMP.Portal.UserLog.View', N'Read access to the OMP Portal user log (audit trail) without other Portal admin rights');

SELECT @PortalViewPermissionId = PermissionId FROM omp.Permissions WHERE Name = N'OMP.Portal.View';
SELECT @PortalAdminPermissionId = PermissionId FROM omp.Permissions WHERE Name = N'OMP.Portal.Admin';
-- Read access to the system log (what the platform's processes reported at
-- Warn and above) on its own, for the people who run the system. PortalAdmins
-- hold it too.
IF NOT EXISTS (SELECT 1 FROM omp.Permissions WHERE Name = N'OMP.Portal.SystemLog.View')
    INSERT INTO omp.Permissions(Name, Description) VALUES(N'OMP.Portal.SystemLog.View', N'Read access to the OMP system log (what the platform''s processes reported at Warn and above) without other Portal admin rights');

SELECT @PortalUserLogPermissionId = PermissionId FROM omp.Permissions WHERE Name = N'OMP.Portal.UserLog.View';
SELECT @PortalSystemLogPermissionId = PermissionId FROM omp.Permissions WHERE Name = N'OMP.Portal.SystemLog.View';
SELECT @PortalAdminsRoleId = RoleId FROM omp.Roles WHERE Name = N'PortalAdmins';

IF @PortalAdminsRoleId IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM omp.RolePermissions WHERE RoleId = @PortalAdminsRoleId AND PermissionId = @PortalViewPermissionId)
    INSERT INTO omp.RolePermissions(RoleId, PermissionId) VALUES(@PortalAdminsRoleId, @PortalViewPermissionId);

IF @PortalAdminsRoleId IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM omp.RolePermissions WHERE RoleId = @PortalAdminsRoleId AND PermissionId = @PortalAdminPermissionId)
    INSERT INTO omp.RolePermissions(RoleId, PermissionId) VALUES(@PortalAdminsRoleId, @PortalAdminPermissionId);

IF @PortalAdminsRoleId IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM omp.RolePermissions WHERE RoleId = @PortalAdminsRoleId AND PermissionId = @PortalUserLogPermissionId)
    INSERT INTO omp.RolePermissions(RoleId, PermissionId) VALUES(@PortalAdminsRoleId, @PortalUserLogPermissionId);

IF @PortalAdminsRoleId IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM omp.RolePermissions WHERE RoleId = @PortalAdminsRoleId AND PermissionId = @PortalSystemLogPermissionId)
    INSERT INTO omp.RolePermissions(RoleId, PermissionId) VALUES(@PortalAdminsRoleId, @PortalSystemLogPermissionId);

/*
Bootstrap portal administrator rows.

Set @BootstrapPortalAdminPrincipal before you try to sign in to OMP Portal.
Examples:
- DOMAIN\your.user
- DOMAIN\OMP Portal Admins

The core initialization script owns the initial role principal insert. This
script adds the configured principal only while PortalAdmins has no principals
other than the DOMAIN\UserOrGroup value of the shipped sample profiles, so a
rerun does not restore an administrator that has been removed.

Do not pass the principal through sqlcmd -v. SQLCMD variables are textual
substitution before T-SQL parsing, so values containing SQL metacharacters cannot
be safely validated inside this script after substitution. Use the PowerShell
installer for automated local runs, or manually escape single quotes in the
literal above.
*/
-- The first check ignores the principal type, because the core script may have
-- stored the configured principal as a group.
IF @PortalAdminsRoleId IS NOT NULL
   AND NOT EXISTS
   (
       SELECT 1
       FROM omp.RolePrincipals
       WHERE RoleId = @PortalAdminsRoleId
         AND (Principal <> N'DOMAIN\UserOrGroup' OR Principal = @BootstrapPortalAdminPrincipal)
   )
   AND NOT EXISTS
   (
       SELECT 1
       FROM omp.RolePrincipals
       WHERE RoleId = @PortalAdminsRoleId
         AND PrincipalType = N'ADUser'
         AND Principal = @BootstrapPortalAdminPrincipal
   )
BEGIN
    INSERT INTO omp.RolePrincipals(RoleId, PrincipalType, Principal)
    VALUES(@PortalAdminsRoleId, N'ADUser', @BootstrapPortalAdminPrincipal);
END

-- The registration rows below are seeded in full on INSERT only. A rerun refreshes
-- names and sort order, but keeps the enabled flags, state and host placement an
-- operator has chosen, and fills the route and installation name only when missing.
IF EXISTS (SELECT 1 FROM omp.Modules WHERE ModuleKey = N'omp_portal')
BEGIN
    UPDATE omp.Modules
    SET DisplayName = N'OMP Portal',
        ModuleType = N'WebAppModule',
        SchemaName = N'omp_portal',
        Description = N'Core portal web app for OpenModulePlatform',
        SortOrder = 100,
        UpdatedUtc = SYSUTCDATETIME()
    WHERE ModuleKey = N'omp_portal';
END
ELSE
BEGIN
    INSERT INTO omp.Modules(ModuleKey, DisplayName, ModuleType, SchemaName, Description, IsEnabled, SortOrder)
    VALUES(N'omp_portal', N'OMP Portal', N'WebAppModule', N'omp_portal', N'Core portal web app for OpenModulePlatform', 1, 100);
END

SELECT @PortalModuleId = ModuleId FROM omp.Modules WHERE ModuleKey = N'omp_portal';

IF EXISTS (SELECT 1 FROM omp.Apps WHERE ModuleId = @PortalModuleId AND AppKey = N'omp_portal')
BEGIN
    UPDATE omp.Apps
    SET DisplayName = N'OMP Portal',
        AppType = N'Portal',
        Description = N'Primary OMP portal web application',
        SortOrder = 100,
        UpdatedUtc = SYSUTCDATETIME()
    WHERE ModuleId = @PortalModuleId AND AppKey = N'omp_portal';
END
ELSE
BEGIN
    INSERT INTO omp.Apps(ModuleId, AppKey, DisplayName, AppType, Description, IsEnabled, SortOrder)
    VALUES(@PortalModuleId, N'omp_portal', N'OMP Portal', N'Portal', N'Primary OMP portal web application', 1, 100);
END

SELECT @PortalAppId = AppId FROM omp.Apps WHERE ModuleId = @PortalModuleId AND AppKey = N'omp_portal';

IF NOT EXISTS (SELECT 1 FROM omp.AppPermissions WHERE AppId = @PortalAppId AND PermissionId = @PortalViewPermissionId)
    INSERT INTO omp.AppPermissions(AppId, PermissionId, RequireAll) VALUES(@PortalAppId, @PortalViewPermissionId, 0);

SELECT @DefaultPortalModuleInstanceId = ModuleInstanceId
FROM omp.ModuleInstances
WHERE InstanceId = @DefaultInstanceId
  AND ModuleInstanceKey = N'omp_portal';

IF @DefaultPortalModuleInstanceId IS NULL
BEGIN
    SET @DefaultPortalModuleInstanceId = NEWID();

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
        @DefaultPortalModuleInstanceId,
        @DefaultInstanceId,
        @PortalModuleId,
        N'omp_portal',
        N'OMP Portal',
        N'Portal app instance for the default OMP instance',
        1,
        100);
END
ELSE
BEGIN
    UPDATE omp.ModuleInstances
    SET InstanceId = @DefaultInstanceId,
        ModuleId = @PortalModuleId,
        ModuleInstanceKey = N'omp_portal',
        DisplayName = N'OMP Portal',
        Description = N'Portal app instance for the default OMP instance',
        SortOrder = 100,
        UpdatedUtc = SYSUTCDATETIME()
    WHERE ModuleInstanceId = @DefaultPortalModuleInstanceId;
END

IF NOT EXISTS
(
    SELECT 1
    FROM omp.InstanceTemplateModuleInstances
    WHERE InstanceTemplateId = @DefaultInstanceTemplateId
      AND ModuleInstanceKey = N'omp_portal'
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
        @DefaultInstanceTemplateId,
        @PortalModuleId,
        N'omp_portal',
        N'OMP Portal',
        N'Portal app instance for the default template',
        100);
END

SELECT @DefaultTemplatePortalModuleInstanceId = InstanceTemplateModuleInstanceId
FROM omp.InstanceTemplateModuleInstances
WHERE InstanceTemplateId = @DefaultInstanceTemplateId
  AND ModuleInstanceKey = N'omp_portal';

SELECT @DefaultPortalAppInstanceId = AppInstanceId
FROM omp.AppInstances
WHERE ModuleInstanceId = @DefaultPortalModuleInstanceId
  AND AppInstanceKey = N'omp_portal';

IF @DefaultPortalAppInstanceId IS NULL
BEGIN
    SET @DefaultPortalAppInstanceId = NEWID();

    INSERT INTO omp.AppInstances(
        AppInstanceId, ModuleInstanceId, HostId, AppId, AppInstanceKey, DisplayName, Description,
        RoutePath, InstallationName, IsEnabled, IsAllowed, DesiredState, SortOrder)
    VALUES(
        @DefaultPortalAppInstanceId, @DefaultPortalModuleInstanceId, NULL, @PortalAppId, N'omp_portal', N'OMP Portal',
        N'Primary OMP portal app instance for the default OMP instance', N'', N'portal', 1, 1, 1, 100);
END
ELSE
BEGIN
    UPDATE omp.AppInstances
    SET ModuleInstanceId = @DefaultPortalModuleInstanceId,
        AppId = @PortalAppId,
        AppInstanceKey = N'omp_portal',
        DisplayName = N'OMP Portal',
        Description = N'Primary OMP portal app instance for the default OMP instance',
        RoutePath = COALESCE(RoutePath, N''),
        InstallationName = COALESCE(NULLIF(InstallationName, N''), N'portal'),
        SortOrder = 100,
        UpdatedUtc = SYSUTCDATETIME()
    WHERE AppInstanceId = @DefaultPortalAppInstanceId;
END

IF NOT EXISTS
(
    SELECT 1
    FROM omp.InstanceTemplateAppInstances
    WHERE InstanceTemplateModuleInstanceId = @DefaultTemplatePortalModuleInstanceId
      AND AppInstanceKey = N'omp_portal'
)
BEGIN
    INSERT INTO omp.InstanceTemplateAppInstances(
        InstanceTemplateModuleInstanceId, InstanceTemplateHostId, AppId, AppInstanceKey, DisplayName, Description,
        RoutePath, InstallationName, DesiredState, SortOrder)
    VALUES(
        @DefaultTemplatePortalModuleInstanceId, NULL, @PortalAppId, N'omp_portal', N'OMP Portal',
        N'Primary OMP portal app instance for the default template', N'', N'portal', 1, 100);
END
GO

-------------------------------------------------------------------------------
-- Admin quick links box (shared LinkBox storage in omp.link_box_items).
-- Seeded ONCE: the guard is the box registry row, so links an admin later
-- deletes through the editor never resurrect on repeated initialize runs.
-- Labels are localization keys resolved resx-first at render time.
-------------------------------------------------------------------------------
IF OBJECT_ID(N'omp.link_boxes', N'U') IS NOT NULL
   AND OBJECT_ID(N'omp.link_box_items', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM omp.link_boxes WHERE box_key = N'portal.admin-quicklinks')
BEGIN
    INSERT INTO omp.link_boxes(box_key, title, required_permission, sort_order)
    VALUES(N'portal.admin-quicklinks', N'Admin quick links', NULL, 0);

    INSERT INTO omp.link_box_items(box_key, label, url, group_key, sort_order)
    VALUES
        (N'portal.admin-quicklinks', N'Overview', N'/admin/overview', NULL, 0),
        (N'portal.admin-quicklinks', N'Installation', N'/admin/instancetemplateedit?id=1', NULL, 1),
        (N'portal.admin-quicklinks', N'Navigation', N'/admin/navigation', NULL, 2),
        (N'portal.admin-quicklinks', N'Instances', N'/admin/instances', N'topology', 3),
        (N'portal.admin-quicklinks', N'App instances', N'/admin/appinstances', N'topology', 4),
        (N'portal.admin-quicklinks', N'Module instances', N'/admin/moduleinstances', N'topology', 5),
        (N'portal.admin-quicklinks', N'Hosts', N'/admin/hosts', N'topology', 6),
        (N'portal.admin-quicklinks', N'Host resources', N'/admin/hostresources', N'topology', 7),
        (N'portal.admin-quicklinks', N'Host deployments', N'/admin/hostdeployments', N'topology', 8),
        (N'portal.admin-quicklinks', N'Configuration overlays', N'/admin/configoverlays', N'topology', 9),
        (N'portal.admin-quicklinks', N'Modules', N'/admin/modules', N'modules', 10),
        (N'portal.admin-quicklinks', N'Module definitions', N'/admin/moduledefinitions', N'modules', 11),
        (N'portal.admin-quicklinks', N'Apps', N'/admin/apps', N'modules', 12),
        (N'portal.admin-quicklinks', N'Workers', N'/admin/workers', N'operations', 13),
        (N'portal.admin-quicklinks', N'Maintenance', N'/admin/maintenance', N'operations', 14),
        (N'portal.admin-quicklinks', N'Artifacts', N'/admin/artifacts', N'modules', 15),
        (N'portal.admin-quicklinks', N'Portal entries', N'/admin/portalentries', N'portal', 16),
        (N'portal.admin-quicklinks', N'Banners', N'/admin/banners', N'portal', 17),
        (N'portal.admin-quicklinks', N'Config settings', N'/admin/configsettings', N'portal', 18),
        (N'portal.admin-quicklinks', N'User log', N'/admin/activitylog', N'operations', 19);
END
GO

-------------------------------------------------------------------------------
-- Upgrade: add the Configuration overlays quick link to installations that
-- already have the admin quick links box. Guarded on box_key + href (url) so
-- the step is idempotent: it adds the one missing link without duplicating or
-- reordering links an operator has customized in the editor.
-------------------------------------------------------------------------------
IF OBJECT_ID(N'omp.link_box_items', N'U') IS NOT NULL
   AND NOT EXISTS
   (
       SELECT 1
       FROM omp.link_box_items
       WHERE box_key = N'portal.admin-quicklinks'
         AND url = N'/admin/configoverlays'
   )
BEGIN
    INSERT INTO omp.link_box_items(box_key, label, url, group_key, sort_order)
    SELECT N'portal.admin-quicklinks', N'Configuration overlays', N'/admin/configoverlays', N'topology',
           ISNULL((SELECT MAX(sort_order) + 1 FROM omp.link_box_items WHERE box_key = N'portal.admin-quicklinks'), 0);
END
GO
