# Push Events

OMP push events are lightweight wake-up hints that let web apps, service apps,
workers, and module code request UI refreshes with less browser polling.

Push events are not the source of truth. Module state remains in module-owned
tables or shared OMP tables. A push event only tells a web surface that some
state category changed and should be re-read through its normal API or page
model.

## Shared Contract

The shared event contract lives in `OpenModulePlatform.EventPublisher.Abstractions`:

- `PushEvent` is the normalized envelope.
- `IPushEventPublisher` records a push event.
- `PushTargetKind` defines `user`, `role`, `broadcast`, `authenticated`,
  `app`, and `module` targets. A `user` target names exactly one user; an event
  with several user ids is rejected. Publish one event per user, or use a `role`
  target.
- `PushEventCategory` defines common platform categories.

The SQL implementation lives in `OpenModulePlatform.EventPublisher.Sql`. It
writes to `omp.push_event_outbox` and does not depend on ASP.NET Core, SignalR,
or `OpenModulePlatform.Web.Shared`.

## Publishing Model

Web apps should use the `IPushEventPublisher` service registered by
`AddOmpWebDefaults`. The SQL publisher stores events durably in
`omp.push_event_outbox`; it does not deliver browser messages by itself.

Platform producers that currently write push events:

- `NotificationService` publishes `topbar.notification-state-changed` for
  notification create/read/read-all mutations when
  `PushEvents:Producers:UseOutboxForNotificationStateChanges` is `true`.
  When the flag is `false`, the same service uses the legacy direct SignalR
  path instead. The migration wrapper calls exactly one path per event.
  Set the flag to `true` in every web app that creates notifications, not only in
  the Portal: top bars connect to the Portal's hub, and the direct path reaches
  only clients of the publishing app's own hub.
- `MessageService` publishes `topbar.message-state-changed` after message
  sends and read-state updates.
- `BannerService` publishes `topbar.banner-state-changed` after global or
  role-targeted banner create/update/disable mutations.

Service apps should reference `OpenModulePlatform.EventPublisher.Abstractions`
and `OpenModulePlatform.EventPublisher.Sql`, register `IPushEventPublisher`
with their SQL connection factory, and publish after committing their own state
changes. Service apps do not need to host SignalR.

Do not expose an HTTP publish endpoint unless the deployment has a clear
service-to-service authentication model. The supported local OMP path is the
trusted SQL outbox writer above.

Workers should reference `OpenModulePlatform.EventPublisher.Abstractions` from
worker plugins when they need the contract. `OpenModulePlatform.WorkerProcessHost`
shares the abstraction assembly with plugins so the host and plugin agree on
the same contract type. A worker host or plugin can later register a SQL-backed
publisher when the worker scenario needs it.

HostAgent, WorkerManager, and other headless processes should use the same
abstraction when they need to request UI refreshes. They should not reference
the web shared project only to publish events.

## Categories

Platform categories currently include:

- `topbar.notification-state-changed` - topbar notification refresh hint.
- `topbar.message-state-changed` - topbar message refresh hint.
- `topbar.banner-state-changed` - topbar banner refresh hint.
- `module.state-changed` - general module state refresh hint for module web
  surfaces.
- `module.specific` - module-owned event category for module-owned consumers.

Modules can also use module-specific categories when the consumer and producer
are both module-owned. Keep category names stable and neutral, and keep payloads
small. The event payload is optional JSON and is intended for routing hints, not
large data transfer.

## Service-App And Consumer Module Hook Points

A service-backed module should publish only after its database transaction or
state mutation succeeds. For example, a checker service can update its module
tables, then publish `module.state-changed` to `broadcast` or `authenticated`
users so the module web app knows to refresh its dashboard.

Consumer modules adopt this by adding references and DI registration in their
own repositories. OpenModulePlatform stays customer-neutral; it provides the
contract, outbox writer, and web/worker host boundaries.

Minimal service-app registration pattern:

```csharp
services.AddSingleton<IPushEventPublisher>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<SqlPushEventPublisher>>();
    return new SqlPushEventPublisher(CreateSqlConnection, logger);
});
```

The service app can then publish:

```csharp
await publisher.PublishAsync(
    PushEvent.ForAuthenticatedUsers(
        PushEventCategory.ModuleStateChanged,
        payloadJson: "{\"module\":\"<module-key>\"}"),
    ct);
```

Include the `module` value for every target kind: `omp-live-refresh.js` filters
`module.state-changed` events on `payload.module` and ignores events without it
for subscriptions that set `module`.

The service app writes only an outbox row. It does not host SignalR, map hubs,
or send browser messages directly.

## Direct Database Writes

Direct inserts or updates to `omp.notifications`, `omp.messages`,
`omp.banners`, or module-owned state tables do not automatically produce push
events. SQL triggers are intentionally not part of the push model: they would
couple persistence to browser delivery, make service-app behavior harder to
test, and still could not send SignalR messages from SQL Server.

Every writer that wants push behavior must call `IPushEventPublisher` after its
state change succeeds. If a maintenance script or emergency SQL statement
modifies state directly, clients will see the change through page reloads or
fallback polling only.

## Dispatcher And Browser Protocol

Portal owns dispatch in the default OMP deployment. It hosts the outbox
dispatcher by calling `AddOmpPushEventDispatcher` and setting
`PushEvents:Dispatcher:Enabled` to `true`. Shared web defaults do not register
the dispatcher automatically, so module web apps that call `AddOmpWebDefaults`
do not compete for leases unless they explicitly opt in.

`AddOmpPushEventDispatcher` reads `Enabled` once, at startup, to decide whether
to register the dispatcher at all. A process that starts with it `false` has no
dispatcher, and setting it to `true` later takes effect only after a restart. A
process that starts with it `true` re-reads the value on every polling cycle, so
setting it to `false` while running pauses dispatch and cleanup without a
restart, and setting it back to `true` resumes them.

The dispatcher leases pending rows atomically from `omp.push_event_outbox`,
ordered by `push_event_id`, sends a lightweight SignalR envelope with method
`pushEvent`, and then marks the row `dispatched`. The same authorized hub is
available at `/push/events` for neutral module-owned consumers and at the
legacy `/topbar/notifications/updates` path used by the shared topbar. Both
paths map to the same `TopBarNotificationHub`; they are aliases for one hub
implementation, not separate delivery systems.
Failed dispatches are retried with a scheduled delay until `max_retries` is
exceeded, after which the row is marked `dead-lettered`.

Rows claimed by a dispatcher are marked `processing` with a short lease. If a
Portal process exits or crashes before finishing a send, another dispatcher
cycle can reclaim the row after the lease expires and continue retry handling.

When the dispatcher is enabled, it also performs bounded retention cleanup for
terminal outbox rows. By default, dispatched rows are retained for 7 days,
failed or dead-lettered rows are retained for 30 days, and each cleanup pass
deletes at most 500 rows every 15 minutes. These values can be adjusted under
`PushEvents:Dispatcher` with `CleanupEnabled`, `CleanupIntervalMinutes`,
`CleanupBatchSize`, `DispatchedRetentionDays`, and `FailedRetentionDays`.
Cleanup never deletes `pending` or `processing` rows.

Authenticated browser clients connected to `TopBarNotificationHub` receive
SignalR messages. On connect, the hub joins per-user, effective-role,
broadcast, authenticated, app, and module groups. The dispatcher maps outbox
targets to those groups, with one exception: `module` targets are delivered to
the `authenticated` group instead of a per-module group. Hub module-group
membership comes from the host app's own configured `ModuleKey`, so a
per-module group for any other module key has no members and the event would
be marked dispatched without reaching anyone. Module clients therefore scope
`module` events by the payload's `module` discriminator (see
`wwwroot/js/omp-live-refresh.js`); producers of module events must include a
matching `"module"` value in the payload whatever the target kind. The
dispatcher logs a warning when it is missing or mismatched, but only for
`module` targets.

The browser treats push as a wake-up hint. The envelope contains `eventId`,
`deduplicationKey`, `category`, `targetKind`, `targetValue`, and optional
`payload`. Module-owned clients should subscribe to `pushEvent` and filter by
their own category and payload contract. OMP only owns the neutral envelope and
target groups.

For topbar notification and message categories, the dispatcher also sends the
legacy `notificationStateChanged` method so existing topbar clients refresh
their normal summary endpoint. The topbar client deduplicates recent push
envelopes and still handles the legacy no-argument `notificationStateChanged`
signal by refreshing the summary. Banner and module events are delivered as
generic `pushEvent` envelopes only; live banner repainting remains future UI
work.

Fallback polling remains part of the design. If push mode is disabled,
unavailable, disconnected, or fails to start, the topbar falls back to polling
`/topbar/summary`. Push is an optimization for faster refresh, not the only
path to correctness. Fallback engagement is never silent: the topbar client
and `omp-live-refresh.js` log a console warning when they fall back to
polling, so a broken push path stays visible instead of being masked by quiet
polling.

## Multi-Node Delivery Boundary

SignalR is registered without a Redis or other backplane dependency. Each outbox
row is claimed by one node at a time and marked `dispatched` after that node has
sent it; no other node sends it again. In a multi-node IIS farm a browser
connected to another node therefore does not receive that wake-up hint at all.
Sticky sessions keep a browser's SignalR connection on one node but do not
control which node's dispatcher claims a row, so they do not solve this. Add a
SignalR backplane before relying on push mode in a farm, or use topbar update
mode `poll`. The state itself is not lost: clients see it on the next page load,
summary refresh or poll.
