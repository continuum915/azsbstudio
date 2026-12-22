# AZBStudio

A fast, cross-platform desktop explorer for Azure Service Bus, built with .NET 10 and Avalonia 12.
It treats the local [Service Bus emulator](https://learn.microsoft.com/azure/service-bus-messaging/overview-emulator)
as a first-class target alongside Azure namespaces, and stays responsive on namespaces with 500+ queues and topics.

> Status: feature-complete for v1, covered by unit tests and by integration tests against a live emulator (see below). Not yet exercised against a real Azure namespace.

## Features

- Connection profiles for the local emulator and Azure (connection string or Entra ID), with secrets in the OS secret store.
- Instant entity tree from a per-profile SQLite cache, reconciled in the background; removed entities stay greyed out and a 7-day "Recently removed" filter offers one-click recreate.
- Search as you type (Ctrl+K) over names, rule filters and forward targets; live counts for visible rows only.
- Routing first: every entity opens on "Routing & send", showing what forwards into it, each subscription's filters and forward chain (up to the 4-hop limit, loops flagged), and dead-letter targets. A test message is evaluated locally against every SQL and correlation filter as you type ("Lands in 3 places", or why a subscription doesn't match), and Send sits in the same card.
- A namespace routing map with a "Routing problems" list: forwards to deleted entities, loops, subscriptions that can never receive, and dead-letter build-up.
- Peek, send, receive, resubmit and purge, including dead-letter queues.
- Dead-letter tools: resubmit checked messages, every dead letter at once, or after editing them (body and
  properties for one message; set or remove properties and change the subject on many). Delete chosen dead letters, and
  purge with a count in the confirmation and a Stop button. Destructive steps on Azure need the entity name typed.
- Message search: filter peeked messages by text, system or application property (`region=EU`, `total>300`,
  `-reason:TTL`), MassTransit type or body, across the loaded page or the whole queue ("Search all", up to 5,000), and
  export the matches (or checked messages) to JSON.
- Replay: resend a peeked message as it is, or "Edit and send" it from Routing & send.
- Saved send templates per entity and profile: save the send panel under a name and load it again later.
- Send many: send the message in the panel up to 100,000 times, at a rate you set or as fast as the namespace takes them,
  to test retries and concurrency. `{{$number}}` counts 1, 2, 3… and `{{$guid}}` is new in each. It keeps running while you
  open other entities, waits when the namespace is busy, and can be stopped and continued.
- Sessions: queues and subscriptions that require sessions list their session IDs, show one session's messages, lock a
  session to receive and settle from it, read, change or clear its stored state, and purge one session or all of them.
  Looking never locks a session.
- Deferred messages: find every message a consumer has deferred, then return it to the queue, dead-letter it or complete
  it, in session-enabled entities too. Move, resubmit and delete work on them as well.
- Live counts: a dashboard of active, dead-letter, scheduled and transfer dead-letter counts for every queue and
  subscription (and scheduled counts for topics on Azure), refreshed on a timer, with change since the last refresh, a
  sparkline and spikes highlighted. A scheduled count opens that entity's scheduled messages.
- Scheduled messages: "Send later" in the send panel (`+10m`, `14:30`, `tomorrow 09:00` or a date), and a Scheduled
  tab on queues and topics to list, cancel (checked, all, or by sequence number), reschedule, or edit and send a copy.
  Service Bus can't list a topic's scheduled messages, so a topic shows the ones scheduled from AZBStudio.
- Capture: record messages as they're sent, without taking them from their consumers. A topic is recorded completely
  through a temporary subscription (with an optional SQL filter) that's removed afterwards. A queue is best effort, by
  peeking, with a count of the messages it missed. Captures are kept on this computer until deleted, and can be
  searched, exported to JSON, or loaded into Routing & send.
- Live tail: "Watch live" on any queue, topic or subscription shows messages as they arrive, without taking them from
  their consumers or saving them. A queue that topics forward to is also watched at those topics, so messages show even
  when a consumer takes them at once, and a MassTransit endpoint shows what lands in its `_error` (with the exception)
  and `_skipped` queues. Filter, pause and export the list; it keeps running while you send from another entity.
- Import: send the messages in an exported or captured file to any queue or topic, for example to replay a production
  dead-letter queue on the emulator. "Import…" on an entity (or its right-click menu) picks the file, and the same dialog
  as Move or copy picks the target, message IDs and property changes. Files keep everything the producer set, property
  types and exact bodies included.
- Compare namespaces: pick two profiles, such as dev and prod, and see which queues, topics and subscriptions only one of
  them has, and which settings and rule filters differ. "Compare namespaces…" is in the profile menu. It only reads.
- MassTransit support: send in MassTransit mode (type the payload, the envelope is added), pick message types found in
  peeked messages, topic names or a contracts DLL (read as metadata only, never run), and peek MassTransit messages
  with their type, fault and payload unwrapped. Endpoint subscriptions and `_error` / `_skipped` queues are recognised
  in routing.
- Sidebar filter, saved per connection: entity types, MassTransit queue roles (endpoint, `_error`, `_skipped`, each
  Show, Hide or Only), forwarding and dead-letter state, include and exclude name patterns (`test-*`, or `re:` for a
  regular expression), and entities hidden from the right-click menu. Active filters show as removable pills; search
  and live counts follow the filter, while the routing map always shows everything.
- Sidebar tree for large namespaces: Topics and Queues sections, names grouped by shared prefix (split on `.` and `/`
  only), with each group's entity count and dead letters shown while it's closed. MassTransit `_error` and `_skipped`
  queues sit under their endpoint queue, which shows "N failed" when closed. Open groups are remembered per connection;
  "Flat list" switches back to one list of full names.
- Pinned queues and topics: right-click, "Pin to top" (or Ctrl+D) keeps an entity in a section above the rest, in the tree
  and the flat list, with its subscriptions or `_error` queue under it. Saved per connection.
- Create, edit and delete queues, topics, subscriptions and rules, on the emulator too (admin API in emulator 2.0+), with "Save to Config.json" so emulator changes survive restarts.

## Solution layout

| Project | Purpose |
| --- | --- |
| `src/AZBStudio.App` | Avalonia views, styles, startup and dependency injection |
| `src/AZBStudio.Core` | View models, entity index and search, routing engine (SQL filter evaluator, forward chains, route test), profile model, service interfaces. No Avalonia or Azure references |
| `src/AZBStudio.ServiceBus` | Azure SDK adapters (`IEntityManager`, `IMessageService`, connections) |
| `src/AZBStudio.Emulator` | Emulator `Config.json` reader and writer, container restart, health check |
| `tests/AZBStudio.Tests` | Unit tests (xUnit v3) |

Package versions live in `Directory.Packages.props`.

## Install

Installers are on the [releases page](https://github.com/continuum915/azsbstudio/releases). .NET is included.

| System | File |
| --- | --- |
| Windows (x64) | `AZBStudio-win-Setup.exe` installs for your account without admin rights. `AZBStudio-win-Portable.zip` runs from any folder. |
| Linux (x64) | `AZBStudio.AppImage`: make it executable and run it |
| macOS (Apple silicon) | `AZBStudio-osx-Setup.pkg`, or `AZBStudio-osx-Portable.zip` |

The installers aren't code-signed yet. Windows SmartScreen shows "Windows protected your PC": choose More info, then
Run anyway. macOS blocks the first launch until you allow it in System Settings, Privacy & Security.

An installed copy looks for a new version on GitHub when it opens and every six hours, downloads it, and offers "Restart
to update" in the status bar. Otherwise it's installed the next time you open the app. Click the version number there to
check by hand or turn the automatic checks off. `AZBStudio --update` updates without opening a window. Uninstalling
keeps your profiles and settings.

## Build and run

Requires the .NET 10 SDK.

```sh
dotnet build
dotnet test
dotnet run --project src/AZBStudio.App
```

On first launch the app adds a "Local emulator" profile pointing at `localhost` with the emulator's default key.
Profiles are stored in `AZBStudio/profiles.json` under your app-data folder.

### Secrets

Keys and connection strings never go into `profiles.json`. They are kept in the OS secret store:
Windows Credential Manager, the macOS login keychain, or the Linux Secret Service through `secret-tool`
(install `libsecret-tools`). Without one, AZBStudio keeps secrets in memory and shows a warning.

### Keys and roles with few rights

Listing entities, counts and settings need a SAS key with Manage, or the Azure Service Bus Data Owner role. With less than
that (a Listen or Send key, a key for one entity, or the Data Receiver or Data Sender role) AZBStudio still connects:
use "Add by name…" to add the queues, topics and subscriptions you work with.

### Diagnostic log

"Open log" in the status bar opens `AZBStudio/logs/azbstudio.log` in your app-data folder. It holds no keys, tokens or
message bodies, but does name your profiles, namespace and entities, so look through it before sharing it.

## Local emulator

`emulator/` has a compose file for the Service Bus emulator and SQL Server, plus a `Config.json`
with a small routing topology (a fan-out topic, forwarding queues and dead-letter targets) and a MassTransit-shaped
corner (message-type topics, endpoint queues fed by subscriptions, and `_error` / `_skipped` queues). The emulator
lowercases entity names, so topic-derived MassTransit types are flagged until a message or contracts DLL confirms their casing.
It works with Podman and Docker:

```sh
cd emulator
cp .env.example .env   # read the licence terms, then set ACCEPT_EULA=Y and a SQL password
podman compose up -d   # or: docker compose up -d
```

The default "Local emulator" profile connects to it as is (messaging on 5672, admin API on 5300).

Restart and Reset in the app run `podman restart` when Podman is installed and fall back to `docker restart`.
Set `AZBSTUDIO_CONTAINER_CLI` to force one (for example `docker`).

Forward targets in the emulator's `Config.json` must be absolute addresses such as
`sb://sbemulatorns.servicebus.onebox.windows-int.net/orders`. With a bare name the emulator starts, but its admin API
fails for that entity. "Save to Config.json" writes the absolute form.

### Integration tests

With the emulator running from `emulator/` (the stock `Config.json`), run:

```sh
AZBSTUDIO_EMULATOR=1 dotnet test --project tests/AZBStudio.Tests -- --filter-class "*Emulator*"
```

They send, peek, receive, settle, resubmit and purge real messages, follow the sample forward chain, create and delete
entities, and restart the container. `MassTransitEmulatorTests` send MassTransit messages through the sample's
message topics to both endpoints, and read a faulted message from an error queue and a dead-lettered one.
`DeadLetterEmulatorTests` dead-letter 300 messages on a queue of their own and check edited and bulk resubmit,
selected delete, search, export, resend and the live counts dashboard. `SessionEmulatorTests` create a session-enabled
queue and subscription and check listing, locking, settling, state and purge. `LiveTailEmulatorTests` watch an endpoint queue while a
consumer empties it. `ImportEmulatorTests` export from one queue
and import into another. `BulkSendEmulatorTests` send one message
370 times and check that each arrives once. Without `AZBSTUDIO_EMULATOR=1` they are skipped.

## Releasing

1. Push a tag with the new version, such as `v1.2.0` (or `v1.2.0-beta.1` for a pre-release, which isn't offered as an update).
2. The Release workflow builds each installer, installs an older version, updates it to the new one, and puts the
   files in a draft release. macOS is added when its machine is done.
3. Check the draft and its notes, then publish it. That's when installed copies start to see it.

`packaging/pack.sh 1.2.0 win-x64 out` makes the same installer on your own computer, on the system it's for. To try an
update without a release, set `AZBSTUDIO_UPDATE_SOURCE` to that output folder and open an older installed version.

Design decisions are recorded in [docs/decisions.md](docs/decisions.md).

## License

[MIT](LICENSE)
