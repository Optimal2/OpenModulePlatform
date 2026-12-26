# Dependency injection conventions for OMP+ODV

> **Line anchors (note added 2026-09-21).** The `file.cs:NN` references in
> this document were measured when the audit was written and many have
> drifted since. Resolve every reference by the **symbol or file name**, not by
> the line number; the same note applies in `configuration.md`.

This document records a point-in-time audit from 2026-07-16. Its per-repository
maps are dated evidence; the conventions are the living guidance. Current source
and project files are authoritative for hosts and registrations added later.

The audit covers the dependency-injection (DI) patterns found in the
eight OMP+ODV .NET repositories (source code only; `bin/`, `obj/`,
`artifacts/`, `node_modules/`, `dist/` and other build output were excluded
from the audit). It is the DI counterpart to `configuration.md`,
`logging.md` and `unit-testing.md`; options-binding details cross-reference
`configuration.md`, whose options-validation rows were re-measured on
2026-08-27; where the two disagree, current source is authoritative.

Audited repositories (all under the local workspace root, all .NET 10):

- OpenModulePlatform, Contoso, Fabrikam, Northwind,
  AdventureWorks, Tailwind, Globex, ODVGateway

No repository uses a `Startup.cs`; every host uses top-level-statements
minimal hosting. No repository uses `TryAdd*` for application services, and
none uses a third-party DI container.

## 1. Per-repo DI map

### OpenModulePlatform (.NET 10, platform repo)

Two host families: ASP.NET Core Razor Pages apps composed through a shared
registration hub, and Generic-Host Windows Services/workers with inline
registrations.

**Web — shared hub (`OpenModulePlatform.Web.Shared`):**

- **Registration location:** nearly all shared registrations live in one
  extension file, `OpenModulePlatform.Web.Shared/Extensions/OmpWebHostingExtensions.cs`:
  `AddOmpWebDefaults<TAppResource>` (`:54-191`, main block),
  `AddOmpPushEventDispatcher` (`:193-209`), `AddOmpCookieAuthentication`
  (`:211-217`, delegating to private `ConfigureOmpAuthentication`
  `:849-906`), `UseOmpWebDefaults` (`:219`), `UseOmpSecurityHeaders`
  (`:737`). NLog wiring in `AddOmpWebLogging`
  (`OpenModulePlatform.Web.Shared/Extensions/OmpWebLoggingExtensions.cs:12`).
- **Lifetimes:** scoped for per-request data/services
  (`OmpConfigurationService`, `OmpBrandingService`, `RbacService`,
  `NotificationService`, `MessageService`, `BannerService`,
  `PortalTopBarService` — `OmpWebHostingExtensions.cs:182-188`); singleton
  for stateless infrastructure (`SqlConnectionFactory` `:170`,
  `IPushEventPublisher` factory `:173-178`, notification publishers
  `:179-181`, `IValidateOptions<WebAppOptions>` `:61`); the only transient
  is `IClaimsTransformation` (`:168`). No captive dependencies: singletons
  depend only on config, logging and other singletons.
- **Module/plugin pattern:** compile-time composition via project reference
  to Web.Shared; the contract is `AddOmpWebDefaults<TAppResource>` +
  `UseOmpWebDefaults`, enforced by Roslyn analyzer OMPWEB001/002
  (`OpenModulePlatform.Web.Shared.Analyzers/OmpWebDefaultsAnalyzer.cs:13`).
  `scripts/omp/validate-webshared-contracts.ps1` also runs in the local gate and
  CI, fails on invalid shared project paths or consumer declarations, and
  reports Razor, startup and topbar findings as informational warnings.
- **Hosted services:** exactly one — `PushEventDispatcherHostedService :
  BackgroundService` (`OpenModulePlatform.Web.Shared/Notifications/PushEventDispatcherHostedService.cs:11`),
  registered conditionally at `OmpWebHostingExtensions.cs:205` behind
  `PushEvents:Dispatcher:Enabled` (`:202`).
- **Options:** `WebAppOptions` and `OmpAuthOptions` are fully validated —
  `AddOptions<WebAppOptions>().Bind(...).ValidateOnStart()` (`:63-65`) with
  `IValidateOptions<WebAppOptions>` (`:61`, implementation
  `OpenModulePlatform.Web.Shared/Options/WebAppOptionsValidator.cs:9`), and
  `AddOptions<OmpAuthOptions>().Bind(...).ValidateOnStart()` (`:860-862`)
  with `IValidateOptions<OmpAuthOptions>` (`:858`, implementation
  `OpenModulePlatform.Web.Shared/Options/OmpAuthOptionsValidator.cs:11`;
  OIDC rules apply only when `OmpAuth:Oidc:Enabled`). Unvalidated:
  `PushEventProducerOptions` (`Configure<>` `:171`),
  `PushEventDispatcherOptions` (`Configure<>` `:195`) — deliberately, since
  the dispatcher clamps out-of-range values via `Effective*` properties.
  `IOptionsMonitor<T>` is used where reload matters
  (`MigratingTopBarNotificationStatePublisher.cs:14`,
  `PushEventDispatcherHostedService.cs:23`).
- **HTTP clients:** none in web projects.

**Web — hosts:**

- `OpenModulePlatform.Portal/Program.cs:24-70` —
  `AddOmpWebDefaults<PortalResource>("Portal")` (`:24`),
  `AddOmpPushEventDispatcher()` (`:25`, the only host that enables the
  dispatcher), then ~20 inline registrations: scoped repositories/services
  (`:27-48`) plus singletons `LocalPasswordHasher` (`:28`) and
  `PortalDeploymentLockService` (`:46`);
  `AddOptions<ArtifactUploadOptions>().Bind(...).ValidateOnStart()` (`:52-54`,
  no rules — empty roots and a non-positive `MaxUploadBytes` are valid by
  design). No Portal-specific extension method — all registrations inline.
- `OpenModulePlatform.Web.ContentWebAppModule/Program.cs:10-26` —
  `AddOmpWebDefaults<ContentWebAppModuleResource>("Portal")` (`:10`),
  `AddOptions<ContentWebAppModuleOptions>().Bind(...).Validate(...).ValidateOnStart()`
  (`:11-15`, requires a non-empty `AppInstanceId`), six scoped services
  (`:21-26`).
- `OpenModulePlatform.Web.iFrameWebAppModule/Program.cs:7-8` —
  `AddOmpWebDefaults<IFrameWebAppModuleResource>("Portal")` (`:7`), one
  scoped repository (`:8`).
- `OpenModulePlatform.Auth/Program.cs:22-67` — **deliberate exception:**
  does not call `AddOmpWebDefaults`; manually composes a subset
  (`AddOmpWebLogging` `:22`, localization `:23-25`, `AddHttpContextAccessor`
  `:26`, `AddMemoryCache` `:27`) plus own services (singletons `:28,32-35`,
  scoped `:29-31,36-37`), then `AddOmpCookieAuthentication` (`:38`) and
  `AddOmpOidcAuthentication` (`:39`, extension declared at
  `OpenModulePlatform.Auth/Services/OmpOidcAuthenticationExtensions.cs:13`,
  which also registers an instance-singleton `IStartupFilter` `:32-33`).
  `ValidateOnStart` coverage comes from `AddOmpCookieAuthentication` →
  `ConfigureOmpAuthentication` (`OmpAuthOptions`).

**Services, workers and libraries:**

- `OpenModulePlatform.WorkerManager.WindowsService/Program.cs:12-38` —
  `Host.CreateDefaultBuilder` + `UseWindowsService` (`:13-16`),
  registrations inline in `ConfigureServices` (`:23-36`): all singleton
  (`:29-34`) plus `AddHostedService<WorkerManagerHostedService>` (`:35`,
  implementation `Services/WorkerManagerHostedService.cs:19`).
  `AddOptions<WorkerManagerSettings>().Bind(...).ValidateOnStart()`
  (`:26-28`) with singleton `IValidateOptions<WorkerManagerSettings>`
  (`:25`, implementation `Models/WorkerManagerSettingsValidator.cs:11`,
  which adapts the retained `WorkerManagerSettings.Validate()` rules);
  consumed as `IOptionsMonitor<WorkerManagerSettings>`.
- `OpenModulePlatform.WorkerProcessHost/Program.cs:12-29` — console child
  host (no `UseWindowsService`): singletons `WorkerModuleLoader` (`:24`),
  `WorkerRuntimeContextFactory` (`:25`),
  `AddHostedService<WorkerProcessHostedService>` (`:26`).
  `AddOptions<WorkerProcessSettings>().Bind(...).ValidateOnStart()`
  (`:21-23`) with singleton `IValidateOptions<WorkerProcessSettings>`
  (`:20`, implementation `Models/WorkerProcessSettingsValidator.cs:13`,
  which adapts the retained `WorkerProcessSettings.Validate()` rules —
  including the deliberate WorkerInstanceId/ShutdownEventName
  normalizations applied to the cached instance); consumed as `IOptions<T>`
  (not monitor — `Services/WorkerProcessHostedService.cs:31`). This is the
  **worker plugin mechanism**: `Plugins/WorkerModuleLoader.cs:12` loads
  plugin assemblies into a collectible `AssemblyLoadContext` and finds
  `IWorkerModuleFactory` implementations; the hosted service creates a DI
  scope per plugin activation (`Services/WorkerProcessHostedService.cs:98-100`)
  and hands `scope.ServiceProvider` to the factory (contract
  `OpenModulePlatform.Worker.Abstractions/Contracts/IWorkerModuleFactory.cs:7`).
- `OpenModulePlatform.HostAgent.WindowsService/Program.cs:21-71` — the
  largest service registration block (`:34-71`): all singleton, using a
  **concrete-first + interface-forwarding** idiom so both resolve the same
  instance (`SqlConnectionFactory`/`ISqlConnectionFactory` `:41-42`,
  `OmpHostArtifactRepository`/`IOmpHostArtifactRepository` `:43-44`),
  `TimeProvider.System` (`:63`), three hosted services
  (`HostAgentHostedService` `:65`, `MaintenanceScanScheduler` `:66` —
  defined in `OpenModulePlatform.HostAgent.Runtime/Services/MaintenanceScanScheduler.cs:12` —
  and Windows-only `HostAgentRpcHostedService` `:67-70`).
  `AddOptions<HostAgentSettings>().Bind(...).ValidateOnStart()` (`:37-39`)
  with singleton `IValidateOptions<HostAgentSettings>` (`:36`,
  implementation
  `OpenModulePlatform.HostAgent.Runtime/Models/HostAgentSettingsValidator.cs:11`,
  which adapts the retained `HostAgentSettings.Validate()` rules);
  `IOptionsMonitor<HostAgentSettings>` everywhere. The `--run-once`
  console path never calls `IHost.StartAsync`, so it runs the registered
  `IStartupValidator` validators explicitly before executing (`:76-83`).
  Contains the repo's only `AddHttpClient`
  calls: named clients `"PortalHealth"` (`:52`) and
  `"PortalHealthAllowInvalidTls"` with a custom handler (`:53-57`), consumed
  via `IHttpClientFactory` in
  `OpenModulePlatform.HostAgent.Runtime/Services/WebAppHealthMonitor.cs:15,202-204`.
- `OpenModulePlatform.Bootstrapper` — **no DI at all**: static `Program`
  partials (`Program.cs:17`), plain library usage with manual
  `settings.Validate()` (`Program.cs:4462,4474`).
- `OpenModulePlatform.Artifacts`, `OpenModulePlatform.Worker.Abstractions`,
  `OpenModulePlatform.EventPublisher.Abstractions` — pure libraries, no DI
  registrations. `OpenModulePlatform.EventPublisher.Sql` is DI-friendly by
  constructor (`SqlPushEventPublisher.cs:14-20`) but registered only by
  Web.Shared (`OmpWebHostingExtensions.cs:173-178`).
- `examples/` — four example web modules all follow the module shape:
  `AddOmpWebDefaults<TResource>("Portal")` + `Configure<OpenDocViewerExampleOptions>`
  + one scoped admin repository (e.g.
  `examples/WebAppModule/WebApp/Program.cs:11-14`,
  `examples/ServiceAppModule/WebApp/Program.cs:10-14`);
  `examples/ServiceAppModule/ServiceApp/Program.cs:9-31` mirrors the
  WorkerManager shape (all singleton + `AddHostedService` + `UseWindowsService`);
  `examples/WorkerAppModule/WorkerApp/ExampleWorkerAppModuleFactory.cs:13`
  is the reference `IWorkerModuleFactory` plugin implementation.

### Contoso (.NET 10, private OMP module)

- **Registration location:** single host `Contoso.Web/Program.cs`
  (22 lines): `AddOmpWebDefaults<ContosoResource>("WebApp")` (`:8`),
  the `OpenDocViewerOptions` options chain (`:9-15`), and one module
  extension `AddContosoServices(this IServiceCollection, IConfiguration)`
  (`:16`; implementation
  `Contoso.Runtime/DependencyInjection/ContosoServiceCollectionExtensions.cs:9`)
  registering three singletons (`ContosoConnectionFactory`,
  `ContosoRepository`, `ConfigSchemaValidator`).
- **Lifetimes:** all singleton, no scoped/transient. Safe because the
  repository is stateless with per-call connections
  (`Contoso.Runtime/Services/ContosoRepository.cs:16-19`); singleton
  is a deliberate decision per §3.2 (see §4) — the worker plugin constructs
  the repository manually (`ContosoWorkerFactory.cs:20-21`) and
  channel-type factories resolve it scope-free
  (`FileDropChannelTypeFactory.cs:237`), so scoped would break those paths.
  The former name collision with the OMP shared `SqlConnectionFactory` is
  resolved by the rename to `ContosoConnectionFactory`
  (`Contoso.Runtime/Services/ContosoConnectionFactory.cs:6`), still
  reading `ConnectionStrings:OmpDb`.
- **Module/plugin pattern:** web side uses only the OMP shared defaults.
  Worker side is an OMP plugin: `ContosoWorkerFactory :
  IWorkerModuleFactory` (`Contoso.Worker/ContosoWorkerFactory.cs:11`)
  manually news up the whole object graph (`:15-38`) — the host owns the
  container. A second plugin level loads channel types from DB-driven
  metadata through a custom `AssemblyLoadContext`
  (`Contoso.Runtime/Services/ChannelTypeLoader.cs:17-63`), with
  factories receiving `IServiceProvider`
  (`Contoso.Abstractions/Contracts/IContosoChannelTypeFactory.cs:16`).
- **Hosted services:** none (background work runs as the OMP worker plugin).
- **Options:** `WebAppOptions` validated via OMP defaults;
  `OpenDocViewerOptions` now uses
  `AddOptions<T>().Bind(...).Validate(...).ValidateOnStart()` with a minimal
  non-empty `BaseUrl` rule (`Contoso.Web/Program.cs:9-15`);
  `HostAgentRpcOptions` still bypasses the options pattern (manual section
  binding in `ContosoWorkerFactory.cs:40-58`, rules in
  `Contoso.Runtime/Models/HostAgentRpcOptions.cs:27-33`) but
  `Validate()` is now invoked at worker startup
  (`ContosoWorkerFactory.cs:55`).
- **HTTP clients:** none (outbound RPC is named-pipe based,
  `Contoso.Runtime/Services/HostAgentRpcClient.cs:15`).

### Fabrikam (.NET 10, OMP module)

- **Registration location:** inline per host, plus one shared options
  extension. Web: `Fabrikam.Web/Program.cs:5-10`
  (`AddOmpWebDefaults<FabrikamResource>("WebApp")` `:7`,
  `AddFabrikamOptions` `:8`, singletons `FabrikamConnectionFactory` `:9`
  and `FabrikamRepository` `:10`) plus a post-build startup seeder
  (`:18`). Service: `Fabrikam.Service/Program.cs:5-19` (all singleton
  `:8-13`, `AddHostedService<FabrikamWorker>` `:14`,
  `AddWindowsService("OMP.Fabrikam")` `:16-19`).
- **Lifetimes:** all singleton in both hosts. The Service host registers
  concrete + interface with forwarding factories (`:9`, `:11`); the Web
  host registers concretes only and pages inject the concrete
  `FabrikamRepository` (e.g. `Fabrikam.Web/Pages/Index.cshtml.cs:22`) —
  an intra-repo inconsistency. Interfaces exist primarily for test fakes
  (`Fabrikam.Tests/Fakes/`).
- **Module/plugin pattern:** `AddOmpWebDefaults` only; no runtime plugin
  loading (module packaging is declarative via
  `fabrikam.module-definition.json`).
- **Extension methods:** one, options-only, shared by both hosts:
  `AddFabrikamOptions` returning `OptionsBuilder<T>`
  (`Fabrikam.Runtime/FabrikamOptionsServiceCollectionExtensions.cs:9`).
  Naming convention: method `Add<Feature>Options`, file
  `<Feature>OptionsServiceCollectionExtensions.cs`, placed in the Runtime
  library.
- **Hosted services:** `FabrikamWorker : BackgroundService`
  (`Fabrikam.Service/FabrikamWorker.cs:7`), registered
  `Fabrikam.Service/Program.cs:14`.
- **Options:** exemplary — `AddOptions<FabrikamOptions>().Bind(...).ValidateOnStart()`
  with singleton `IValidateOptions<FabrikamOptions>`
  (`FabrikamOptionsServiceCollectionExtensions.cs:13-18`, validator
  `Fabrikam.Runtime/FabrikamOptionsValidator.cs:5`); consumed uniformly
  as `IOptions<T>`.
- **HTTP clients:** none. Tests bypass DI (`Options.Create`, e.g.
  `Fabrikam.Tests/FabrikamConnectionFactoryTests.cs:12`).

### Northwind (.NET 10, private OMP module)

- **Registration location:** inline in both hosts, with the same
  registration block **duplicated verbatim** between
  `Northwind.Web/Program.cs:12-15` and
  `Northwind.Service/Program.cs:12-14,21` — the clearest candidate for
  a shared extension. Web adds `AddOmpWebDefaults<NorthwindResource>("WebApp")`
  (`:10`) and `AddOmpPushEventDispatcher()` (`:11`); Service adds
  `AddHostedService<NorthwindWorker>` (`:26`) and
  `AddWindowsService("OMP.Northwind")` (`:28-31`).
- **Lifetimes:** all singleton, no scoped/transient anywhere — safe
  because every service is stateless by design (per-call connections,
  `Northwind.Runtime/NorthwindRepository.cs:23`). The connection
  factory is a pre-built instance registered with a fail-fast guard
  (`Northwind.Web/Program.cs:13-14`,
  `Northwind.Runtime/NorthwindConnectionFactory.cs:11-14`).
  Service registers concrete + interface forwarding (`Program.cs:21-24`);
  Web registers concretes only (same intra-repo split as Fabrikam).
- **Module/plugin pattern:** `AddOmpWebDefaults`/`UseOmpWebDefaults`
  (`Northwind.Web/Program.cs:10,19`); no runtime plugin loading
  (manifest-driven packaging, `omp-components.json:5-46`).
- **Extension methods:** one, options-only:
  `AddNorthwindOptions(this IServiceCollection, IConfiguration)`
  returning `OptionsBuilder<T>`
  (`Northwind.Runtime/NorthwindOptionsServiceCollectionExtensions.cs:9`)
  — same naming convention as Fabrikam.
- **Hosted services:** `NorthwindWorker : BackgroundService`
  (`Northwind.Service/NorthwindWorker.cs:7`), registered
  `Northwind.Service/Program.cs:26`.
- **Options:** `AddOptions<NorthwindOptions>().Bind(...).ValidateOnStart()`
  + singleton `IValidateOptions<NorthwindOptions>`
  (`NorthwindOptionsServiceCollectionExtensions.cs:13-18`, manual rule
  accumulation in `Northwind.Runtime/NorthwindOptionsValidator.cs:5-26`).
  Caveat: consumers snapshot `options.Value` in constructors (e.g.
  `Northwind.Service/NorthwindWorker.cs:20`), so
  `reloadOnChange: true` on the JSON overlays never propagates; no
  `IOptionsMonitor<T>` anywhere.
- **HTTP clients:** none. Tests bypass DI with `Options.Create`.

### AdventureWorks (.NET 10, single web app, OMP module)

- **Registration location:** single composition root
  `RazorPages/Program.cs`: `AddOmpWebDefaults<AdventureWorksResource>("Portal")`
  (`:11`), conditional CORS (`:25-35`), `AddControllers` (`:37`), options
  + services (`:39-54`). No `IServiceCollection` extensions in the repo;
  one `WebApplication` extension for endpoints
  (`MapAdventureWorksRuntimeEndpoints`,
  `RazorPages/Infrastructure/AdventureWorksEndpointMapping.cs:11`, called
  at `Program.cs:82`).
- **Lifetimes:** the OMP-web-style mix — scoped data services
  (`AdventureWorksDataStore` `:44`, six `IAdventureWorks*`/
  `IDatabaseMigrationService` interface registrations `:46-51`) and
  singleton infrastructure (`AdventureWorksSchemaCache` `:45`,
  `AdventureWorksPathMapper` `:52`, `IOpenDocViewerBundleBuilder` `:53`,
  `FileExtensionContentTypeProvider` `:54`). Textbook scope bridging:
  singleton `AdventureWorksSchemaCache` injects `IServiceProvider` and
  creates a scope per cache refresh
  (`Services/AdventureWorksSchemaCache.cs:53-54`) — no captive
  dependency. Minor redundancy: `AddMemoryCache()` is called both by
  `AddOmpWebDefaults` and at `Program.cs:38`.
- **Module/plugin pattern:** `AddOmpWebDefaults`/`UseOmpWebDefaults`
  (`Program.cs:11,75`); no runtime plugin loading.
- **Hosted services:** none; the startup DB migration is imperative code
  with a manual scope before `app.Run()` (`Program.cs:58-73`), gated by
  `RunMigrationsOnStartup`.
- **Options:** fully validated — singleton
  `IValidateOptions<AdventureWorksOptions>` (`Program.cs:39`,
  implementation `Services/AdventureWorksOptionsValidator.cs:11-44`)
  plus `AddOptions<AdventureWorksOptions>().Bind(...).ValidateOnStart()`
  (`Program.cs:40-43`). Mixed consumption by design:
  `IOptionsMonitor<AdventureWorksOptions>` in the singleton
  `AdventureWorksPathMapper` (`Services/AdventureWorksPathMapper.cs:8-13`),
  `IOptions<T>` elsewhere. (Note: `configuration.md` predates this
  validation; it is present now.)
- **HTTP clients:** none.

### Tailwind (.NET 10, single web app, OMP module)

- **Registration location:** single file
  `src/Tailwind.Web/Program.cs`:
  `AddOmpWebDefaults<TailwindResource>("Portal")` (`:33`), options
  (`:36-40`, `:51-57`) and eight service registrations (`:42-60`) inline;
  `UseOmpWebDefaults` at `:177`. No extension methods declared in the
  repo.
- **Lifetimes:** consistently interface-based and layered (Pages →
  Application services → Infrastructure repositories →
  `IDbConnectionFactory`): scoped for the data-access layer
  (`IDbConnectionFactory` `:43`, Dapper repositories `:45-46`, application
  services `:48-49,60`); singleton for stateful/cross-request state
  (`IPrinterDatabaseCatalog` `:42`, `IZebraConfigStore` `:59` — the latter
  holds a process-wide `SemaphoreSlim` and is `IDisposable`,
  `Infrastructure/Zebra/JsonZebraConfigStore.cs:15-33`). No captive
  dependencies; singletons take only options and logging.
- **Module/plugin pattern:** `AddOmpWebDefaults` only; no plugin loading
  (packaged via `omp-components.json:5-25`,
  `tailwind.module-definition.json`).
- **Hosted services:** none.
- **Options:** both module options use the full chain
  `AddOptions<T>().Bind(...).Validate(...).ValidateOnStart()` with
  delegate rules and `SectionName` consts
  (`Program.cs:36-40` `PrinterDatabaseCatalogOptions`,
  `Domain/Configuration/PrinterDatabaseCatalogOptions.cs:5`;
  `Program.cs:51-57` `ZebraConfigOptions`,
  `Domain/Zebra/ZebraConfigOptions.cs:5`). Only plain `IOptions<T>`
  consumption. One non-DI read for startup logging
  (`Program.cs:75`).
- **HTTP clients:** none. Tests use `WebApplicationFactory` with a scoped
  fake override (`tests/Tailwind.Web.Tests/ApiAnonymityTests.cs:36-39`).

### Globex (.NET 10, OMP module)

- **Registration location:** the only consumer repo with a **module-level
  registration extension**: `AddGlobexApplication(this IServiceCollection,
  IConfiguration)`
  (`Globex.Application/DependencyInjection/GlobexApplicationServiceCollectionExtensions.cs:10-57`,
  private service block `:59-75`), called by both hosts —
  `Globex.Web/Program.cs:28` (after `AddOmpWebDefaults<GlobexResource>("Portal")`
  `:13`) and `Globex.Backend/Program.cs` (`Host.CreateDefaultBuilder` +
  `UseWindowsService` + `UseNLog`, `ConfigureServices` `:9-24`). Web adds
  two scoped services (`GlobexDataService` `:45`,
  `GlobexUserNameResolver` `:46`).
- **Lifetimes:** twelve singletons in the extension (`:61-72`) — safe
  because repositories are stateless with per-call connections
  (`Globex.Application/Services/SqlConnectionFactory.cs:35-40`) — plus
  the two scoped web services (a deliberate per-request choice; both
  depend only on singletons). No captive dependencies.
- **Module/plugin pattern:** `AddOmpWebDefaults`/`UseOmpWebDefaults`
  (`Globex.Web/Program.cs:13,56`) + the module extension; no runtime
  plugin loading.
- **Extension methods:** exactly one — convention: file
  `{X}ServiceCollectionExtensions.cs` in a `DependencyInjection/` folder,
  method `Add{Product}Application`, returns `IServiceCollection`.
- **Hosted services:** `WorkOrderBackgroundService : BackgroundService`
  (`Globex.Backend/Services/WorkOrderBackgroundService.cs:11`),
  registered `Globex.Backend/Program.cs:23`.
- **Options:** `SqlServerOptions`, `WorkOrderOptions` and
  `OmpDatabaseOptions` all use
  `AddOptions<T>().Bind(...).Validate(...).ValidateOnStart()`
  (`GlobexApplicationServiceCollectionExtensions.cs:14-54` — note
  `OmpDatabaseOptions` binds via a `Configure` lambda reading
  `GetConnectionString("OmpDb")` `:47-50` instead of a section);
  the external links options class validated in `Globex.Web/Program.cs:29-44`.
  **Divergence:** `BackendOptions` is `Configure<T>` only, unvalidated,
  and appears dead — no `IOptions<BackendOptions>` consumer exists
  (`Globex.Backend/Program.cs:21`,
  `Globex.Backend/Options/BackendOptions.cs:3`). (Note:
  `configuration.md` predates the validation chains; they are present
  now.)
- **HTTP clients:** none. One deliberate service-locator exception:
  `HttpContext.RequestServices.GetRequiredService<GlobexUserNameResolver>()`
  in the page-model base (`Globex.Web/Pages/GlobexPageModel.cs:36-39`).

### ODVGateway (.NET 10 minimal API, OMP module by packaging only, no database)

- **Registration location:** fully inline in one top-level
  `src/ODVGateway/Program.cs` (1355 lines): options materialized pre-build
  for validation (`:34-38`), all registrations at `:40-51`, framework
  options at `:53-65`. No extension methods, no `Startup.cs`, **no OMP
  project/package reference** — the only audited app that does not call
  `AddOmpWebDefaults`.
- **Lifetimes:** nine singletons (`:42-50`), nothing else — coherent for
  a scoped-resource-free app (stateful session store and
  `SemaphoreSlim` limiter must be singletons). No captive dependencies.
- **Module/plugin pattern:** none in DI; OMP packaging is declarative
  (`odvgateway.module-definition.json`).
- **Hosted services:** none (session TTL expiry is lazy, inside
  `Services/GatewaySessionStore.cs`).
- **Options:** single root `ODVGatewayOptions` with nested types
  (`src/ODVGateway/Options/ODVGatewayOptions.cs:3`, `SectionName` const
  `:5`), registered via plain `Configure<ODVGatewayOptions>`
  (`Program.cs:40-41`) — **no `ValidateOnStart`/`IValidateOptions<T>`**;
  instead a manual pre-build validation throws on invalid trusted roots
  (`Program.cs:38`, implementation `:1226-1255`), while numeric limits are
  silently clamped at use sites (`:856-875`). Mixed consumption:
  `IOptionsMonitor<ODVGatewayOptions>` in six services (e.g.
  `Services/GatewaySessionStore.cs:31`) but `IOptions<ODVGatewayOptions>`
  in `Services/ContentTypeMapper.cs:10` — inconsistent.
- **HTTP clients:** one named client,
  `AddHttpClient("ODVGateway.RemoteInline")` (`Program.cs:51`) with **no
  configuration delegate** (no BaseAddress/timeout/handler); consumed via
  `IHttpClientFactory` in minimal-API handlers (`Program.cs:271,349`),
  per-request timeouts via linked `CancellationTokenSource`
  (`:723-724,1036-1037`).

## 2. Comparison table and divergences

| Repo | Registration location | Lifetimes | Extension methods | Hosted services | Options pattern | HTTP clients |
|---|---|---|---|---|---|---|
| OpenModulePlatform | Hub extension (`OmpWebHostingExtensions`) + inline per host | Scoped web services + singleton infra; services all-singleton; 1 transient (`IClaimsTransformation`) | `AddOmp*`/`UseOmp*` on `WebApplicationBuilder`/`IServiceCollection` in `Extensions/` | 9 `BackgroundService` (push dispatcher, performance telemetry, WorkerManager, WorkerProcess, HostAgent ×2, RuntimeDirectoryMonitor, MaintenanceScan, SystemLogRetention) | `ValidateOnStart` for web options and all three service settings (validators adapt the retained `Validate()` rules); `IOptionsMonitor` in long-lived services | Named clients in HostAgent only (`"PortalHealth"` ×2) |
| Contoso | Module extension (`AddContosoServices`) + thin `Program.cs` | All singleton (3) | `AddContosoServices` (`DependencyInjection/`) | None | OMP-validated `WebAppOptions`; `OpenDocViewerOptions` validated; worker manual binding + startup `Validate()` | None |
| Fabrikam | Inline per host + shared options extension | All singleton; concrete+interface forwarding in both hosts | `AddFabrikamOptions` (`*OptionsServiceCollectionExtensions.cs`) | 1 (`FabrikamWorker`) | `AddOptions+Bind+ValidateOnStart` + `IValidateOptions<T>` — exemplary | None |
| Northwind | Shared runtime extension (`AddNorthwindRuntime`) called from both hosts + inline per host | All singleton; concrete+interface forwarding in both hosts | `AddNorthwindRuntime`; `AddNorthwindOptions` (same convention as Fabrikam) | 1 (`NorthwindWorker`) | `AddOptions+Bind+ValidateOnStart` + `IValidateOptions<T>` | None |
| AdventureWorks | Inline `Program.cs` | Scoped data services + singleton infra (OMP-web mix) | None (endpoint-mapping ext only) | None (imperative startup migration) | `AddOptions+Bind+ValidateOnStart` + `IValidateOptions<T>`; deliberate `IOptions`/`IOptionsMonitor` split | None |
| Tailwind | Inline `Program.cs` | Interface-based; scoped data layer + singleton stores | None in repo | None | `AddOptions+Bind+Validate(...)+ValidateOnStart` (delegates) for both module options | None |
| Globex | **Module extension** `AddGlobexApplication` + small inline per host | 12 singletons (extension) + 2 scoped (Web) | `AddGlobexApplication` (`DependencyInjection/{X}ServiceCollectionExtensions.cs`) | 1 (`WorkOrderBackgroundService`) | `ValidateOnStart` for all 6 types (4 in the extension, 2 in Web) | None |
| ODVGateway | Inline `Program.cs` only | All singleton (9) | None | None | `Configure<T>` + manual pre-build validation; no `ValidateOnStart`; mixed `IOptions`/`IOptionsMonitor` | 1 named client with a configured primary handler, no client timeout |

Key divergences:

1. **Two registration styles coexist.** (a) Centralized extension:
   OMP Web.Shared (`AddOmpWebDefaults`), Globex (`AddGlobexApplication`),
   Contoso (`AddContosoServices`), Northwind (`AddNorthwindRuntime`),
   Fabrikam (options-only extension). (b) Fully inline
   `Program.cs`: AdventureWorks, Tailwind, ODVGateway,
   and all OMP service hosts.
2. **Lifetime philosophy splits the fleet.** Scoped per-request data
   access (OMP web, AdventureWorks, Tailwind) vs all-singleton with
   stateless services and per-call connections (Contoso, Fabrikam,
   Northwind, Globex Application, ODVGateway, OMP services). Both are
   internally consistent and free of captive dependencies, but a module
   copying patterns across repos can pick the wrong one for its shape.
3. **Concrete vs interface registration is inconsistent even within one
   repo.** Fabrikam and Northwind register the concrete type and forward
   the interface in both hosts, but Fabrikam's Web pages and services mix
   interface and concrete injection; Contoso/Globex inject concretes everywhere;
   Tailwind/AdventureWorks are interface-based throughout.
4. **Options validation coverage is the widest gap.** `ValidateOnStart` is
   present for: OMP `WebAppOptions`, `OmpAuthOptions`,
   `ContentWebAppModuleOptions`, all OMP service
   settings (`HostAgentSettings`, `WorkerManagerSettings`,
   `WorkerProcessSettings` — singleton `IValidateOptions<T>` adapters over
   the retained `Validate()` methods the no-DI Bootstrapper still calls
   directly), Fabrikam, Northwind, AdventureWorks, Tailwind,
   Globex, Contoso (`OpenDocViewerOptions`; its
   `HostAgentRpcOptions` keeps manual binding with `Validate()` at worker
   startup).
   Missing for: OMP push-event options (deliberate — out-of-range values
   are clamped via `Effective*` properties), Portal's
   `ArtifactUploadOptions` (deliberate — no validation rules) and ODVGateway (manual
   pre-build check for trusted roots only; silent clamps elsewhere).
5. **`IOptions<T>` vs `IOptionsMonitor<T>` drift.** Lone `IOptions<T>`
   consumers in monitor-based services (`ContentTypeMapper.cs:10` in
   ODVGateway); `WorkerProcessHostedService.cs:31` keeps `IOptions<T>`
   deliberately (settings are static for the child-process lifetime).
6. **HTTP clients barely exist.** Only OMP HostAgent (two named clients,
   one with a custom TLS handler) and ODVGateway (one named client with
   a configured primary handler but no client timeout). Every other repo has no outbound HTTP.
7. **Extension naming has three local conventions** — `AddOmp*`
   (platform), `Add<Feature>Options` in
   `<Feature>OptionsServiceCollectionExtensions.cs` (Fabrikam,
   Northwind), `Add{Product}Application` in
   `DependencyInjection/{X}ServiceCollectionExtensions.cs` (Globex) —
   plus repos with no extensions at all.
8. **Notable single-instance smells:** AdventureWorks's duplicated
   `AddMemoryCache()`; ODVGateway's named HttpClient without a client
   timeout. (Resolved: Contoso's `SqlConnectionFactory` name collision —
   renamed to `ContosoConnectionFactory`; Globex's dead `BackendOptions`
   registration — removed.)

## 3. Recommended standard pattern

The recommended pattern generalizes what OMP Web.Shared, Fabrikam,
Northwind (options) and Globex (module services) already do. It
optimizes for: one obvious place to look per host, no duplicated
registration blocks, fail-fast configuration, and lifetimes that match the
host shape.

### 3.1 Where to register

- **Web module app:** `Program.cs` contains exactly three registration
  steps:
  1. `builder.AddOmpWebDefaults<TAppResource>(optionsSectionName)` —
  platform services, localization, auth, `WebAppOptions` validation.
  2. `builder.Services.Add{Module}Services(builder.Configuration)` — **one
     module extension** that registers every module-owned service and
     options type. For very small modules (≤ ~3 registrations) inline
     registration in `Program.cs` remains acceptable (iFrame module
     precedent).
  3. `app.UseOmpWebDefaults(optionsSectionName, mapRazorPages: ...)` —
     middleware.
- **Windows Service / worker:** `Host.CreateDefaultBuilder` (or
  `Host.CreateApplicationBuilder`) + `UseWindowsService`/`AddWindowsService`,
  with `ConfigureServices` calling the **same** `Add{Module}Services`
  extension from the shared Runtime/Application library, plus
  `AddHostedService<{Module}Worker>()`. Both hosts of a module must share
  the extension so registration blocks are never duplicated
  (Northwind's `AddNorthwindRuntime` is the reference).
- **Extension placement and naming:** put extensions in the module's
  Runtime/Application library (so every host can call them), in a file
  named `{Module}ServiceCollectionExtensions.cs` (optionally under a
  `DependencyInjection/` folder for larger modules, Globex style).
  Methods: `Add{Module}Services` for the service block,
  `Add{Module}Options` for options-only composition (Fabrikam style);
  return `IServiceCollection`/`OptionsBuilder<T>` for chaining. Platform
  cross-cutting extensions keep the `AddOmp*`/`UseOmp*` prefix on
  `WebApplicationBuilder` in `OpenModulePlatform.Web.Shared/Extensions/`.

### 3.2 Lifetime conventions

- **Scoped** — default for per-request data-access and business services
  in web apps (OMP Web.Shared `:182-188`, AdventureWorks, Tailwind
  model). Razor Pages, minimal-API handlers and controllers are scoped
  consumers.
- **Singleton** — stateless infrastructure (connection factories,
  validators, hashers), caches and process-wide coordination state
  (`AdventureWorksSchemaCache`, `JsonZebraConfigStore`), and **everything
  in plain worker/Windows-Service hosts** where there are no requests and
  services are stateless with per-call connections (WorkerManager,
  HostAgent, Fabrikam.Service model).
- **Transient** — rare; framework contracts that require it
  (`IClaimsTransformation`) and short-lived per-resolution objects.
- **Never let a singleton capture a scoped service.** Bridge with
  `IServiceProvider`/`IServiceScopeFactory` + `CreateScope()` at the point
  of use (`AdventureWorksSchemaCache.cs:53-54` is the reference).
- When both a concrete type and its interface must resolve to one
  instance, register the concrete first and forward the interface:
  `AddSingleton<Foo>(); AddSingleton<IFoo>(sp => sp.GetRequiredService<Foo>())`
  (HostAgent `Program.cs:37-40` idiom). Pick concrete-only *or*
  interface-based per repo and apply it in **all** hosts of that repo.

### 3.3 Options pattern

One options class per configuration section with a
`public const string SectionName`; register with

```csharp
services.AddOptions<TOptions>()
    .Bind(configuration.GetSection(TOptions.SectionName))
    .Validate(...simple delegate rules...)   // or an IValidateOptions<TOptions>
    .ValidateOnStart();
```

- Prefer an `IValidateOptions<TOptions>` implementation (registered as
  singleton) for cross-field or non-trivial rules (Fabrikam/Northwind
  model); inline `Validate(...)` delegates are fine for simple rules
  (Tailwind/Globex model). `ValidateOnStart()` is **required** — fail
  at startup, not at first use.
- Consume `IOptions<T>` by default. Use `IOptionsMonitor<T>` only in
  singletons that must observe reloads — and then use it consistently
  within the repo (the `ContentTypeMapper` lone-`IOptions` case is the
  anti-pattern). If nothing observes reloads,
  do not set `reloadOnChange: true` on the JSON source.
- Windows-Service settings may keep the `XxxSettings` name (OMP service
  convention) but should move from manual `Validate()` calls to the same
  `ValidateOnStart` chain.

### 3.4 Hosted services

Implement background work as `BackgroundService` and register with
`AddHostedService<T>()` next to the module's other registrations. Register
conditionally behind configuration when the service is optional
(`AddOmpPushEventDispatcher` + `PushEvents:Dispatcher:Enabled`,
`OmpWebHostingExtensions.cs:193-205`). Worker-style background work that
OMP orchestrates belongs in an `IWorkerModuleFactory` plugin rather than a
hosted service (`examples/WorkerAppModule` is the reference).

### 3.5 HTTP clients

Always go through `IHttpClientFactory`: `AddHttpClient("Name")` for
endpoint-keyed clients or `AddHttpClient<TClient>()` for typed clients,
configured (BaseAddress, timeout, handler) at the single registration
site. Never `new HttpClient()` in services. Timeouts belong on the client
registration; per-call cancellation stays on the call site.

Motivation: this combination keeps each host's `Program.cs` readable at a
glance, removes the duplicated-block failure mode, makes misconfiguration
a startup error instead of a first-request error, matches the lifetimes
the host shape actually needs, and stays 100 % within the patterns the
existing shared infrastructure (`OmpWebHostingExtensions`, worker plugin
SPI, HostAgent) already teaches.

## 4. Migration notes per diverging repo

### OpenModulePlatform (Low)

- Current: `ValidateOnStart` for `WebAppOptions`, `OmpAuthOptions`,
  `ContentWebAppModuleOptions` and all three
  service settings (`HostAgentSettings`, `WorkerManagerSettings`,
  `WorkerProcessSettings` — singleton `IValidateOptions<T>` adapters over
  the retained `Validate()` methods, which the no-DI Bootstrapper still
  calls directly); `ArtifactUploadOptions` is bound without
  `ValidateOnStart` because it has no validation rules;
  `WorkerProcessHostedService` keeps a deliberate
  `IOptions<T>` snapshot (settings are static for the child-process
  lifetime); Portal keeps ~20 inline registrations.
- Migration (high-level): optionally extract Portal's inline block into
  `AddPortalServices`.
- Priority: Low (options validation complete; only the Portal inline
  block remains).

### Contoso (Low)

- Current: `AddContosoServices` extension in `Contoso.Runtime`
  (thin `Program.cs`: shared defaults + options + module extension);
  `OpenDocViewerOptions` on `AddOptions+Bind+ValidateOnStart` (minimal
  non-empty `BaseUrl` rule); module factory renamed to
  `ContosoConnectionFactory` (collision removed); worker keeps manual
  `HostAgentRpcOptions` binding but calls `Validate()` at startup.
- Decision (applied): keep `ContosoRepository` singleton per §3.2 —
  sealed and stateless with per-call connections; the worker plugin
  constructs it manually (`ContosoWorkerFactory.cs:20-21`) and
  channel-type factories resolve it scope-free
  (`FileDropChannelTypeFactory.cs:237`), so a scoped registration would
  break those paths and buy nothing. Recorded in a comment at the
  registration site (`ContosoServiceCollectionExtensions.cs`).
- Migration: none remaining.
- Priority: Low (complete).

### Fabrikam (Low)

- Current: exemplary options pattern; both hosts register the concrete
  type and forward the interface; Web pages and services still mix
  interface and concrete injection.
- Migration: extend `IFabrikamRepository` with the report-job and delivery
  members the remaining pages and services use and inject it there, or
  document that these deliberately take the concrete type; optionally fold
  the registrations shared by both hosts into `AddFabrikamServices`.
- Priority: Low.

### Northwind (Low)

- Current: `AddNorthwindRuntime` in `Northwind.Runtime` registers options,
  connection factory and repository (concrete plus forwarded interface)
  and is called from both hosts; the JSON overlay does not set
  `reloadOnChange: true`.
- Migration: none remaining.
- Priority: Low (complete).

### AdventureWorks (Low)

- Current: already close to the standard (validated options, scoped data
  services, correct scope bridging); registrations are a flat inline list;
  duplicated `AddMemoryCache()` call.
- Migration: extract `AddAdventureWorksServices`; remove the redundant
  `AddMemoryCache()`; keep the deliberate `IOptions`/`IOptionsMonitor`
  split but document it.
- Priority: Low.

### Tailwind (Low)

- Current: near-standard — interface-based scoped data layer, both options
  fully validated; only the missing module extension and one non-DI
  options read for startup logging.
- Migration: extract `AddTailwindServices`; route the startup-log
  read through the bound options.
- Priority: Low.

### Globex (Low)

- Current: the model repo for module extensions (`AddGlobexApplication`);
  all options types are validated with `ValidateOnStart` in the
  application extension and the web host; scoped web services depend only
  on singletons (deliberate but unremarked).
- Migration: document why
  `GlobexDataService`/`GlobexUserNameResolver` are scoped.
- Priority: Low.

### ODVGateway (Low)

- Current: manual pre-build validation covers only trusted roots; numeric
  limits silently clamp; one `IOptions<T>` island among
  `IOptionsMonitor<T>` consumers; named HttpClient registered with a
  primary handler (no cookies, no automatic redirects) but no client
  timeout.
- Migration: move the manual validation into
  `IValidateOptions<ODVGatewayOptions>` + `ValidateOnStart`, and replace
  silent clamps with validation failures where a clamp could hide
  misconfiguration; align `ContentTypeMapper` on `IOptionsMonitor<T>`;
  set the `"ODVGateway.RemoteInline"` client timeout at registration, and
  keep the handler's `UseCookies = false` and `AllowAutoRedirect = false`.
- Priority: Low.
