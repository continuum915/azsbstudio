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

## Process

- **One development branch.** The build environment allows pushing to a single branch, so milestones M1 to M4 and
  routing were stacked into one pull request instead of one per milestone.
- **Pull requests merge once CI is green on all three OSes**, without waiting for a manual review, as agreed with the
  repository owner.
- **No personal identifiers in the repository.** Commits, pull requests, code and docs carry no real names, emails,
  machine names or local paths; the only identity is the continuum915 account.
