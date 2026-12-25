# ADR 0005: Artifact ownership enforced by a database principal

## Status

Proposed (2026-09-02). **Decision support only — the permission change is
operator-gated and is intentionally not implemented here.**

## Context

Commit `c3558c36` ("Guard module SQL artifact ownership") added a text-based
guard, mirrored in three places
(`OpenModulePlatform.Installation/InstallationEngine.Sql.cs`,
`OpenModulePlatform.HostAgent.Runtime/Services/OmpHostArtifactRepository.cs`,
`OpenModulePlatform.Portal/Services/OmpAdminRepository.Editor.cs`), that blocks
module-definition SQL from writing `omp.Artifacts` and the artifact pointer
columns `omp.AppInstances.ArtifactId` and
`omp.InstanceTemplateAppInstances.DesiredArtifactId`.

(The third mirror originally lived in `OpenModulePlatform.Bootstrapper/Program.cs` as added by `c3558c36`; the first-install-chain extraction moved it to `InstallationEngine.Sql.cs`, leaving only a delegating `ValidateSafeModuleDefinitionSql` wrapper in `Program.cs`.)

An independent review (2026-09-01) ran a probe harness against the compiled
validators and found multiple independent bypasses. The 2026-09-02 hardening
round closed the regex-reachable ones (OUTPUT INTO, positional INSERT, compound
assignment, CTE writes, truncated assignment scans, DELETE, and the
`GO n`/DELETE-FK mirror divergence). Three families remain open: two **by
design**, because no text-based scanner can close them, and a third by operator
choice rather than by impossibility:

1. **Dynamic SQL.** `EXEC(N'INSERT INTO omp.Artifacts ...')` is invisible to
   the regex guard because string literals are blanked before scanning. Blocking
   `EXEC` is not an option: the platform's own scripts use
   `EXEC('CREATE SCHEMA [omp]');` as an idiom
   (`sql/1-setup-openmoduleplatform.sql`, the `omp` schema bootstrap).

   Note that this applies to the regex guard for `omp.Artifacts` and the
   pointer columns only. The second guard, the ScriptDom rule
   `OMP-MODULE-SQL-CONFIG-OWNERSHIP` for the three configuration tables
   (`omp.ArtifactConfigurationFiles`, `omp.ConfigOverlayDocuments`,
   `omp.ConfigOverlayConfigurationFiles`; `shared/ModuleDefinitionSqlOwnership.cs`,
   source-linked into the same three executors), does follow dynamic SQL:
   `EXEC(...)` and `sp_executesql` payloads that are constant (string literals,
   concatenations of them, and single-assignment variables) are parsed
   recursively, and a payload that cannot be resolved to a constant is
   rejected outright ("dynamic SQL payload cannot be resolved"). The dynamic
   SQL hole therefore exists for the artifact surface but not for the
   configuration-table surface.
2. **The stored-module-body exemption.** Batches that start with
   `CREATE/ALTER PROCEDURE|TRIGGER|FUNCTION` are excluded from the ownership
   scan because the platform's own `omp.MaterializeInstanceTemplate`
   legitimately writes the pointer columns. Any module can therefore hide a
   write inside a procedure body — including an `ALTER PROCEDURE` that
   overwrites the platform procedure itself.
3. **Row DELETEs against the pointer tables.** The pointer path
   (`ContainsModuleDefinitionColumnWrite`) fires on a SET assignment, and a
   `DELETE` has none — so a CTE delete such as
   `;WITH c AS (SELECT InstanceTemplateAppInstanceId, DesiredArtifactId FROM
   omp.InstanceTemplateAppInstances) DELETE c WHERE 1 = 1;` still passes. Note
   the distinction from the hardening list above: CTE *writes* were closed;
   this is a CTE *delete*. It was left open deliberately, not missed —
   extending the guard to row deletes would also block module SQL that legitimately
   deletes its own `omp.AppInstances` rows, and that cost is borne by the customer.
   Recorded as an open operator question in `campaign-notes.md`,
   "spokartefaktspaerren — en ÖPPEN FRÅGA som medvetet inte stängdes (2026-09-02)".

Smaller residual holes exist for the same reason (writes through views,
synonyms, or inline table-valued functions; `UPDATE`-with-JOIN shapes whose
`FROM` starts on another table; `ALTER TABLE ... SWITCH`). A regular-expression
guard cannot see through indirection; only the database engine can.

All three families are closed by the same move: a principal that cannot write
the surface at all. That is the argument for this ADR over another regex round.

## Problem

As long as the text guard is treated as the security boundary, it promises a
protection it cannot keep. The boundary has to move to a layer where bypassing
it requires defeating the database engine's permission checks, not a regex.

## Proposal

Run module-definition SQL under a database principal that **lacks write
permission** on the owned surface:

- `INSERT`, `UPDATE`, `DELETE` on `omp.Artifacts`
- `UPDATE` on `omp.AppInstances.ArtifactId`
- `UPDATE` on `omp.InstanceTemplateAppInstances.DesiredArtifactId`

Concretely (column-level `DENY` on the pointer columns, table-level `DENY` on
`omp.Artifacts`, applied to a dedicated role such as `omp_module_sql_executor`,
with Portal's repair path and any HostAgent-side module-SQL execution wrapped
in `EXECUTE AS` / `REVERT` around a user in that role).

The text guard stays, but its role changes: it becomes **early validation with
a friendly error message**, not the security mechanism. A module author gets
the clear "artifact registration is owned by the artifact import path" message
at import/validation time instead of an engine permission error mid-script.

### The auto-apply exemption must be a GRANT, not a text exemption

The platform's own writes are:

- the artifact import path (registers rows in `omp.Artifacts`), and
- artifact auto-apply
  (`ApplyImportedArtifactToMatchingApplicationsAsync`, which sets
  `DesiredArtifactId`), plus the materialization procedure
  `omp.MaterializeInstanceTemplate`.

These must keep working when module SQL runs under the restricted principal:

- **Import and auto-apply run in C# under the HostAgent/Portal identities**,
  not inside module SQL, so they are unaffected as long as those identities
  hold explicit `GRANT`s. The exemption is expressed as permissions on the
  platform identities — never as a text carve-out in the guard.
- **`omp.MaterializeInstanceTemplate` is invoked by HostAgent, not by module
  SQL.** `OmpHostArtifactRepository.MaterializeTemplatesForHostAsync` executes
  it under the HostAgent identity, so the restricted principal needs no
  `EXECUTE` permission on it. Module SQL touches the procedure only in the core
  setup script, which creates and alters it. Keep procedure and tables under
  one owner (both `dbo` today) so that ownership chaining works for a caller
  without table permissions, and do not add dynamic SQL inside the procedure
  (dynamic SQL breaks ownership chaining).

## What this breaks / costs

- **Setup and upgrade SQL must grant the new role correctly.** Existing
  databases need an upgrade script; fresh installs need the role, user, and
  `DENY`/`GRANT` statements in `sql/1-setup-openmoduleplatform.sql`.
- **Portal repair currently runs as the Portal identity**, which today can do
  anything its login allows. Wrapping repair execution in `EXECUTE AS` changes
  which engine permissions apply to module scripts (for example cross-schema
  writes to the module's own schema must be granted to the role, not to the
  Portal login). Every shipped module script must be re-verified under the
  restricted principal before rollout.
- **Ownership chaining is subtle.** A future refactor that moves
  `omp.MaterializeInstanceTemplate` to a differently-owned schema, or
  introduces dynamic SQL inside it, breaks the chain for any caller without
  table permissions. This needs a regression test at the database level, not
  just a code comment.
- **Bootstrapper setup runs as a high-privilege principal** (it creates the
  database). Only the module-definition import/apply path should switch to the
  restricted principal; setup scripts are platform-owned and stay unrestricted.
- **Operational gate.** Changing permissions on customer databases is a
  managed change (customer change windows, rollback plan). That is why this
  ADR ships as decision support only.

## Alternatives considered

- **Keep hardening the regex guard.** Rejected for the open families: dynamic
  SQL and procedure bodies cannot be analyzed without a full T-SQL parser, and
  even a parser cannot resolve synonyms/views without catalog access.
- **Extend the existing ScriptDom rule to the artifact surface** and analyze
  batches including procedure bodies. All three executors already use ScriptDom
  for the configuration tables (`shared/ModuleDefinitionSqlOwnership.cs`), so
  this adds no new dependency. Raises the bar significantly but still cannot
  resolve dynamic SQL built at runtime, or synonyms and views without catalog
  access. A reasonable intermediate step; not a boundary.
- **Do nothing beyond the 2026-09 hardening.** Leaves the three known families
  documented but open. Acceptable only if the guard is explicitly framed as
  early validation, which is what the hardening round does.

## Decision

TBD — pending owner decision and customer change window (operator-gated, B2).
Until then the text guard is documented as early validation, not a security
boundary; see `docs/MODULE_DEFINITIONS.md`, "Module SQL safety guard".
