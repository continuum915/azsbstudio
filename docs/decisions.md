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

## Dead letters, search, live counts and templates

- **Resubmit has three forms on the Dead-letter tab:** the checked messages as they are, "Edit and resubmit", and
  "Resubmit all". Copies are sent before the originals are completed, so a failure part-way can leave a duplicate but
  never loses a message. Sends are batched.
- **Edit and resubmit, one message:** the dialog shows every field (body, subject, IDs, content type, application
  properties) and only what changed is applied. An edited property keeps its type (a string stays a string, a number a
  number); a new one is typed like the send panel's (numbers and true/false become numbers and booleans). A body that
  claims to be JSON but doesn't parse gets a warning, not a block. Binary bodies are sent unchanged.
- **Edit and resubmit, several messages:** set or overwrite properties, remove properties by name, and replace the
  subject, correlation ID, session ID or content type; blank fields keep each message's own value. Bodies can't be
  changed in bulk, because one body for many different messages is almost never what's wanted.
- **The editor is the confirmation** for edited resubmits, so it names the target and the profile.
- **Duplicate detection:** when the target (the queue, or a subscription's topic) has duplicate detection on, resubmit
  and resend give each copy a new MessageId, and the confirmation says so. Otherwise a copy sent within the detection
  window would be silently dropped. Without duplicate detection the MessageId is kept, so consumers that de-duplicate
  still can. The editor has a checkbox to choose either way.
- **Resubmit all reads up to 5,000 dead letters per run** (peeked first, then moved by sequence number), so copies that
  fail again and land back in the dead-letter queue are never chased round in a loop. On Azure it needs the entity name
  typed, like purge.
- **Finding chosen messages:** the service receives with a lock and keeps the ones it doesn't want locked while it
  carries on, then abandons them at the end. Abandoning straight away (the old behaviour) makes them available again
  at once, so the next receive can return the same first batch and a message further back is never reached. An
  emulator test resubmits two messages beyond the first 250 of 300. The scan stops after three quiet 5-second rounds,
  because the emulator can pause several seconds between batches (seen in live testing: with 2-second rounds, "Resubmit
  all" sometimes moved only the first few).
- **Selective delete and resubmit only work on dead-letter queues.** Skipping a message abandons it, which raises its
  delivery count; on an active queue that could dead-letter messages nobody chose. Active queues keep receive-and-lock
  with per-message settle, and purge.
- **Delete checked dead letters** needs the entity name typed on Azure, like purge. Purge now says roughly how many
  messages it will delete (from the counts) and can be stopped part-way; what's deleted stays deleted.
- **Checkboxes are on both tabs**, for export and resend; resubmit and delete stay on the Dead-letter tab.
- **Search syntax:** words match anywhere (body, subject, IDs, MassTransit type, property names and values);
  `field:text` contains, `field=value` equals, `!= > >= < <=` compare as numbers or dates when both sides parse; `-term`
  excludes; quotes make a phrase plain text. Fields are subject, id, correlation, session, contenttype, reason,
  description, type, body, seq, deliveries and enqueued; any other name is an application property, and `name:` means
  it's present. Matching ignores case. A MassTransit type matches its short name, full name or URN. A type picker lists
  the MassTransit types among the loaded messages.
- **Search filters what's loaded;** "Search all" peeks the whole queue (up to 5,000 messages) so the filter covers it.
  Rows the filter hides are unchecked, so bulk actions only ever touch what's on screen.
- **Export writes one JSON document:** entity, sub-queue, time, the filter used, and each message's system properties,
  application properties and body. A JSON body is embedded as JSON, text as a string, anything else as base64.
  MassTransit messages also get their `messageType`. It exports the checked messages, or else everything the filter
  shows.
- **Resend sends a copy and leaves the original.** A subscription's messages go to its topic (every matching
  subscription gets one), as resubmit does. It keeps what resubmit keeps (see "Moving and copying messages"); the
  schedule and the dead-letter reason are dropped.
- **"Edit and send"** opens Routing & send with the message loaded: MassTransit messages in MassTransit mode with their
  type and payload (from an error queue, on its endpoint), anything else in plain mode with body and properties. It
  replaces the separate "Use as template" button.
- **Live counts is its own page** (top bar, next to the routing map), covering every queue and subscription. Topics have
  no counts of their own and aren't listed.
- **Refresh interval** is 10 s on Azure and 15 s on the emulator by default (5 s to 1 min selectable), because the
  emulator counts by peeking. Counts are fetched 8 entities at a time, one failing entity shows an error on its row
  without stopping the rest, and refreshing pauses while the window isn't focused, like the sidebar counts.
- **Spikes:** any rise in dead letters since the last refresh, or an active count that rises by at least 10 and by at
  least half of what it was. A spike stays highlighted for three refreshes and sorts to the top whatever the sort, so it
  doesn't scroll out of sight. The first refresh has nothing to compare with, so it never shows a spike.
- **History** is the last 30 refreshes per entity, drawn as active and dead-letter sparklines on one scale. It lives
  only while the page is open; nothing is stored.
- **The sidebar takes the dashboard's counts** after each refresh, so the two never disagree.
- **Send templates are saved per profile and per send target** (a subscription's templates are its topic's, since
  that's where its Send goes). A template holds everything in the send panel: fields or pasted JSON, properties,
  plain or MassTransit mode, message type and body. Saving a name that exists (ignoring case) replaces it.
- **Templates live in `templates.json`** in the app-data folder, written through a temp file. A damaged file is moved
  aside as `templates.json.bad` rather than blocking the send panel. Deleting a profile deletes its templates.

## Scheduled messages

- **Queues are listed by peeking.** Peek returns scheduled messages with their state, so the Scheduled tab reads the
  queue through (up to 5,000 messages, like "Search all") and keeps the ones still waiting, soonest first.
- **"Still waiting" means scheduled state and a time in the future.** The emulator leaves a message marked scheduled
  after it has been enqueued (seen in testing), so the time decides. The emulator's peek-based counts use the same rule
  and now report scheduled messages separately from active ones.
- **Topics use a local log.** Service Bus holds a topic's scheduled messages on the topic, where nothing can peek them
  (subscriptions only see them once they're enqueued, confirmed on the emulator). So every send scheduled from
  AZBStudio is noted in `scheduled.json` in the app-data folder (per profile and target: sequence number, time,
  subject, message ID, MassTransit type and the start of the body), and a topic's Scheduled tab lists those. Entries
  are forgotten once their time passes or they're cancelled, a damaged file is set aside as `scheduled.json.bad`, and
  deleting a profile deletes its entries. "Cancel by sequence number" covers anything scheduled elsewhere, and the tab
  says plainly that the list may be incomplete, with Service Bus's own count on Azure.
- **Subscriptions have no Scheduled tab.** Their send panel schedules on the topic, says so in the preview, and "View
  scheduled" opens the topic. On the dashboard a subscription's scheduled count shows "–".
- **"Send later" box:** a delay (`+10m`, `1h30m`, `in 2 hours`, `2d`), a time (`14:30`; tomorrow if it has passed),
  `today` or `tomorrow` with a time, a local date and time, or an ISO time with an offset. Local times use the
  computer's time zone; a time the clocks skip is refused, and one that happens twice takes the first. A delay counts
  from the moment Schedule is pressed, not when it was typed. Quick picks: +1m, +15m, +1h, +1d, tomorrow 09:00.
- **Templates don't keep the schedule.** A template is what to send; when is decided each time.
- **Cancelling** confirms with the entity and profile, and "Cancel all" on Azure needs the entity name typed, like
  purge. The emulator never reports a sequence number it couldn't find, so on queues the list is read again afterwards
  and anything still there counts as not cancelled. Read-only profiles can list but not cancel or reschedule.
- **Reschedule** schedules a copy for the new time first, then cancels the original, so a failure part-way leaves two
  rather than none. The copy gets a new message ID when duplicate detection is on, as resubmit does. Topic entries have
  no body to copy, so only queues can be rescheduled.
- **"Edit and send" from the Scheduled tab** loads the message with "Send later" set to its time; the original stays
  scheduled until it's cancelled. The Messages tab tags peeked scheduled messages with their time.
- **Dashboard:** topics are listed on Azure for their scheduled count (active and dead-letter show "–"), a non-zero
  scheduled count links to that entity's Scheduled tab, and there is a "Most scheduled" sort. On the emulator topics
  are left out, because it reports no counts and a topic's scheduled messages can't be peeked.

## Sidebar filter

- **Filters, not just hiding.** A first version only hid entities; filters also answer "show me only the error
  queues". One `EntityViewFilter` per connection covers types (topics, subscriptions, queues), queue roles, state
  (forwarding, has dead-letters), include and exclude name patterns, and entities hidden one by one.
- **Queue roles** come from the name: `name_error` and `name_skipped` are MassTransit's error and skipped queues, the
  rest are endpoints. No endpoint has to exist, so orphaned error queues count too. Each role is Show, Hide or Only.
  "Only" on any role lists just the queues in those roles, with no topics or subscriptions.
- **Chips are shortcuts** that set the filter's types and state, keeping roles, names and hidden entities. A chip is
  highlighted only while the filter matches it. "Recently removed" stays a separate view.
- **Saved per connection** in `view-filters.json` beside `profiles.json`, keyed by profile id rather than stored on the
  profile, so editing a profile can't drop it. Deleting a profile deletes its filter. Nothing changes in the namespace.
- **Patterns** match the whole name, ignoring case, with `*` and `?` wildcards; a subscription also matches on its full
  path (`orders/subscriptions/*`). `re:` makes the rest a regular expression (unanchored, 100 ms timeout); an invalid
  one matches nothing and is named in the panel. Lines starting with `#` are ignored. Pattern boxes apply on a button,
  not per keystroke, so a half-typed pattern doesn't empty the list.
- **What follows the filter:** the sidebar, search and live counts. Search stays inside the filter and offers "N more
  matches filtered out" to show the rest. Live counts skip the dead-letter state filter, since the dashboard sorts and
  hides empty rows itself. **The routing map ignores the filter**, problem badge included, so routing is always complete.
- **Readable tree:** a topic that's filtered out but has subscriptions that pass is listed greyed, so they have a parent.
- **Following a link to a filtered-out entity** lists it once, tagged "filtered out", without changing the filter.
- **Hidden entities** (right-click Hide) leave every list until "Show hidden" brings them back dimmed. Hiding a topic
  hides its subscriptions. The context menu belongs to the list, not each row, so scrolling long lists stays cheap.

## Sidebar tree

- **Grouping is automatic, from names.** Split only on `.` and `/` (never `_` or `-`, which join words in MassTransit
  names). A group exists only where 2 or more names share it, and a chain of groups each holding just one more group
  merges into one row (`workqueues.v1.salesorders.jobs`), so the tree stays shallow. Topics and queues are separate
  sections because their names follow different patterns.
- **Error and skipped queues nest under their endpoint** when it exists; when the filter leaves the endpoint out it is
  shown greyed and open, so its `_error` queue still has a parent. Collapsed, the endpoint shows "N failed" from the
  active counts of those queues.
- **Group totals use the counts loaded so far** (rows seen on screen, or a live counts refresh). Fetching every
  entity's count just to fill closed groups would cost one request per entity.
- **Search and state filters keep the tree**, opening every group that holds a match; closing one by hand lasts until
  the search or filter changes. Clearing the search brings back the groups you had open.
- **Still one flat, virtualized list underneath**: groups are rows with an indent, so scrolling stays as fast as before.
  Tree is the default for every profile; "Flat list" gives back the old list, and the choice is saved per profile.

## Pinned entities

- **A pinned queue or topic moves to the Pinned section** rather than being listed twice, so there's one row to select and
  one place its counts show. A topic brings its subscriptions and an endpoint its `_error` and `_skipped` queues. One of
  those queues can be pinned by itself; subscriptions can't, since they're one click away under a pinned topic.
- **The label is the last two parts of the name** (`jobs.icreatejobticket`), and more when two pins would look the same.
  Versions such as `v1` don't count as a part. The full name is in the tooltip: names here share long prefixes, so
  showing it would put the part that matters out of view.
- **The filter and search apply to pins too.** A pin that ignored them would show up under "only error queues".
- **Saved with the sidebar layout** in `sidebar-layouts.json`. A pin outlives its entity, so one that's deleted and
  recreated is pinned again.
- **Pinning keeps your place:** the open entity stays open, with anything typed in it, and the list doesn't scroll.

## Capture

- **Topics are recorded through a temporary subscription** (`azbstudio-capture-…`), which gets its own copy of every
  message, so other subscriptions aren't affected. It needs Manage permission, so it's off on read-only profiles. Its
  messages do count towards the topic's size until they're read, which is why they're read straight away.
- **The subscription can't outlive the capture for long.** Stopping, switching profile and closing the window all
  delete it. If the app is killed, Azure deletes it after 10 minutes idle (peeks and receives count as use, even empty
  ones), and its messages expire after an hour. The emulator ignores the idle setting (found in live testing), so the
  capture file also names the subscription and the app removes a leftover the next time it connects, unless another
  running copy of the app is still recording to that file. It's never written to the emulator's Config.json.
- **Saved, then completed.** A crash part-way repeats a message rather than losing it. Stop lets the current receive
  finish, then peeks what's left before deleting the subscription. (A receive isn't enough: the emulator can pause for
  seconds and return nothing while messages wait.)
- **Queues are best effort**, because Service Bus has no way to copy a queue's messages. The queue is peeked from the
  last sequence number seen (twice a second by default). Nothing is locked and no delivery count changes. Peek also
  returns messages a consumer has locked, so only those consumed between two checks are missed.
- **Missed messages are counted.** Sequence numbers in a queue have no gaps, so a jump tells how many went by. It's
  shown as "about", since a cancelled scheduled message leaves a gap too, and a miss only shows once a newer message
  is seen.
- **Partitioned queues are refused.** Each partition numbers its messages separately, so following one number would
  skip messages without any sign of it. Queues that forward are refused as well, with the target to capture instead.
- **A queue capture starts at the end of the queue**, found by halving the range of sequence numbers with single-message
  peeks, so a long backlog isn't read first.
- **A dropped connection is retried**, up to 30 seconds apart. If the temporary subscription is gone by then (a laptop
  that slept), it's added again and the capture notes the period it has nothing for.
- **Captures are saved on this computer**, one JSON-lines file each under `captures/` in the app-data folder, written
  as messages arrive. The point is to have a record when something goes wrong, so it has to survive a crash. Files hold
  full message bodies, are readable only by the user on macOS and Linux, and stay until the capture or its profile is
  deleted. Properties keep their types.
- **Limits:** 20,000 messages or 256 MB per capture; then it stops and says so.

## Live tail

- **Built on capture sessions**, with nothing saved. Live answers "what's arriving now" on the entity's own tab; Capture
  keeps a record. A tail writes one small file, naming its temporary subscription, so a leftover is removed on the next
  connect after a crash. The file goes when the tail stops.
- **A queue is also watched at the topics that feed it.** A running consumer empties a queue between two peeks, which is
  exactly when a tail is wanted, so peeking alone would show almost nothing. Each subscription that forwards to the
  queue gets a temporary copy with the same rules and actions, read fresh when the tail starts. The copy never
  forwards, which would deliver everything twice. Up to 25 are copied, and it can be turned off.
- **One message, one row.** A message seen at a topic and again in the queue is matched by message ID, once per sighting,
  so a redelivery still gets its own row. "About N more went through" subtracts the ones the topics showed.
- **`_error` and `_skipped` are part of an endpoint's tail**, peeked once a second (nothing leaves them unasked).
- **A subscription is watched through a copy with its rules**, because most forward and so can't be peeked. On a read-only
  profile nothing is added: queues and non-forwarding subscriptions are peeked, and topics can't be watched.
- **Opening the tab doesn't start it**, since starting can add subscriptions.
- **The newest 2,000 messages (or 64 MB) are kept.** A tail runs until it's stopped or the connection closes. "Watching
  live" in the status bar lists the running ones.
- **Request limits:** peeks and receives go over the messaging connection, not the paced management requests, and back
  off when Azure throttles them. Adding and removing the subscriptions is paced.

## Send templates: defaults and placeholders

- **One default template per entity, applied automatically.** Marking a saved template "default" makes the send panel
  load it whenever it opens for that entity (per profile, like the templates themselves). It doesn't replace a message
  that arrived another way first (Edit and send, Use as template). Without a default the panel opens as before.
- **Placeholders are `{{name}}` or `{{name:default}}`**, anywhere in the body, subject, IDs or property values (or the
  JSON box in Paste JSON mode). Filling is plain text replacement, so `"qty": {{qty}}` gives a JSON number. Each name
  gets one box under the body; Send stays off until every name without a default has a value.
- **The panel keeps the tokens; filling happens at send time.** Sending the same template again with new values
  needs no reload, the route test and envelope preview use the filled values, and "Save as…" keeps the tokens.
- **Built-ins** (`$guid`, `$now`, `$utcNow`, `$today`, `$unix`) are new for each message and the same everywhere
  within one. An unknown `$name` blocks Send rather than going out literally.
- **Cross-profile templates were left out for now**; templates stay tied to one connection profile.

## Process

- **One development branch.** The build environment allows pushing to a single branch, so milestones M1 to M4 and
  routing were stacked into one pull request instead of one per milestone.
- **Pull requests merge once CI is green on all three OSes**, without waiting for a manual review, as agreed with the
  repository owner.
- **No personal identifiers in the repository.** Commits, pull requests, code and docs carry no real names, emails,
  machine names or local paths; the only identity is the continuum915 account.

## Moving and copying messages

- **One engine for resubmit, resend, move and copy.** `MoveAsync` finds messages with the locking scan resubmit
  used and sends them to any queue or topic; `CopyAsync` sends copies of already-loaded rows. Resubmit is a move
  whose target is the source (a subscription's topic), resend a copy to the same place.
- **Copy first, in batches of 100.** Each batch's copies are sent, and only once the broker accepts them are the
  originals completed. 100 keeps a send and its completes well inside a message lock. Stop is checked between
  batches only: once a batch is sent its originals are always completed, so a stop never leaves a batch in both
  places. A stopped run reports what it moved instead of just "Stopped."
- **Failures are sorted.** An error about the target (missing, disabled, no rights, quota, busy, or anything
  unrecognised) stops the run with the originals released, so nothing is lost or duplicated. An error about a message
  (too large, invalid for the target) retries that batch one message at a time, reports the bad ones and carries on.
  A send split over several broker batches that fails part-way counts what went as sent. A complete that fails after
  its copy was sent (usually a lost lock) is reported as "in both places".
- **What a copy keeps:** body, message ID, correlation ID, session ID, subject, content type, reply-to, reply-to
  session ID, To, time to live and application properties (types kept). It drops the dead-letter reason and
  description, the schedule (a dead letter's is in the past), and the partition key when there's no session ID
  (the source's key means nothing on the target). MassTransit's fault headers (`MT-Fault-*`, `MT-Reason`,
  `MT-Redelivery-Count`) are dropped when asked, so a retried message starts afresh.
- **The SDK-free `TransferRunner`** holds the batch logic, so failed sends, partial sends, lost locks and stops are
  unit-tested without a broker.
- **A scan doesn't call messages gone while peek still sees them.** After three quiet rounds it peeks for the ones
  still wanted; if any are there (typically released moments ago by an earlier scan and not handed out again yet), it
  keeps waiting, up to about a minute more. Seen as an intermittent "found 0" in the dead-letter emulator test when a
  delete followed a resubmit straight away.
- **One "Move or copy" dialog** on the Messages and Dead-letter tabs and in the detail pane, for the checked messages
  or the selected one. It lists every queue and topic (subscriptions can't be sent to), with suggestions first: an
  error or skipped queue's endpoint, a subscription's topic and the endpoint it delivers to, and for dead letters the
  entity they came from. Each target shows what matters: sessions, duplicate detection, partitioning, forwarding,
  status and MassTransit role. The dialog is the confirmation; a move of more than 100 on Azure also needs the source
  name typed, like purge.
- **Move is the default from dead-letter, `_error` and `_skipped` queues, copy everywhere else.** Dropping MassTransit
  fault headers is on by default from an `_error` queue and offered whenever the messages carry them.
- **Moving out of active queues is allowed now**, which is what makes `_error` queues workable. The scan adds a
  delivery to unchosen messages ahead of the chosen ones, so the dialog counts them from the loaded list and refuses
  the move if any would reach the queue's max delivery count. Outside `_error` and `_skipped` queues it warns that a
  running consumer may hold messages, which are then reported as not found.
- **Message IDs:** new IDs by default only when the target is where the messages came from and it has duplicate
  detection. A different target has never seen the IDs, so keeping them is safe, and with duplicate detection there
  it makes a repeated move harmless. Changing the box by hand sticks when another target is picked.
- **Refused up front:** a disabled or send-disabled target, a move into the queue the messages are already in, a
  session target when some messages have no session ID (Edit properties can set one), and moving out of a
  session-enabled active queue (copy works; its dead letters move fine). Scheduled messages are left out of a move
  with a note; a copy includes them. Deferred messages move (see "Deferred messages").
- **After a run** the status line says how many arrived and why the rest didn't, and the messages left behind (or in
  both places) stay checked with a tag giving the reason.
- **"Move all…"** reads the whole sub-queue first (up to 5,000, like Resubmit all) and opens the same dialog with
  every message chosen. It's on the Dead-letter tab, on MassTransit error and skipped queues, and in the sidebar's
  right-click menu as "Move dead letters to…" (queues and subscriptions) and "Move all to…" (error and skipped
  queues), which open the tab and run it there. Recent targets per profile were left out for now; suggestions cover
  the usual cases.

## Sessions

- **Looking never locks a session.** Session IDs come from the SDK's `GetMessageSessionsAsync` (7.21+), and messages from
  the ordinary peek, which works on session-enabled entities. Peeking a single session through the SDK means accepting
  it, which would stall its consumer, so a picked session is found by reading on past other sessions' messages. That's
  slower for a session deep in a large queue; Stop ends it.
- **The list holds sessions with messages or stored state**, up to 1,000; "Enter ID" opens any other. If listing fails,
  the IDs seen in peeked messages are offered instead.
- **Receiving holds one session at a time.** With no session picked it takes the next one the broker offers, waiting 5
  seconds. The bar shows who is held and until when, with Renew and Release. The lock isn't renewed by itself, so a
  forgotten session goes back to its consumers. Receiving again releases first, so unsettled messages come round again
  in order.
- **State needs the session's lock**, so reading it takes the lock for a moment and is off on read-only profiles. A save
  or clear is refused if the state changed since it was read. Text state is shown exactly as stored; binary state can be
  cleared but not edited.
- **Purge goes session by session**, eight at a time, skipping (and counting) sessions other consumers hold. State is kept.
- **Dead-letter queues have no sessions**, so they keep the ordinary tools; a resubmitted message keeps its session ID.

## Deferred messages

- **One step, not lock then settle.** Service Bus only hands out a deferred message by its sequence number, which peek
  shows. Peek already shows everything about it, so the bar over the list goes straight to the result: Return to queue,
  Dead-letter or Complete. Each fetches the chosen messages by sequence number and settles them in batches of 100.
- **Return to queue is a copy, then a complete**, like a move, because Service Bus can't undo a deferral: abandoning
  leaves the message deferred. A subscription's messages go back through its topic, so every matching subscription gets
  one. Copies get new message IDs when the target has duplicate detection, or it would drop them.
- **Confirmations warn that a waiting consumer won't find the message**, since sagas and similar consumers keep the
  sequence number for later. Complete on Azure needs the entity name typed, like deleting dead letters.
- **"Find deferred" keeps only deferred messages**, so it isn't held to the 5,000 messages "Search all" reads. A
  `state:` search field finds them among what's loaded.
- **Move, resubmit and delete reach deferred messages too.** The locking scan never sees them, so they used to be
  waited for and then reported as gone. The service now peeks the wanted sequence numbers first and fetches the deferred
  ones directly, which also means nothing else gets an extra delivery.
- **Sessions:** a session's deferred messages need that session's lock, taken for each session in turn. Sessions other
  consumers hold are reported and the rest carry on; a lock this app holds on one of them is released first.
- **Purge leaves deferred messages**, because receive-and-delete never returns them and a consumer may still want them.
  The confirmation and the result say so.

## Real Azure: limits, rights, tiers and the log

- **None of this has run against a real namespace yet.** HTTP failures are played to the real SDK client in
  `RealAzureTests`, messaging failures are the SDK's own exceptions with Azure's documented wording, and the emulator
  confirms nothing else changed. The first real connection should be checked against this section.
- **Failures are sorted by the SDK's fixed wording, never by a bare number.** `ServiceErrors` reads "(ServiceBusy)",
  "Status: 503" and "SubCode=40000". It used to look for "401" and "404" anywhere in the text, but Azure ends every
  message with a tracking ID that can hold those digits, so a timeout could mark a queue as deleted.
- **Management requests are paced on Azure: a burst of 70, then 70 a second.** Basic and Standard give a namespace 1,000
  credits a second for everything that uses it, and a management request costs 10, so an unpaced sync could throttle the
  namespace's own applications. The cost is that a sync needing 1,500 requests takes about 20 seconds. Premium has no
  credit limit and isn't paced, and neither is the emulator.
- **A throttled request is retried five times, others twice.** Being throttled only takes waiting, while an unreachable
  namespace should be reported within seconds. A throttled answer holds back every request for 2 seconds (or what Azure
  asks for). Sidebar counts then pause for 30 seconds and the dashboard skips ahead by the same, doubling up to 5
  minutes. The SDK already waits and retries for messages, so nothing was added there.
- **A key that can't list still connects.** Listing needs the Manage right (or the Data Owner role); reading and sending
  don't. The connection goes on with a banner, and queues, topics and subscriptions are added by name. A namespace
  answers any valid namespace key about itself, so a namespace key refused there too is reported as an error. Entra ID
  accounts and keys for one entity (`EntityPath`, no longer rejected) can be refused there and still work.
- **What was added by name says what isn't known.** Its settings, rules and forwarding can't be read, so the app doesn't
  show defaults as facts or call it a routing problem. Sessions are asked for when adding. The names live in the entity
  cache, so "Clear cache" is off meanwhile, and a later listing with more rights replaces them.
- **Counts stop once they're refused,** until the next manual refresh. Editing, creating, deleting and Live counts are off
  without the right to list; purge and move stay, since they only need rights on messages.
- **The tier is read on connect and shown in the status bar.** On Basic, topics aren't asked for or offered, and the
  editor turns off sessions, duplicate detection, forwarding and time to live. When the tier can't be read, nothing is
  ruled out. A raised Premium message size limit is kept when an entity is recreated.
- **The log is `logs/azbstudio.log`** in the app-data folder: 2 MB, then four older files. "Open log" is in the status bar
  and on the error banner. It has connects, syncs, every failure shown in the app with its full text and tracking ID,
  failed or slow management requests, and the Azure SDK's warnings.
- **No connection strings, keys, tokens or message bodies in it.** Nothing passes them to the log, request headers are
  never written, parse errors (which quote their input) are logged without their text, and everything goes through
  `LogRedactor` as a second line of defence. Entity names, the namespace host and profile names are in it.

## Installers and updates

- **Velopack** makes the installers and the updates, for all three systems from one tool. MSIX is Windows only and needs
  a signing certificate to install at all; separate installers per system would each need their own updater.
- **.NET is included** (self-contained), so nothing has to be installed first. Not trimmed: the Azure SDK, Avalonia and
  dependency injection use reflection. Compiled ahead of time (ReadyToRun) for a quicker start.
- **x64 for Windows and Linux, Apple silicon for macOS.** Windows on Arm runs the x64 build.
- **Installed for the current user,** in `%LocalAppData%\AZBStudio` on Windows, so updating never asks for admin rights.
  Profiles are in `%AppData%\AZBStudio`, which the uninstaller leaves alone.
- **Downloaded on its own, installed when asked** or the next time the app opens. A restart in the middle of a move or
  purge could leave messages half done, so it's refused while one runs, and it closes the window the usual way, which
  stops captures first. It's also refused while another copy is open, because installing replaces the files that copy
  runs from.
- **A tag drafts a release; a person publishes it.** Installed copies can't see a draft, so nothing reaches anyone
  before it has been looked at.
- **Every package is installed over an older version before it's released,** on each system, by `packaging/test-update.sh`.
- **macOS is added to the draft separately,** so a shortage of macOS machines doesn't hold up the others.
- **Not code-signed yet.** It needs a paid certificate for Windows and an Apple developer account for macOS.

## Importing messages from a file

- **Import is a copy whose source is a file.** It uses the Move or copy dialog and `CopyAsync`, so targets, message IDs,
  Edit properties, MassTransit fault headers, batches and failures work the same. What a copy drops (the dead-letter
  reason, the schedule) an import drops too; the dialog says when messages were scheduled for later.
- **Files now keep everything the producer set.** Exports used to lose reply-to, reply-to session ID, To and time to
  live; captures lost the same. Exports also lost property types (a long read back as an int, a Guid as text, bytes
  altogether) and a JSON body's formatting. Exports carry `formatVersion` 2 and captures `version` 2. Older files still
  import, with a note about what they lack.
- **Types sit beside the values** in `applicationPropertyTypes`, only for those JSON can't show (anything but text, true
  or false, and int), so an export still reads like the message.
- **`bodyBase64` accompanies a JSON body only when its exact bytes would be lost** (spacing, escapes). If the readable
  `body` beside it says something else it was edited by hand, and it wins. That way a file can be changed before importing.
- **Capture files (`.jsonl`) import directly** as well as through a capture's own Export, which can filter first.
- **A message that can't be read doesn't stop the rest.** The dialog counts them and says what's wrong with the first.
- **"Import…" is on every queue, topic and subscription**, and that entity (a subscription's topic) is the default
  target. The queue or topic with the name the messages came from, and an error queue's endpoint, are suggested.
- **New message IDs by default wherever the target has duplicate detection**, unlike a move. A file is often replayed
  more than once, and with the old IDs the second run would disappear without an error.
- **Progress and the result show in a bar across the window**, because a topic has no message list. "Import the other N"
  opens the dialog again with only what wasn't sent, so a retry doesn't send the rest twice. Switching profile stops
  an import after its current batch.
- **More than 100 messages to Azure needs the target's name typed**, like a large move.
- **Checked without an emulator:** the file round trip is tested through the SDK's own message types.
  `ImportEmulatorTests` covers the live path but hadn't been run when this was written.

## Comparing namespaces

- **Two profiles, not the connection and something else.** Either side can be any profile, so the page is in the profile
  menu and its result survives switching profile, which is how you open what's only on the other side.
- **It only reads.** Creating what's missing from here would turn a report into something that changes production.
- **Both sides are read fresh,** because an old list would report differences that are gone. The connected profile is read
  over the open connection, so its request limit and sign-in are shared. The other gets a connection that closes afterwards.
- **The saved list is the fallback,** with its age and the reason shown. A side with neither is an error, never an empty
  namespace, which would call everything missing.
- **Comparing doesn't write to the cache,** or the other profile's "new" and "removed" marks would be used up unseen.
- **Nothing is called missing from a list that may be incomplete** (a key that can't list, entities added by name). Those
  are counted in a note. Subscriptions of a topic that couldn't be read are left out on both sides.
- **Names and forward targets match whatever their case,** as in Service Bus, and because the emulator lowercases them.
- **A missing topic is one row** with its number of subscriptions, not a row for each.
- **Filters are compared by meaning only where that's certain:** spacing outside quotes, the order of correlation
  conditions, and `1=1` for a match-everything filter. A rule with another name and the same filter is one difference.
  Property types count, since a filter on text never matches a number.
- **Any setting can be left out.** When one side is the emulator, max size, time to live and partitioning start left out:
  it caps or lacks them, so they'd differ on nearly every entity.
- **Checked with simulated namespaces only,** not with a live emulator or Azure.

## Sending one message many times

- **"Send many" is an option in the send panel,** beside Send later, not a separate screen: it's the same message,
  template and placeholders, with a count and a rate. The two can't be combined.
- **`{{$number}}` is the message's place in the run.** It's 1 in a single send, so a template works either way.
- **Every message gets its own message ID** unless the JSON sets one, so duplicate detection keeps them all. An ID that
  comes out the same in every message is pointed out when the target detects duplicates.
- **The message is fixed when the run starts.** `MessageComposer` is a copy of the panel, so editing the panel can't
  change messages half-way. Built-ins are filled in just before each batch goes, so times are right in a long run.
- **Batches of up to 100 over one open link.** With a rate, each message is due at its own moment and what's due goes
  together. A slow link is caught up with by at most a second's worth, so a pause doesn't end in a burst.
- **50 a second to start with on Azure, no limit on the emulator.** A Standard namespace has about 1,000 operations a
  second for everything on it. More than 100 messages to Azure needs the entity's name typed, like a large import.
- **A busy namespace gets time** (2, 5, 10, 20, then 30 seconds in a row) before the run gives up. Any other failure stops
  it at once: the messages come from one template, so the next would most likely fail the same way. "Send the other N"
  goes on from the next number. After a timeout it says the last few may have arrived, because nobody can tell.
- **The run belongs to the window, one at a time.** Progress and Stop are in the bar over the window, as for an import,
  so you can watch the consumer's queue meanwhile. Switching profile stops it after the batch being sent.
- **Checked without an emulator.** `BulkSendEmulatorTests` covers the live path but hadn't been run when this was written.
