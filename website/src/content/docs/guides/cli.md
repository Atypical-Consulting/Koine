---
title: "CLI reference"
description: "The koine command — build, check, fmt, init, watch, lsp, and every flag, with exit codes and diagnostic format."
---

The `koine` CLI is the whole compiler. It has six subcommands — `build`, `check`, `fmt`, `init`, `watch`, and `lsp` — plus `--version`. Everything you do with Koine, from emitting C# to scaffolding a project, formatting `.koi`, or gating a CI pipeline on breaking changes, runs through this one tool.

In this repo you invoke it via `dotnet run`:

```bash
dotnet run --project src/Koine.Cli -- <subcommand> [args]
```

Everything after `--` is passed to `koine`. The examples below use `koine` for brevity; prefix them with `dotnet run --project src/Koine.Cli --` when running from source.

Want to try the compiler without installing anything? The <a class="koi-try" href="/Koine/studio/">browser-based Koine Studio</a> runs the same parser, validator, and emitters as the CLI.

## At a glance

```bash
koine --version
koine build <file.koi|dir> [--target csharp|typescript|python|php|rust|java|glossary|docs|openapi] [--out <dir>] [--glossary <file.md>] [--config <file>]
koine watch <file.koi|dir> [--target …] [--out …] [--config <file>]   # rebuild on every change
koine fmt   <file.koi|dir> [--check]            # canonically format .koi (--check: verify only)
koine init  [dir] [--force]                    # scaffold a starter project
koine check <file.koi|dir> --baseline <dir>    # flag breaking changes vs a published baseline
koine lsp                                      # Language Server (stdio) for editor diagnostics
koine collab-relay [--host H] [--port N] [--cert <pfx>]   # WebSocket relay for Studio browser collaboration
```

Run `koine` with no arguments (or `koine --help`) to print this usage.

## A path is a file *or* a directory

Every subcommand that takes a model accepts either a single `.koi` file or a **directory**. Given a directory, the CLI reads every `.koi` file under it recursively, in deterministic (ordinal) order, and compiles them **as one model**. This is how cross-file `import`s, the `contextmap`, and integration events resolve across files — they all see one another in a single pass.

```bash
# one file
koine build templates/pizzeria/menu.koi

# the whole context map, compiled together
koine build templates/pizzeria --out demo/Pizzeria.Domain/Generated
```

:::tip
Real projects always point `build` at a directory. The pizzeria demo's MSBuild target runs `koine build templates/pizzeria --target csharp --out Generated` so all its contexts and their `contextmap` compile as a unit. See [Installation](/Koine/start/installation/) for wiring `build` into a `.csproj`.
:::

## `koine build`

Parses and validates the model, then — if you ask for output — emits files.

| Flag | Default | What it does |
|------|---------|--------------|
| *(positional)* | — | The `.koi` file or directory to compile. Required. |
| `--target` | `csharp` | The emitter: `csharp`, `typescript`, `python`, `php`, `rust`, `java`, `glossary`, `docs`, or `openapi`. |
| `--layers <list>` | `domain` | Comma-separated layers to emit: `domain` (the model + application contracts) and/or `infrastructure` (a runnable realization — EF Core for C#; a dependency-light in-memory realization for TypeScript, Python, Java & Kotlin). `infrastructure` implies `domain`. See [C# infrastructure layer](#c-infrastructure-layer---layers), [TypeScript & Python infrastructure](#typescript--python-infrastructure---layers), [Java infrastructure](#java-infrastructure---layers), and [Kotlin infrastructure](#kotlin-infrastructure---layers). |
| `--out <dir>` | *(none)* | Write the emitted files under this directory. Omit to only validate. |
| `--layers <list>` | `domain` | Comma-separated output layers (`domain`, `application`, `api`, `realtime`). `application` implies `domain`; `api` (ASP.NET Minimal API endpoints binding each command/query to its handler) implies `application`; `realtime` (a SignalR hub + domain-event broadcaster, see [the realtime layer](#realtime-layer---layers-realtime)) implies `application` and `--app-dispatch-events`. C#, TypeScript (see [the TypeScript API layer](#typescript-api-layer---layers-api)) and Python (see [Python application, API and realtime layers](#python-application-api-and-realtime-layers---layers)); Java emits `application`, `api` and `realtime` (see [the Java application layer](#java-application-layer---layers-application) and [the Java API and realtime layers](#java-api-and-realtime-layers---layers-apirealtime)); Rust emits `application` and `infrastructure` (see [the Rust application layer](#rust-application-layer---layers-application) and [the Rust infrastructure layer](#rust-infrastructure-layer---layers-infrastructure)); PHP emits `application` (per-context request DTOs, validators, invokable handlers and a `<Ctx>Handlers::create()` bundle under `src/<Ctx>/Application/`, or `src/Application/<Ctx>/` with `--layout layerFirst`) and `infrastructure` (an `InMemory<Root>Repository` per aggregate over an injectable `AggregateStore`, a concrete `UnitOfWork`, the transactional outbox and `IntegrationEventDispatcher` for a publishing context, and the pipeline behaviors with a `<Ctx>Infrastructure::compose()` root); Kotlin emits `application` (an `application` package of request data classes, validators, `suspend` handlers and a `<Context>Handlers` wiring class); the `--app-*` flags and `--realtime-broadcast-all` are C# only. See [the Application layer](#the-c-application-layer). |
| `--app-mediatr` | *(off)* | Application layer: emit the MediatR request/handler shape + validation/transaction pipeline behaviors instead of plain handlers. |
| `--app-mapping <mode>` | `plain` | Application layer: DTO/read-model mapping strategy — `plain` (hand-rolled) or `mapperly` (reserved). |
| `--app-dispatch-events` | *(off)* | Application layer: dispatch each domain event an aggregate recorded **after** the transaction commits, then clear it. Koine emits the `IDomainEventDispatcher` contract; you supply the implementation. See [post-commit domain-event dispatch](#post-commit-domain-event-dispatch---app-dispatch-events). |
| `--app-handler-result <mode>` | `void` | Application layer: what a command handler returns — `void` (nothing), `aggregate` (the loaded, mutated aggregate root), or `readModel` (a read-model projection of it, via the emitted `To<RM>()` mapper; falls back to the aggregate when the root has no read model). Applies only to a command with no declared return type. |
| `--app-not-found <mode>` | `throw` | Application layer: how a handler treats a missing aggregate on load — `throw` (`InvalidOperationException`), `nullable` (returns `null`, so a caller maps a miss to a 404 without catching), or `result` (returns a generated `Koine.Runtime.Result<T>`: `NotFound()` on a miss, `Ok(value)` on a hit). `result` is the only mode that emits `Result<T>`. Also applies to by-identity query handlers. |
| `--regex-match-timeout-ms <ms>` | *(config / `1000`)* | Override the C# `matches`-invariant ReDoS-guard timeout for this invocation (ms). Wins over `targets.csharp.regexMatchTimeoutMs` in `koine.config`. Must be a positive integer. |
| `--layout <value>` | `filePerType` | C# output layout: `filePerType` (context-first, the historical tree) or `layerFirst` (`Domain/`, `Application/`, `Infrastructure/` and `Api/` folders, each outer layer in its own `<Context>.<Layer>` namespace). Wins over `targets.csharp.layout`. See [C# output layout](#c-output-layout---layout). |
| `--emit-arch-test` | *(off)* | With `--layout layerFirst`: also emit `Tests/LayerBoundaryTests.cs`, a reflection-based xUnit test that fails if a Domain type references the Application, Infrastructure or Api layer. See [C# output layout](#c-output-layout---layout). |
| `--realtime-broadcast-all` | *(off)* | Realtime layer: send a domain event that carries no identity of its aggregate root to every client (`Clients.All`). Without it such an event is not broadcast. Same as `targets.csharp.realtime.broadcastAll = true`. See [Realtime layer](#realtime-layer---layers-realtime). |
| `--force-overwrite` | *(off)* | Let `--out`/`--docs` replace a top-level folder that Koine's `.koine-output.json` manifest never recorded. Without it the build refuses before writing anything, so a hand-written folder is never overwritten. See [C# output layout](#c-output-layout---layout). |
| `--glossary <file.md>` | *(none)* | Also write a Markdown ubiquitous-language glossary to this file. |
| `--config <file>` | *(discovered)* | Read build defaults from this `koine.config` instead of the discovered one. See [`koine.config`](#koineconfig). |

`--target` and `--out` may also be supplied by a `koine.config` beside the model — an explicit flag always wins. See [`koine.config`](#koineconfig) below.

### Validate only

With no `--out`, `build` parses, validates, and reports diagnostics — but writes nothing. It's the fastest way to check a model is well-formed:

```bash
koine build templates/pizzeria
# OK: templates/pizzeria parsed and validated
```

Exit code is `0` when the model is valid, `1` when there is any error diagnostic.

### Emit C#

Point `--out` at a directory to write the generated C#:

```bash
koine build templates/pizzeria --out demo/Pizzeria.Domain/Generated
# wrote 91 files to demo/Pizzeria.Domain/Generated
```

The emitter lays types out by context into namespace-mirroring folders (`Menu/`, `Ordering/Order.cs`, …). Before writing, `build` **deletes the top-level folders it owns** under `--out` and regenerates them, so a type you renamed or removed never leaves a stale orphan behind. It only touches the namespace roots it produced this run — hand-written files elsewhere in the directory are left alone.

:::caution
`--out` is destructive *within the folders Koine generates*. Point it at a dedicated output directory (the demo uses `Generated/`, git-ignored), never at a folder that also holds files you wrote by hand.
:::

### The C# Application layer

By default the C# target emits the application **contracts** only — `IUnitOfWork`, the `I<Service>`
use-case interfaces, read-model projections, query objects and `IQueryHandler<,>` — with no
implementations. Add `application` to `--layers` to also emit the layer that fills them in:

```bash
koine build templates/pizzeria --target csharp --layers domain,application --out Generated
```

Per aggregate **command** and **factory** it emits a request `record`, a handler that loads the
aggregate via its `IUnitOfWork` repository, invokes the behavior and calls `SaveChangesAsync`, and a
**FluentValidation** validator whose rules are rendered from the same invariants the domain enforces.
Per **query** it emits a concrete `IQueryHandler<,>` (a single result keyed by the root's identity
loads + projects via the `To<ReadModel>` mapper). It also emits an
`Add<Context>Application(this IServiceCollection)` DI extension registering them all.

Plain handlers (no runtime dependency beyond FluentValidation) are the default. Opt-in
sub-options:

- `--app-mediatr` — emit the **MediatR** shape (`IRequest`/`IRequest<T>`, `IRequestHandler<,>`, and
  validation + transaction `IPipelineBehavior<,>`s) instead of plain handlers.
- `--app-mapping plain|mapperly` — mapping strategy (`mapperly` reserved for source-generated mapping).
- `--app-dispatch-events` — dispatch recorded domain events after the commit (see below).
- `--app-handler-result void|aggregate|readModel` — what a command handler returns (`void` by default). `readModel` falls back to the aggregate when the root has no read model. Only commands with no declared return type are affected.
- `--app-not-found throw|nullable|result` — how a handler treats a missing aggregate (`throw` by default). `result` is what causes `Koine.Runtime.Result<T>` to be emitted. The mode also applies to by-identity query handlers.

With the layer **off** (the default), the emitted C# is byte-identical to before. Koine `usecase`
declarations carry no binding to a specific aggregate behavior, so the generated `I<Service>`
implementation throws `NotImplementedException` until wired — the generated command/factory handlers
are the real entry points. The sub-options can also be set in `koine.config`
(`targets.csharp.layers`, `targets.csharp.application.mediatr`, `targets.csharp.application.mapping`,
`targets.csharp.application.dispatchEvents`, `targets.csharp.application.handlerResult`, `targets.csharp.application.notFound`). Any of them also **implies** the Application layer, so
passing one alone is never a silent no-op.

#### Post-commit domain-event dispatch (`--app-dispatch-events`)

Every entity whose commands or factories `emit` an event already records those events in a
`DomainEvents` list. `--app-dispatch-events` makes the generated handlers actually *deliver* them —
**after** the transaction commits, then clearing the list:

```csharp
aggregate.Place();
await _unitOfWork.SaveChangesAsync(ct);
foreach (var domainEvent in aggregate.DomainEvents)
{
    await _dispatcher.DispatchAsync(domainEvent, ct);
}

aggregate.ClearDomainEvents();
```

Post-commit is the point: an event delivered *before* the commit could announce a transaction that
then rolled back. Dispatch is sequential and in recording order, failures propagate (no swallowing),
and the clear runs only once the loop completes — so a mid-dispatch throw leaves the events visible
for a retry rather than dropping them.

Koine emits the **contract**, never an implementation:

```csharp
namespace Koine.Runtime;

public interface IDomainEventDispatcher
{
    Task DispatchAsync(IDomainEvent domainEvent, CancellationToken ct = default);
}
```

Register your own (an in-process mediator, an outbox relay, a SignalR broadcaster) — the same
emit-the-contract, you-supply-the-realization split Koine already uses for `IUnitOfWork`. The
generated `Add<Context>Application` extension deliberately does **not** register it.

Under `--app-mediatr` the commit lives in the emitted `TransactionBehavior` rather than the handler,
so the handler instead parks its events in a scoped `IDomainEventAccumulator` (also emitted, and
registered for you) and the behavior drains and dispatches them after committing. The observable
semantics are identical.

#### Realtime layer (`--layers realtime`)

`--layers realtime` emits that SignalR broadcaster for you. Per bounded context whose aggregate roots
record domain events it writes `<Context>/Realtime/<Context>Realtime.cs`: a typed client contract (one
method per domain event), a `Hub` with a `Join<Aggregate>`/`Leave<Aggregate>` pair per aggregate, a
`<Context>RealtimeBroadcaster` that pushes each committed event to the group of the aggregate it belongs
to (`"Order:" + e.OrderId.Value`), and an `Add<Context>Realtime()` registration. An event that carries no
identity of its aggregate is not broadcast unless you pass `--realtime-broadcast-all` (or set
`targets.csharp.realtime.broadcastAll = true`), which sends it to every client. The layer implies
`application` and turns on post-commit dispatch, since the handlers are what call the broadcaster. Koine
emits no csproj, so reference ASP.NET Core and map the hub yourself:

```csharp
// <FrameworkReference Include="Microsoft.AspNetCore.App" /> in the consuming project
builder.Services.AddSignalR();
builder.Services.AddSalesRealtime();   // one call per context; they share one fan-out dispatcher
app.MapHub<SalesHub>("/hubs/sales").RequireAuthorization();
```

A browser then calls `JoinOrder(orderId)` on the hub and receives `OrderPlaced` for that order.
See the [Application/CQRS reference](/Koine/reference/application-cqrs/#1510-realtime-layer---layers-realtime)
for the emitted shape.

### C# output layout (`--layout`)

By default the C# target writes a **context-first** tree (`filePerType`): one folder per bounded context, with the opt-in layers in subfolders (`<Context>/Application/…`, `<Context>/Infrastructure/…`). Pass `--layout layerFirst` (or set `targets.csharp.layout = layerFirst`) to group by **layer first**, then by context. Each outer layer also gets its own namespace:

| Layer | Folder | Namespace |
|---|---|---|
| Domain (model, contracts) | `Domain/<Context>/…` (the kind subfolders such as `Entities/` and `ValueObjects/` are kept) | `<Context>` (unchanged) |
| Application (`--layers application`) | `Application/<Context>/…` | `<Context>.Application` |
| Infrastructure (`--layers infrastructure`) | `Infrastructure/<Context>/…` | `<Context>.Infrastructure` |
| Api (`--layers api`) | `Api/<Context>/…` | `<Context>.Api` |
| Realtime (`--layers realtime`) | `Realtime/<Context>/…` | `<Context>.Realtime` |
| Runtime support | `Koine/Runtime/…` (unchanged) | `Koine.Runtime` |

```bash
koine build templates/pizzeria --target csharp --layers domain,application,infrastructure,api \
  --layout layerFirst --out Generated
```

`filePerType` is the default. Setting it explicitly gives byte-identical output, so existing builds don't change. The namespace segment follows any `targets.csharp.namespaces.<Context>` remap (`Acme.Sales.Application` under `Application/Acme/Sales/`). An unrecognised `--layout` value is rejected at build time.

**One project or several.** The `layerFirst` tree builds fine as one project. For an assembly per layer, Koine still emits no `.csproj`. Point one project glob at each folder instead:

| Project | Compile glob | References |
|---|---|---|
| `MyApp.Domain` | `Domain/**/*.cs` + `Koine/Runtime/**/*.cs` | — |
| `MyApp.Application` | `Application/**/*.cs` | Domain |
| `MyApp.Infrastructure` | `Infrastructure/**/*.cs` | Domain |
| `MyApp.Api` | `Api/**/*.cs` | Domain, Application |
| `MyApp.Realtime` | `Realtime/**/*.cs` | Domain |
| `MyApp.ArchitectureTests` (with `--emit-arch-test`) | `Tests/**/*.cs` | Domain, plus xUnit |

The test suite compiles exactly this split, so it stays buildable. With `--app-mapping mapperly`, the generated Mapperly mapper sits next to its read model under `Domain/`, so the Domain project also needs the `Riok.Mapperly` package.

**Point `--out` at a folder Koine owns.** Each run replaces every top-level folder it emits as a whole. Under `layerFirst` those folders are `Domain/`, `Application/`, `Infrastructure/`, `Api/`, `Tests/` and `Koine/`. Koine records the folders it wrote in a `.koine-output.json` manifest, and it refuses to replace a folder that already exists but isn't in that manifest: the build stops with an error naming the folder, before anything is written. Move the folder aside, use a dedicated folder such as `Generated/`, or pass `--force-overwrite` to replace it anyway. An output folder written before Koine kept a manifest has none, so its first rebuild needs `--force-overwrite` once.

**Enforcing the boundary (`--emit-arch-test`).** A folder documents a layer but doesn't enforce it. Add `--emit-arch-test` (or `targets.csharp.archTest = true`) to also emit `Tests/LayerBoundaryTests.cs`, a self-contained xUnit test. It needs only the BCL and the xUnit your test project already references; Koine refers to xUnit by fully qualified name and adds no package. It reflects over the Domain assembly and fails if any Domain type's API surface references an `*.Application`, `*.Infrastructure` or `*.Api` type. The API surface here means base types, interfaces, fields, properties, constructor and method signatures, attributes and generic arguments. Leave `Tests/**` out of your application project and add it to a test project that references the Domain. The test reads signatures, not method bodies, so a Domain method that creates an Infrastructure object internally won't be caught. `--emit-arch-test` requires `--layout layerFirst`, because only that layout gives the layers distinct namespaces. Without it, the build stops with an error.

**Name clashes.** Under `layerFirst`, a context that declares a type or module named `Application`, `Infrastructure`, `Api` or `Realtime` collides with that layer's namespace segment when the layer is emitted. The build stops with an error naming the declaration and its location. Rename it, or keep the default layout.

The arch test's namespace is `Koine.ArchitectureTests.<first domain namespace>` (for example `Koine.ArchitectureTests.Sales`), so the tests of two models can share one test project.

`--layout` and `--emit-arch-test` are validated for the `csharp` target only: a `layout` or `archTest` key in another target's `koine.config` block is not checked. The code targets TypeScript, Python, PHP, Rust, Java and Kotlin honour both (see the [target feature matrix](/Koine/reference/target-feature-matrix/)); a docs or spec target (`glossary`, `docs`, `asyncapi`, `openapi`) prints a warning and ignores them, and `--realtime-broadcast-all` prints a C#-only warning for every other target.

### C# infrastructure layer (`--layers`)

By default the C# target emits the **domain layer**: value objects, entities, aggregates, smart enums, events, and the *persistence-ignorant* application contracts (`IRepository`, `IUnitOfWork`). Add `--layers domain,infrastructure` to also emit a runnable **EF Core** realization of those contracts, regenerated from the model on every build:

```bash
koine build templates/pizzeria --out Generated --layers domain,infrastructure
```

Per bounded context, the infrastructure layer adds (under an `Infrastructure/` folder):

- a `<Context>DbContext : DbContext` with one `DbSet` per aggregate root;
- an `IEntityTypeConfiguration<Root>` per aggregate — value objects → owned types (a scalar value object → `OwnsOne`; a value-object **collection** → `OwnsMany`, backed by a mutable `List<T>` with `PropertyAccessMode.Field` and a surrogate key so it round-trips), the `versioned` token → `IsRowVersion()`, smart enums → `HasConversion` value converters, strongly-typed IDs → key converters;
- a concrete `<Root>Repository : I<Root>Repository` and a `UnitOfWork : IUnitOfWork`;
- a transactional `OutboxMessage` table + an `IntegrationEventDispatcher` (only when the context publishes an integration event);
- an `Add<Context>Infrastructure(this IServiceCollection, Action<DbContextOptionsBuilder>)` DI extension — you supply the database provider, so the emitter stays provider-agnostic.

**Every** persisted aggregate materializes (insert → query round-trips), not only collection owners: scalar-only roots, roots that own a scalar value object (`OwnsOne`), versioned aggregates, and nested value objects all round-trip. Each persisted root — and any value object that owns a value object — gets a private parameterless persistence constructor EF Core builds through (an owned navigation can never bind as a constructor parameter), and plain scalar root properties are mapped explicitly so EF persists the read-only auto-property via its backing field.

`--layers domain` (or omitting the flag) keeps the output **byte-identical** to before. EF Core is the only backend in v1.

### TypeScript & Python infrastructure (`--layers`)

The same `--layers infrastructure` selector applies to the **TypeScript** and **Python** targets (issue #241). Instead of a bundled ORM, each emits a **dependency-light** realization of the domain contracts — runnable in tests out of the box, productionized by swapping in a persistent store:

```bash
koine build templates/pizzeria --target typescript --out Generated --layers domain,infrastructure
koine build templates/pizzeria --target python     --out GeneratedPy --layers domain,infrastructure
```

Per bounded context with at least one entity-rooted aggregate, the infrastructure layer adds (under an `infrastructure/` folder):

- a concrete repository over an **injectable `AggregateStore`** with a zero-dependency **in-memory default**; declarative finders compile to concrete lookups;
- a concrete **unit of work** realizing the per-context contract;
- a **transactional outbox** (`OutboxMessage` + a drainable `IntegrationEventDispatcher`) — only when the context publishes an integration event;
- **validation + transaction pipeline behaviors** (the idiomatic analogue of the C# MediatR decorators);
- a **composition-root factory** (TypeScript `create<Context>Infrastructure`) / **provider helper** (Python `create_<context>_infrastructure`) — the analogue of C#'s `Add<Context>Infrastructure`.

The shared primitives live once in an emitted `infrastructure-runtime.ts` / `koine_infrastructure.py`. The layer is **off by default**, so an unconfigured emit stays **byte-identical**; the generated TypeScript is `tsc --strict`-clean and the Python is `mypy --strict`-clean.

### Python application, API and realtime layers (`--layers`)

The **Python** target accepts the same `application`, `api` and `realtime` layers (epic #2099), each off by default so an unconfigured emit stays byte-identical. Every layer is `mypy --strict`-clean:

```bash
koine build templates/pizzeria --target python --out GeneratedPy --layers domain,infrastructure,application,api,realtime
```

- **`application`** (implies `domain`) writes `<context>/application/handlers.py`: a frozen request dataclass and an async handler per command (load by id, run, relay integration events, commit, dispatch domain events), per factory and per query, plus a `create_<context>_handlers(uow, dispatcher)` wiring function and a shared `koine_application.py` (`DomainEventDispatcher`, `NotFoundError`, `ValidationError`). A request whose preconditions read only its parameters gets a validator, which its handler runs before touching the aggregate and which raises `ValidationError`. A service with `usecase` members gets a `<Service>Application` class whose methods raise `NotImplementedError` until you wire them. Two commands that PascalCase to the same name (`Order.placeLine` and `OrderPlace.line`) are told apart with a numeric suffix (`OrderPlaceLineRequest`, `OrderPlaceLine2Request`).
- **`api`** (implies `application`) writes `<context>/api/router.py`: a FastAPI `APIRouter` with an endpoint per handler, its verb, path and `@auth` role taken from `@route`, `@get`, `@post`... and `@auth`. A `{token}` in an `@route` becomes a path parameter that is rebound into the request, so the path wins over the body; a failed validator answers 422. Pass the `require_role` dependency factory when you call `create_<context>_router`. FastAPI is declared only when this layer is on.
- **`realtime`** (implies `application`) writes `<context>/realtime/broadcaster.py` and a shared `koine_realtime.py` (a `ConnectionManager`): committed domain events are pushed to the group of the aggregate they belong to.
- With `infrastructure`, a **versioned** aggregate's repository remembers the version it loaded and raises `ConcurrencyConflictError` when a stale writer saves over a newer one.

### TypeScript API layer (`--layers api`)

`--target typescript --layers api` (which implies `application`) adds `api/<Context>Routes.ts` per context. It exports `<context>Routes(app)`, a framework-free route table over the application layer: one `{ method, path, auth?, handle }` entry per command, factory and query, with the verb, the OpenAPI-style path (`/orders/{id}`) and the `@auth` role derived exactly as the C# endpoints and the OpenAPI document derive them. Each route decodes its request from the JSON body (a body-less query verb reads the query string), lets a route value win over the body, runs the request's validator and calls the handler.

```ts
import { dispatchApi } from './runtime';
import { salesRoutes } from './Sales/api/SalesRoutes';
import { registerSalesApplication } from './Sales/application/SalesApplication';

const routes = salesRoutes(registerSalesApplication(unitOfWork, dispatcher));
const response = await dispatchApi(routes, { method: 'PUT', path: '/orders/42', body: {}, roles: ['admin'] });
```

`dispatchApi` is a reference dispatcher: it picks the most specific matching route, answers 401/403 for an `@auth` route without the role (TypeScript reads the `@auth` value as a role, where C# reads it as a policy name), 400 for an undecodable or invalid request or a violated precondition, and 404 for a missing aggregate or route. Any framework can mount the table instead (Express or Hono: register each route under its method, with `{token}` rewritten to `:token`).

### Java infrastructure (`--layers`)

The **Java** target honours the same selector (issue #1090, completed by #1726) and now emits the same family set as TypeScript and Python. Per bounded context with at least one entity-rooted aggregate it emits:

```bash
koine build templates/pizzeria --target java --out Generated --layers domain,infrastructure
```

- an `InMemory<Root>Repository` per aggregate root, implementing the repository contract over an injectable `koine.runtime.AggregateStore` (declarative finders become concrete in-memory queries);
- a concrete `UnitOfWork` — one repository field per root, defaulting to its in-memory repository — that is also the producer half of the transactional outbox: `enqueue` buffers an integration event and `saveChanges` flushes it to the outbox (only for a context that publishes);
- an `IntegrationEventDispatcher` draining the outbox — only for a publishing context;
- **validation + transaction pipeline behaviors** (`Behaviors.validationBehavior` / `transactionBehavior`), Java's idiom of a small `koine.runtime.PipelineBehavior` functional interface plus composable static factories, the analogue of the C# MediatR decorators;
- a **composition-root factory** — `<Context>Infrastructure.create()` — wiring every repository, the unit of work, and (for a publishing context) the outbox and its dispatcher in one call; a publishing context's `create` takes the `IntegrationEventHandler` to dispatch to, the one piece only the caller can supply.

The shared primitives (`AggregateStore`, `InMemoryStore`, `OutboxMessage`, `OutboxStore`, `InMemoryOutboxStore`, `IntegrationEventHandler`, `PipelineBehavior`, `Validator`, `ValidationError`) ship once into the `koine.runtime` package. Everything stays stdlib-only and dependency-free, and the layer is **off by default**, so an unconfigured Java emit is **byte-identical** to the domain-only output.

### Kotlin infrastructure (`--layers`)

The **Kotlin** target honours the same selector (issues #2211–#2213). `--target kotlin --layers domain,infrastructure` adds, per bounded context with at least one entity-rooted aggregate, a `<context>.infrastructure` package (`<base>.infrastructure.<context>` under `--layout layerFirst`):

- an `InMemory<Root>Repository` per aggregate root over an injectable `koine.runtime.AggregateStore` (declarative finders become in-memory queries; a `versioned` root's `update`/`remove` throw `ConcurrencyConflictException` when the stored version moved since this repository loaded it);
- an `InMemoryUnitOfWork` implementing the domain `UnitOfWork`, each repository a constructor property defaulting to its in-memory implementation; for a publishing context `enqueue` buffers an integration event and `saveChanges()` appends it to the outbox as an `OutboxMessage`;
- an `IntegrationEventDispatcher` whose `dispatchPending()` drains the outbox into a `koine.runtime.IntegrationEventHandler` (only for a publishing context);
- a `TransactionBehavior` that commits the unit of work after a successful handler, beside the runtime's `suspend` `PipelineBehavior` `fun interface`, `ValidationBehavior` and `pipeline(behaviors, handler)` composer;
- a `<Context>Infrastructure` composition root whose constructor takes every repository (and the outbox) with in-memory defaults, plus the `IntegrationEventHandler` for a publishing context, and exposes `unitOfWork`, `dispatcher` and `behaviors(vararg validators)`.

Everything is dependency-free and off by default, so an unconfigured Kotlin emit is byte-identical to the domain-only output.

### Java application layer (`--layers application`)

`--target java --layers application` (which implies `domain`, issue #2188) adds a `<context>.application` package per context (`<base>.application.<context>` under `--layout layerFirst`), stdlib-only and off by default:

- per aggregate command and factory, a `<Root><Behavior>Request` record, a `<Request>Validator` implementing `koine.runtime.Validator` (rules derived from the parameters' value-object invariants and the `requires` clauses that read only parameters), and a `<Root><Behavior>Handler` whose `handle(request)` loads the aggregate by id (or calls the factory), runs the behavior, saves it back, relays integration events to the unit of work's outbox, commits, and only then hands the recorded domain events to a `koine.runtime.DomainEventDispatcher`. It returns a `CompletableFuture` of the behavior's result (the created aggregate for a factory), and every failure arrives through it: a missing aggregate as `koine.runtime.AggregateNotFoundException`, a violated guard as `DomainException`. A versioned root is saved back with the version it was loaded at;
- a `<Query>QueryHandler` per query: a single-result query keyed by its read model's root identity loads and projects; any other shape throws `UnsupportedOperationException` until you implement it against a read store;
- a `<Service>Application` per service with use cases, failing until you bind it;
- a `<Context>Application` record whose static `create(unitOfWork, dispatcher)` wires every handler and validator — pass the infrastructure layer's `UnitOfWork` and a lambda as the dispatcher.

Two behaviors whose `<Root><Behavior>` names collide (`Order.placeLine` vs `OrderPlace.line`), or a name the context already declares, take a numeric suffix (`OrderPlaceLine2Handler`). A `module Application` keeps the `<context>.application` package, and the layer moves to `<context>.applicationlayer` (likewise for `api`/`realtime`).

### Java API and realtime layers (`--layers api,realtime`)

Both imply `application` (issues #2191, #2192) and stay framework-free, like the TypeScript layers — the generated Java still needs nothing beyond the JDK:

- **`api`** adds `<context>.api.<Context>Routes`, whose static `routes(app)` returns a `List<koine.runtime.KoineApi.Route>`: one per command, factory and query, with the verb, path and `@auth` role from `@route`/`@get`/…/`@auth` (or the convention). Each route decodes its request from the parsed JSON tree any JSON library produces (`Map`/`List`/`String`/`Number`/`Boolean`; route values win over the body), runs the request's validator and calls the handler. `KoineApi.dispatch(routes, call)` picks the most specific route, answers 401/403 for a missing role, 400 for an undecodable or invalid request or a violated guard, and 404 for a missing aggregate or an unknown route. Mount it on Spring, Javalin or the JDK's own `com.sun.net.httpserver` by building a `KoineApi.Call` from the request and writing the `Response` back.
- **`realtime`** adds `<context>.realtime`: a typed `<Context>RealtimeClient` contract, a `<Context>RealtimeHub` joining/leaving a connection to an aggregate group (`<Aggregate>:<id>`), and a `<Context>RealtimeBroadcaster` implementing `DomainEventDispatcher` — pass it to `<Context>Application.create` so every committed event carrying its root's identity is pushed to that group through your `koine.runtime.RealtimeTransport` (e.g. Spring STOMP's `convertAndSend`).

### Rust application layer (`--layers application`)

`--target rust --layers application` (which implies `domain`, issue #2164) adds a `crate::application::<context>` module per context (`src/application/<context>.rs`, beside `domain` under `--layout layerFirst`). It is dependency-free (no async runtime: you pick the executor) and off by default; the shared seams live once in `src/application/mod.rs`: a `Handler<R>` trait whose `handle` is a native `async fn` returning `Result<Output, Error>`, a `Validator<R>` trait, and a `DomainEventDispatcher<E>` trait that any `FnMut(&E)` closure implements.

- per aggregate command and factory, a `<Root><Behavior>Request` struct, a `<Request>Validator` (the `requires` clauses that read only the request; a value-object parameter's invariants already held when it was constructed), and a `<Root><Behavior>Handler` (for a command, when the repository exposes both `getById` and `update`) whose `handle` loads the aggregate from the unit of work (or calls the factory), runs the behavior, saves it back, commits, and only then hands the drained domain events to the dispatcher. Every failure is a `DomainError`: a missing aggregate is `DomainError::NotFound`, a violated guard its `InvariantViolation`, and a failed commit dispatches nothing. A factory handler yields the new aggregate's identity; integration events stay on the saved aggregate for an outbox to relay;
- a `<Query>QueryHandler` per query, implementing `Handler<Query>` (fallible and async, unlike the domain's synchronous `QueryHandler` seam): a single-result query keyed by its read model's root identity loads and projects; any other shape fails with `DomainError::Unimplemented` until you implement it against a read store;
- a `<Service>Application` implementing each service's use-case trait, failing with `DomainError::Unimplemented` until you bind it;
- a `<Context>Application` struct that owns your `UnitOfWork` implementation and the dispatcher: `SalesApplication::new(unit_of_work, |event: &DomainEvent| { … })`, then `app.order_place().handle(request).await`. Each accessor lends them to a fresh handler, so one request at a time holds the unit of work.

Two behaviors whose `<Root><Behavior>` names coincide (`Order.lineAdd` and `OrderLine.add`) keep apart with a numeric suffix (`OrderLineAdd2Handler`), as does an accessor that lands on another's name. In the flat layout, a context named `Application` keeps `src/application.rs` and the layer moves to `crate::application_layer`. The C#-only `--app-*` flags still turn the Rust application layer on, but change nothing else; `build` says so with a warning.

### Rust infrastructure layer (`--layers infrastructure`)

`--target rust --layers infrastructure` (issues #2169–#2171) implies `application`, whose handlers it decorates and wires, and adds a `crate::infrastructure::<context>` module per context with an aggregate. Like the other non-C# targets it is in-memory and std only (no ORM, no runtime); implement the domain's repository and `UnitOfWork` traits over your datastore to productionize.

- an `InMemory<Root>Repository` per aggregate implementing its repository trait. A finder filters by value equality on each parameter named and typed like a field of the root; any other parameter is ignored. A versioned root's `update` and `remove` check the stored version (`DomainError::ConcurrencyConflict` on a stale write) and `update` stores the next one;
- an `InMemory<Context>UnitOfWork` owning those repositories (public fields, so a test can inspect them). `commit` records the state that `Rollback::rollback` restores;
- the transactional outbox, for a context whose commands `publish` integration events: the repository takes them off each saved aggregate and `commit` writes them as `OutboxMessage` rows into the unit of work's `outbox`. `IntegrationEventDispatcher::new(handler).dispatch_pending(&mut outbox)` delivers the pending rows in commit order through an `IntegrationEventHandler` (any `FnMut(&OutboxMessage<E>) -> Result<(), String>` closure) and marks them processed; a failed delivery stays pending;
- `ValidationBehavior::new(validator, handler)`, which fails with `DomainError::Invalid` before the handler runs, and `TransactionBehavior::new(handler)`, which rolls the unit of work back when the handler fails (the handlers already commit on success). Both wrap any `Handler`;
- a `<context>_infrastructure()` composition root, the analogue of C#'s `Add<Context>Infrastructure`: `let mut app = sales_infrastructure(|event: &DomainEvent| { … });` wires the `<Context>Application` over a fresh in-memory unit of work.

### Emit a glossary

There are two ways to get a Markdown glossary. The `--glossary` flag writes one to a named file **independently** of `--target`/`--out`, so you can emit C# *and* a glossary in a single run:

```bash
koine build templates/pizzeria --out Generated --glossary pizzeria.glossary.md
# wrote glossary to pizzeria.glossary.md
# wrote 91 files to Generated
```

Alternatively, `--target glossary` makes the glossary the primary output (paired with `--out`). Either way the glossary is grouped by context (each heading shows its `version`), then by type, listing fields, derived fields, and business rules.

### Emit an OpenAPI spec

`--target openapi` projects the model's API surface as an [OpenAPI 3.1](https://spec.openapis.org/oas/v3.1.0) document — one `<Context>/openapi.yaml` per bounded context, so a multi-context model never collides on a single file:

```bash
koine build templates/starters/billing/billing.koi --target openapi --out ./api
# wrote 1 files to ./api
```

The output is deterministic (stable ordering, no timestamps) and self-contained. The mapping rules:

- **Schemas.** Value objects, read models, and enums become `components/schemas`. Primitives map to their JSON types (`Int` → `integer`/`int32`, `Decimal` → `number`, `Instant` → `string`/`date-time`, …); nested value objects / enums / read models become `$ref`s; `List`/`Set` become `array`s (a `Set` adds `uniqueItems`); `Map` becomes an object with `additionalProperties`; an optional member becomes an OpenAPI-3.1 `["…", "null"]` type union (a `$ref` is wrapped in `anyOf`). A smart enum lowers to a string `enum` of its member names. ID value objects inline as `string`/`uuid`.
- **Paths.** An entity **command** becomes a `POST` whose JSON request body is built from its parameters; a **`create` factory** becomes a `POST` the same way, with the created aggregate as its `200`; a **query** becomes a `GET` whose criteria become query `parameters` and whose `200` response references the result schema. Operation paths are kebab-cased. Any of the three annotated with [`@route`/a verb/`@auth`](/Koine/reference/application-cqrs/#159-api-annotations) overrides its path and verb key and gains a per-operation `security` requirement — the same derivation the C# `api` layer uses, so the spec and the endpoints never disagree.
- **Invariants.** Static value-object invariants lower, best-effort, to JSON-Schema validation keywords — `code.length <= 12` → `maxLength`, `amount >= 1` → `minimum`, `matches /…/` → `pattern`. Anything non-static (a guarded or transformed invariant) is silently dropped: the schema is an approximation of the model, never the reverse.

Set `KOINE_OPENAPI_VALIDATE` to have the test suite validate the emitted documents against the OpenAPI spec; absent a validator the conformance check is skipped. The supported validator is `openapi-spec-validator` on `PATH` (`swagger-cli validate` also works). `redocly lint` is run with the repository's `redocly.yaml`, which disables `no-empty-servers` and `security-defined`: Koine intentionally emits no `servers` block and no `components/securitySchemes`, since a model describes a bounded context's behavior rather than a deployment. Override the choice with `KOINE_OPENAPI_VALIDATOR`:

```bash
KOINE_OPENAPI_VALIDATE=1 KOINE_OPENAPI_VALIDATOR="openapi-spec-validator" \
  dotnet test --filter "FullyQualifiedName~R18OpenApiEmitterTests"
```

### `koine.config`

A `koine.config` file supplies defaults for the `build`/`watch` flags so you don't repeat `--target`/`--out` on every invocation. It is a tiny `key = value` format — one pair per line, `#` starts a comment:

```ini
# koine.config — build defaults for this domain model.
target = csharp
out = generated
```

**Discovery.** Unless you pass `--config <file>` explicitly, `build` and `watch` look for a file literally named `koine.config`, in order:

1. the directory of the input path (or the input directory itself, when you point the command at a folder), then
2. the current working directory.

The first one found wins; if none is found, no defaults are applied. A flag on the command line always overrides the config.

**Keys read today.** The flat keys `target` (`csharp`, `typescript`, `python`, `php`, `rust`, `java`, `glossary`, `docs`, or `openapi`) and `out` (the output directory) are honoured, plus these per-target keys:

- `targets.<target>.out` — a per-target output directory, overriding the flat `out` for just that target; the explicit `--out` flag still wins over both.
- `targets.csharp.layers` (e.g. `domain,infrastructure`) — the config equivalent of [`--layers`](#c-infrastructure-layer---layers), overridden by an explicit `--layers` flag.
- `targets.<target>.namespaces.<Context> = <value>` — remaps one bounded context's emitted namespace/module/package (C# namespace, TypeScript module path, Python/Rust/Kotlin/Java package, PHP namespace) for that target. `<Context>` must name a real context in the compiled model — it follows the same grammar-legal, ASCII-only identifier shape as every other Koine name (`context Foo { … }`), so a non-ASCII or misspelled key can never match one. A key that matches no context in the model is a silent no-op (it never remaps anything) and, since it's usually a typo, produces a build-time warning naming the offending key and target rather than failing silently.
- `targets.<target>.regexMatchTimeoutMs` (default `1000` for C#) — the per-call match-timeout budget in milliseconds for the [`matches`-invariant ReDoS guard](/Koine/reference/invariants/#bounded-evaluation-redos-hardening): set it tighter for hostile-input value objects or looser for an expensive pattern on trusted batch input. The neutral key reaches every code target, each honoring it as its runtime allows — C#, Python, Java and Kotlin **honor** it as a real per-call timeout, TypeScript **plumbs** it into the advisory `regexMatch` seam, PHP **substitutes** the PCRE-limit note (see the [per-target table](/Koine/reference/invariants/#bounded-evaluation-redos-hardening)). It must be a positive integer — `0` or a negative value is rejected at build time. For a single-invocation override without editing the config, use the [`--regex-match-timeout-ms <ms>` flag](#koine-build) — the flag wins over this key.
- `targets.csharp.regexMode` (`inline` | `sourceGenerated`, default `inline`) — selects how a `matches`-invariant regex guard is evaluated in emitted C#. The default (`inline`) emits the bounded `Regex.IsMatch(…)` call, byte-identical to the historical output. `sourceGenerated` opts in to the cached, allocation-free `[GeneratedRegex]` partial-method form (the .NET source generator), which compiles the pattern once ahead of time. Both modes carry the same pattern, `RegexOptions.None`, and match-timeout, so match behaviour is identical; only the evaluation strategy differs. Requires C# 11+/.NET 7+ (Koine targets `net10.0`, so it is always satisfied). An unrecognised value (e.g. a typo like `sourcegen`) is rejected at build time.
- `targets.csharp.layout` (`filePerType` | `layerFirst`, default `filePerType`) — the config equivalent of [`--layout`](#c-output-layout---layout). `layerFirst` groups the emitted C# by layer (`Domain/`, `Application/`, `Infrastructure/`, `Api/`) and gives each outer layer its own namespace segment. An unrecognised value is rejected at build time.
- `targets.csharp.archTest` (`true` | `false`, default `false`) — the config equivalent of [`--emit-arch-test`](#c-output-layout---layout): emits `Tests/LayerBoundaryTests.cs`. Requires `layout = layerFirst`.
- `targets.csharp.realtime.broadcastAll` (`true` | `false`, default `false`) — the config equivalent of [`--realtime-broadcast-all`](#realtime-layer---layers-realtime): the realtime layer sends an event that carries no identity of its aggregate root to every client instead of skipping it.

Every other key is **silently ignored**, which keeps the file forward-compatible — older tooling tolerates a newer config.

## `koine fmt`

Canonically formats `.koi` source. The formatter is a deterministic, **idempotent** token-stream reprinter: running it twice produces the same bytes as running it once. Point it at a file or a directory (every `.koi` underneath is formatted).

```bash
koine fmt templates/pizzeria
# formatted templates/pizzeria/menu.koi
# formatted 1 of 7 file(s)
```

| Flag | Default | What it does |
|------|---------|--------------|
| *(positional)* | — | The `.koi` file or directory to format. Required. |
| `--check` | off | **Verify only.** Writes nothing; reports each file that is not already formatted and exits non-zero if any need formatting. Use it in CI. |

Without `--check`, `fmt` rewrites each unformatted file in place and prints what it changed; files already in canonical form are left untouched (`OK: N file(s) already formatted`).

With `--check`, nothing is written. Each unformatted file is reported to stderr (`path: not formatted`); if any file would change, it prints an `error: N file(s) need formatting` message (telling you to run `koine fmt`) and exits `1`. A clean tree prints `OK: N file(s) already formatted` and exits `0` — drop it straight into a CI step.

### Exit codes

| Exit | Meaning |
|------|---------|
| `0` | Files formatted (or all already formatted; with `--check`, all already formatted). |
| `1` | Path not found, no `.koi` files found, a usage error — or, with `--check`, at least one file needs formatting. |

## `koine init`

Scaffolds a starter Koine project: a `domain.koi` model, a `koine.config` with build defaults, and a `README.md`. The scaffold builds end-to-end out of the box.

```bash
koine init my-domain
# initialized koine project in my-domain
#   domain.koi     starter model
#   koine.config   build defaults
#   README.md      project notes
# next: koine build my-domain/domain.koi
```

| Flag | Default | What it does |
|------|---------|--------------|
| *(positional)* | `.` | The target directory (created if missing). Defaults to the current directory. |
| `--force` | off | Overwrite existing scaffold files. Without it, `init` refuses if any of `domain.koi`, `koine.config`, or `README.md` already exist. |

Without `--force`, `init` will not clobber your work: if any scaffold file already exists it prints `error: refusing to overwrite existing file(s): … (use --force)` and exits `1`.

### Exit codes

| Exit | Meaning |
|------|---------|
| `0` | Project scaffolded. |
| `1` | A scaffold file already exists and `--force` was not given, or a usage error. |

## `koine watch`

Like `build`, but it stays running and **re-emits on every change**. It watches the input's directory (recursively) for `*.koi` edits, debounces a burst of saves, and runs a fresh build for each batch — fast feedback while you model. It accepts the same flags as `build` (`--target`, `--out`, `--config`); `--out` makes it re-emit C# on save, while omitting it gives you continuous validation.

```bash
koine watch templates/pizzeria --out demo/Pizzeria.Domain/Generated
# watching templates/pizzeria for *.koi changes — press Ctrl+C to stop
```

Press **Ctrl+C** to stop; `watch` unwinds cleanly and exits `0`. Like `build`, `--target`/`--out` fall back to a discovered (or `--config`) `koine.config` when omitted.

### Exit codes

| Exit | Meaning |
|------|---------|
| `0` | Stopped cleanly with Ctrl+C. |
| `1` | A usage error before the watch loop starts (e.g. missing path, unknown option). |

A failing build *within* a watch session prints its diagnostics but keeps watching — `watch` doesn't exit on a per-build error, so you fix and save again.

## `koine check`

Backward-compatibility gate. It compiles a **current** model and a **baseline** model, then reports every change to a *published* surface — and fails if any change is breaking. This is what you run in CI to stop a breaking change from shipping.

```bash
koine check <current-file-or-dir> --baseline <baseline-dir>
```

| Flag | Required | What it does |
|------|----------|--------------|
| *(positional)* | yes | The current model (file or dir). |
| `--baseline <dir>` | yes | The previously published model to compare against. |

"Published surfaces" means only the parts of the language other teams depend on: **integration events**, **shared-kernel types**, and **open-host value objects**. Internal refactors — renaming a private field, restructuring an aggregate's commands — are invisible to `check`. See [Versioning & evolution](/Koine/reference/versioning/) for what counts as published and which changes are breaking.

### A worked example

A complete before/after lives under [`examples/versioning/`](https://github.com/Atypical-Consulting/Koine/tree/dev/examples/versioning). The v2 contract adds an optional field (fine) and removes a published field (breaking):

```koine
context Sales version 2 {

  integration event OrderPlaced {
    orderId: OrderId
    total:   Decimal
    // coupon removed  -> BREAKING (PublishedFieldRemoved)
    @since(2) note: String?     // added optional field -> backward-compatible
  }

  publishes OrderPlaced
}
```

```bash
koine check examples/versioning/v2 --baseline examples/versioning/v1
# breaking KOI1511: field 'coupon' of published integration event 'OrderPlaced' was removed.
# non-breaking: field 'note' of published integration event 'OrderPlaced' was added.
# error: 1 breaking change(s) to published surfaces
```

Breaking changes print to stderr prefixed `breaking <CODE>:`; non-breaking changes print to stdout prefixed `non-breaking:`. The breaking-change codes live in the `KOI15xx` range (`PublishedTypeRemoved`, `PublishedFieldRemoved`, `PublishedFieldTypeChanged`, `PublishedFieldNowRequired`, `PublishedRequiredFieldAdded`).

### Exit codes

| Exit | Meaning |
|------|---------|
| `0` | No breaking changes. Prints `OK: no breaking changes to published surfaces`. |
| `1` | At least one breaking change — or either model failed to parse. |

Because a parse failure in *either* model also exits `1`, a green `koine check` proves both models compiled *and* the evolution is safe. Drop it straight into a CI step.

## `koine lsp`

Starts the Koine **Language Server** over stdio. It powers in-editor diagnostics, hover, and go-to-definition (including cross-file workspace navigation). You don't run it by hand — your editor's Koine extension launches `koine lsp` and speaks LSP to it over stdin/stdout. See the [editor tooling guide](/Koine/guides/editor-tooling/).

```bash
koine lsp   # blocks, reading LSP messages on stdin
```

## `koine collab-relay`

Runs the **WebSocket relay** a Koine Studio browser tab collaborates through. A browser tab cannot broker a
live co-editing session itself, so it needs something to dial: start the relay, then set Studio's
`collab.relayUrl` to the URL it prints, and share the session token Studio gives you
(`<relay url>#<secret>`). The desktop app does not need it — it brokers sessions itself.

```bash
koine collab-relay                         # loopback only: prints [koine-collab-relay] ws://127.0.0.1:<port>/collab
koine collab-relay --port 7420 --allowed-host relay.example --allowed-origin https://studio.example
                                           # behind a TLS-terminating proxy that serves wss://relay.example
koine collab-relay --host 0.0.0.0 --port 443 --cert relay.pfx --cert-password …   # serve wss:// directly
```

A relay reachable from the network must speak `wss://`: binding a non-loopback address without `--cert`
is refused. A loopback relay only answers loopback hosts and pages, which keeps other websites you visit
from opening sockets on it; behind a proxy, name the public host with `--allowed-host` and the page Studio
is served from with `--allowed-origin`. The relay reads every session it carries in the clear (models, names, cursors), so run it
somewhere you trust; anyone holding a session token can edit that model. The design and its threat model
are in [ADR 0028](https://github.com/Atypical-Consulting/Koine/blob/dev/adr/0028-browser-collaboration-over-a-websocket-relay-hosted-by-the-koine-cli.md).

## `koine --version`

Prints the compiler version and exits `0`. `-v` is an alias.

```bash
koine --version
# 1.0.0.0
```

## Diagnostics

Every diagnostic `build` (and the parse step of `check`) emits uses a single, **MSBuild- and Roslyn-parseable** format:

```
file:line:col: severity KOIxxxx: message
```

For example, a typo'd type name:

```bash
koine build templates/pizzeria
# menu.koi:14:18: error KOI0101: unknown type 'Currancy' — did you mean 'Currency'?
```

Three things make these diagnostics worth reading:

- **Stable codes.** Every diagnostic carries a `KOIxxxx` code that never changes and is never reused, so you can search, suppress, or document against it. Codes are grouped by area — `KOI00xx` syntax, `KOI01xx` declarations, `KOI02xx` expressions, `KOI12xx` application layer, `KOI15xx` versioning, and so on.
- **Multi-error recovery.** The compiler doesn't stop at the first error. It recovers and reports as many independent problems as it can in one run, so you fix a batch per build instead of one-at-a-time.
- **"Did you mean…?"** When a name doesn't resolve — an unknown type, field, member, or enum case — the compiler suggests the nearest declared name (`— did you mean 'Currency'?`) when there's a close match.

Diagnostics go to **stderr**; success messages (`OK: …`, `wrote N files to …`) go to **stdout**. Any error diagnostic makes `build` exit `1`.

### Constructs the target cannot emit (`KOI1701`)

Not every target emits every construct yet (see the [target feature matrix](/Koine/reference/target-feature-matrix/)). When the model uses one the chosen `--target` would leave out, such as a `spec` or a `versioned` aggregate on Rust, `build` reports a `KOI1701` warning at the construct's source line instead of dropping it silently. The same goes for a `--layers` value, the `layerFirst` layout, `--reference-only` or `--source-maps` the target cannot honour; those come from the command line, not the source, so they carry no line and only the config can silence them. The check runs whether or not `--out` is given. `--warnings-as-errors` promotes these warnings too; set `diagnostics.KOI1701` to `info` to keep them visible without failing such a build. To make the build fail on these, pass `--strict-target`, or set the code to `error` in `koine.config`:

```bash
koine build ordering.koi --target rust --strict-target
# ordering.koi:39:3: error KOI1701: The 'rust' target cannot emit the optimistic concurrency of versioned aggregate 'Sales' yet; it is left out of the generated code (see the target feature matrix).
```

## Exit codes, summarised

| Code | When |
|------|------|
| `0` | Success — model valid, files written, formatted (or already formatted), project scaffolded, no breaking changes, or `watch` stopped cleanly. |
| `1` | Usage error, file/path not found, a parse/validation error, an unknown command, a breaking change from `check`, a `--check` formatting failure, or `init` refusing to overwrite. |

## See also

- [Installation](/Koine/start/installation/) — building the CLI and wiring `koine build` into a `.csproj` via MSBuild.
- [Versioning & evolution](/Koine/reference/versioning/) — `version`, `@since`, and what `koine check` enforces.
- [Reading the generated C#](/Koine/start/reading-the-output/) — what `koine build` emits, file by file.
- [Editor tooling](/Koine/guides/editor-tooling/) — what `koine lsp` powers.
