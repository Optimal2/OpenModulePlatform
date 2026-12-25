# HostAgent Installation Automation

This document describes the current desired-topology model that HostAgent
materializes into concrete runtime rows and deployed files.

Artifact versioning and stable identity rules are defined in
`docs/VERSIONING_AND_IDENTITIES.md`.

## Current Model

The current Portal workflow uses one default installation profile. The database
table is still named `omp.InstanceTemplates` and the schema can store several
profiles, but the product currently treats one OMP database/runtime set as one
OMP installation.

System > Installation is the admin-facing source of truth for:

- desired hosts
- desired module instances
- desired app rows
- desired artifact versions
- host placement, route, path, and runtime policy

`omp.HostTemplates` remains in the schema, but Portal presents those rows as
host roles. They are not a separate visible host-template workflow.

Desired app placement supports three modes:

- a specific host in the installation
- a host role, such as `IISHost` or `ServiceHost`
- host-neutral placement for web apps that intentionally share one
  load-balanced public identity

Host-role placement stays one logical desired app row. HostAgent, service-app
deployment, and WorkerManager expand that row at runtime by checking whether
the current host has the selected active host role assignment.

## Materialization Flow

1. SQL setup, module definition imports, or module packages register modules,
   apps, artifacts, and the installation profile rows.
2. A Portal admin changes desired hosts, module instances, or app versions from
   System > Installation.
3. HostAgent reads the desired topology for its configured host key.
4. HostAgent materializes enabled desired rows into concrete `omp.Hosts`,
   `omp.ModuleInstances`, and `omp.AppInstances`.
5. HostAgent provisions desired artifacts into the local artifact cache.
6. Package-type handlers install or update IIS applications, Windows services,
   worker hosts, and worker plugins.

Disabling a desired row propagates: the materialization procedure turns off the
matching concrete `omp.ModuleInstances`/`omp.AppInstances` rows when the
installation profile, a desired module instance, or a desired app row is
disabled. The match follows the same key chain the Portal uses to recognize
template-managed rows, so hand-created runtime rows whose keys do not exist in
the installation profile are never touched. Re-enabling a desired row re-enables
the concrete rows on the next materialization run.

Deleting a desired app row, or changing its key or the key of its desired module
instance, also turns off the concrete `omp.AppInstances` row on the next run. The
row is not deleted. It is then a hand-managed row that an operator can enable
again. This works through the desired app row recorded in
`SourceTemplateAppInstanceId`. Module instances have no such record: a concrete
module instance stays enabled when its desired row is deleted.

## Implemented Baseline

HostAgent runs a reconciliation cycle that can:

- materialize installation topology for its configured host
- provision artifact content from the central artifact store
- deploy `web-app` artifacts to IIS runtime folders
- deploy `service-app` artifacts as Windows services
- deploy worker manager, worker process host, and worker plugin artifacts
- repair artifact-owned configuration files after deployment
- record outcomes in `omp.HostAppDeploymentStates`

Host-neutral web apps are used for apps that sit behind one load-balanced public
identity. Runtime apps and web apps without that load-balanced identity should
target either a specific host or a host role. For example, all IIS applications
can target an `IISHost` role while service apps and workers target a
`ServiceHost` role.

## Remaining Steps

1. Improve Portal drift/status views so operators can see desired versus
   observed artifact, IIS, service, and worker state in one place.
2. Add friendlier Portal controls for HostAgent self-upgrade rollout policy.
3. Revisit multiple installation profiles only when there is a concrete need to
   run several independent OMP installations in one database/runtime set.

## Script Boundary

Once a host is bootstrapped, regular artifact version changes should flow
through OMP metadata and HostAgent instead of repeated package installer runs.
Installer packages still have a role for first install, database bootstrap,
HostAgent installation or repair, IIS site creation, service account
configuration, ACLs, and disaster recovery.

## Design Boundary

Installation topology describes desired metadata and placement. HostAgent is the
host-local executor. It must not contain customer-specific module rules; module
definitions and artifact packages must keep registering neutral data that
HostAgent can consume generically.
