# Decisions

Decisions made while building AZBStudio, newest section last. Each entry says what was chosen and why,
so later changes can tell what they would be undoing.

## Platform and structure

- **.NET 10 (LTS), C#, Avalonia 12.** One codebase for Windows, macOS and Linux with a native-feeling desktop UI.
  WinUI and MAUI were ruled out because they don't cover Linux.
- **CommunityToolkit.Mvvm** for view models (source-generated properties and commands). View models live in
  `AZBStudio.Core` with no Avalonia reference, so they are unit-tested without a UI.
- **Azure.Messaging.ServiceBus plus Azure.Identity** for messaging and administration. Azure profiles use either a
  connection string or Entra ID (interactive browser sign-in, or the Azure CLI login).
- **Projects:** Core (models, routing engine, view models), ServiceBus (SDK adapters), Emulator (Config.json and
  container control), App (Avalonia views), Tests.
- **Strict build:** TreatWarningsAsErrors, latest-recommended analyzers, central package management,
  `dotnet format --verify-no-changes` in CI.
- **Tests on xunit.v3** (Microsoft.Testing.Platform). CI runs on Windows, macOS and Linux.
- **MIT licence**, copyright held by continuum915.

## Product and UX

- **Routing first.** Every entity opens on a "Routing & send" tab. It shows what forwards in, where messages go
  (each subscription's filters and forward chain), dead-letter targets, and a local test message. Messages,
  dead letters and settings are secondary tabs.
- **No node graph in v1.** The namespace routing map is an indented list of topics, subscriptions and forward chains,
  plus a "Routing problems" list. It stays readable at 500+ entities, where a graph does not.
- **Test messages are evaluated locally.** A SQL filter tokenizer, parser and three-valued evaluator (with SET and
  REMOVE actions) and correlation filter matching explain why each subscription does or doesn't match. Nothing is
  sent until Send is pressed. Only auto-forwards count towards the 4-hop limit; loops and missing targets are flagged.
- **Test message input** is form fields by default with a "Paste JSON" mode, because pasting a real message is the
  most common way to reproduce a routing question.
- **Ctrl+K search** covers entity names, rule filter text and forward targets.
- **Follows the OS light/dark theme.**

## Data and safety

- **Per-profile SQLite cache.** The entity tree appears instantly from cache, then reconciles in the background.
  Removed entities stay visible greyed out, and a 7-day "Recently removed" filter offers one-click recreate from the
  cached settings. On the first load into an empty tree nothing is flagged "new", because everything would be.
- **Secrets never go in profiles.json.** They are kept in Windows Credential Manager, the macOS keychain or the Linux
  Secret Service (`secret-tool`). Without one, secrets stay in memory for the session and a warning is shown.
- **Read-only profiles** can browse and peek only: send, receive, settle, resubmit, purge and entity changes are
  disabled.
- **Destructive confirms name the entity and the profile.** On Azure profiles, purge and delete need the entity name
  typed; on the emulator a plain confirm is enough.
- **Receive locks are held until settled** (complete, abandon, dead-letter), so the user decides each message.
- **Resubmit** clones a message without its dead-letter reason. A dead-lettered subscription message is resubmitted
  to its topic, since subscriptions can't be sent to directly.
- **Purge uses receive-and-delete in batches of 500.** The SDK's batch delete isn't public in the version used.
- **Forwarded entities** (and dead-letter queues that forward) show a note instead of a message list. Service Bus
  refuses receivers on them and messages never stay there.
- **Editing an entity keeps settings the editor doesn't show**, and the rule editor syncs rules by name
  (add, update, delete) instead of recreating them.

## Emulator

- **The emulator is a first-class target.** A default "Local emulator" profile is created on first launch.
  Entity management uses the emulator's admin API (emulator 2.0+).
- **"Save to Config.json"** writes the live entities into the emulator's Config.json and keeps properties it doesn't
  manage. The first save keeps the original as `Config.json.baseline`; "Reset emulator" restores it and restarts the
  container.
- **Forward targets in Config.json are absolute** (`sb://<namespace>.servicebus.onebox.windows-int.net/<name>`).
  Found in live testing: with bare names the emulator starts, but its admin API returns 400 for those entities.
  The sample Config.json uses the absolute form and Save writes it; the app shows bare names in the UI.
- **Counts on the emulator come from peeking** (up to 5,000 per entity), because the emulator reports 0 for all
  runtime counts. Forwarding entities report 0, which is accurate.
- **Podman and Docker are both supported.** Restart and reset try `podman` first when it's installed, then `docker`;
  `AZBSTUDIO_CONTAINER_CLI` forces one. The compose file works with `podman compose` and `docker compose`.
  Verified with Podman 4.9 in the build sandbox.
- **Live integration tests** (`EmulatorIntegrationTests`) run only when `AZBSTUDIO_EMULATOR=1`, so CI and machines
  without an emulator stay green. They exercise list, send, peek, receive, settle, resubmit, purge, forward chains,
  create, update, delete, counts and container restart.
- **The emulator and SQL Server licence terms** were accepted only to test in the build sandbox. `emulator/.env` is
  gitignored and `.env.example` ships with `ACCEPT_EULA=N`, so each user accepts the terms themselves.

## MassTransit

- **A "MassTransit" body mode next to "Plain"** in the Routing & send panel. The user types only the payload; Send
  wraps it in MassTransit's JSON envelope (`messageId`, `correlationId` when set, `conversationId`, `sourceAddress`,
  `destinationAddress`, `messageType`, `message`, `sentTime`, `headers`, `host`) with content type
  `application/vnd.masstransit+json`, camelCase names as MassTransit's System.Text.Json serializer writes them.
  The Service Bus MessageId equals the envelope's `messageId`, as MassTransit sets it. Subject, CorrelationId and
  application properties stay on the transport message, so the local route test still applies.
- **Envelope addresses** are `sb://<namespace host>/<entity>`: the emulator host or the Azure namespace host.
  `sourceAddress` is `sb://<host>/azbstudio`, a sender name only; no response or fault address is set, so faults go
  to MassTransit's usual fault handling. `headers` is empty. `host` describes AZBStudio, as MassTransit describes the
  sending process.
- **Entities MassTransit created open in MassTransit mode** with the type they carry: a message topic's own type, or for
  a receive endpoint (or its error queue) the types its subscriptions deliver.
- **Message types come from three sources, most reliable first:** peeked messages (dead letters and error queues
  included; their payload becomes the template), topic names in MassTransit's default "Namespace/TypeName" form,
  and an optional contracts DLL. One list merges them per URN, keeping the most reliable source and borrowing a
  template from a weaker one. The list lives for the connection, and every peek in the app feeds it, as does each
  MassTransit send (so a hand-corrected type is offered next time).
- **"Find types in messages"** peeks up to 16 places, 25 messages each: the topic's subscriptions, the endpoint queues
  they forward to, those queues' dead letters, and their `_error` and `_skipped` queues. Entities that forward are
  skipped because they can't be read.
- **A template replaces the payload only when it's untouched** (empty, `{ }` or the last template applied). Otherwise
  a "Use template" offer appears, so typed work is never overwritten.
- **Topic-name mapping only follows the default formatter.** Kebab-case names drop the namespace and can't be mapped
  back to a type, and generic type names aren't guessed. The emulator lowercases entity names (found in live testing),
  so an all-lowercase "namespace/type" name still maps but is flagged: MassTransit matches types case-sensitively.
  A peeked message, a contracts DLL or a previous send supplies the real casing, which then replaces the guess.
- **Topology recognition:** a subscription on a message topic that forwards to a queue, or any subscription named
  after the queue it forwards to (MassTransit's endpoint subscriptions, allowing for its 50-character shortening), is a
  consumer subscription. `name_error` and `name_skipped` beside an existing queue are its error and skipped queues.
  A subscription forwarding one message topic to another is polymorphic publish. Routing cards, "What sends here",
  the routing map and a banner on each entity say what MassTransit role it has.
- **Error and skipped queues holding messages are routing problems** (warnings), like dead-letter build-up.
- **Contracts DLL inspection uses MetadataLoadContext** and never loads the assembly for execution: no module
  initialiser, static constructor or property getter runs. A test assembly with all three as tripwires proves it.
  Dependencies resolve from the DLL's folder and the .NET runtime folder; types that need a missing dependency are
  skipped with a warning. Public classes, records, structs and interfaces outside System, Microsoft and MassTransit
  namespaces count as messages; consumers, sagas and state machines (anything implementing a MassTransit interface),
  enums, attributes, exceptions, static classes and open generics don't.
- **JSON skeletons** use camelCase (or `[JsonPropertyName]`), skip `[JsonIgnore]`, write enums as their first name,
  Guids as the empty Guid, dates as the load time, numbers as 0, collections as a one-item array and dictionaries as
  `{}`. Interfaces include inherited properties. Self-references become null and nesting stops at 6 levels.
- **The contracts DLL is chosen per session**, not saved in the profile, because a build output path is machine
  specific and goes stale between builds.
- **MassTransit-aware peek:** an envelope is recognised by its content type, or by a body with a `messageType` URN
  list and a `message` object. The list shows the type name when there's no Subject, with an "MT" tag. The detail
  shows the payload (with "Show envelope" for the whole body) and a MassTransit section: type, other implemented types,
  fault (from `MT-Fault-*` headers), sent time, IDs, addresses, host and envelope headers. Older PascalCase envelopes
  are read too. XML and BSON envelopes aren't.
- **"Use as template"** on a peeked MassTransit message opens Routing & send in MassTransit mode with its type and
  payload. From an error or skipped queue it opens the receive endpoint instead, since that's where a retry goes.
- **The sample Config.json** has a MassTransit-shaped corner: `Sample.Contracts/OrderSubmitted` and
  `Sample.Contracts/PaymentCaptured` topics, `order-service` and `notification-service` endpoint queues fed by
  subscriptions named after them, and their `_error` / `_skipped` queues. `MassTransitEmulatorTests` sends, peeks,
  faults and dead-letters MassTransit messages against it.

## Process

- **One development branch.** The build environment allows pushing to a single branch, so milestones M1 to M4 and
  routing were stacked into one pull request instead of one per milestone.
- **Pull requests merge once CI is green on all three OSes**, without waiting for a manual review, as agreed with the
  repository owner.
- **No personal identifiers in the repository.** Commits, pull requests, code and docs carry no real names, emails,
  machine names or local paths; the only identity is the continuum915 account.
