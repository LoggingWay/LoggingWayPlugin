# CLAUDE.md

## What this is
LoggingWay Dalamud plugin for FFXIV. It hooks game packet handlers to parse combat events, shows a local damage meter, and uploads encounter logs to the LoggingWay backend for rankings and leaderboards. Auth goes through xivauth. The project is early alpha, and major rework is planned.

## Tech stack
- C# on `Dalamud.NET.Sdk` (see `LoggingWayPlugin/LoggingWayPlugin.csproj`), with nullable and unsafe code enabled and LangVersion preview
- FFXIVClientStructs and Lumina come from Dalamud
- The `Proto/` git submodule is shared with the server:
  - `Proto/LoggingWay.Contracts`: the adventure plate upload, the encounter upload (MessagePack, integer keys and union tags, never renumber them) and the JSON API response DTOs
  - `Proto/combat_events.proto`: no longer compiled by the plugin or the server, it can be dropped from the submodule
- CsWin32 for Win32 interop (`NativeMethods.txt`)
- TerraFX.Interop.Windows, referenced from Dalamud's folder (not shipped), for the overlay textures (D3D11) and the overlay helper's job object
- `OverlayHost/`: the in-game overlay helper, a Rust program (`LoggingWayOverlay.exe`) embedding Servo 0.9 (MPL-2.0). Servo can only be created once per process (its options and SpiderMonkey are process wide), so it can't run inside the game, where a plugin reload would need a second instance. Pinned with `Cargo.lock`. Servo's API changes every monthly release, so bumping it means fixing `OverlayHost/src`
- MessagePack 3.x for local raw logs and the encounter upload. Stay on 3.x: 4.x is a different API, and the server must use the same version
- Unscrambler.XIV deobfuscates zone packets. Bump it every game patch, or logs get written with `deobfuscated: false`

## Build
- `git submodule update --init --recursive` (Proto is required to build)
- `dotnet build -c Release` (needs Dalamud dev hooks installed locally)
- Overlay helper: `dotnet build` also runs `cargo build --release` on `OverlayHost/` (a no-op when up to date, a cold build takes several minutes) and copies it to `overlay/`. It needs Rust (rustup, found in `%USERPROFILE%\.cargo\bin` even when not on PATH) and LLVM (`LIBCLANG_PATH`, defaults to `C:\Program Files\LLVM\bin`). Without them the plugin still builds, with a warning and without overlays. `-p:SkipOverlayHostBuild=true` only copies an existing helper, `-p:OverlayHostTargetDir=<dir>` points at a custom cargo target folder
- CI follows Penumbra: thin workflows in `.github/workflows/` call composite actions in `.github/actions/`
  - `build.yml`: every push and PR, Release build against stable Dalamud, zip uploaded as an artifact
  - `release.yml`: a tag like `0.0.0.8` (must parse as `a.b.c.d`) makes a Release build against stable Dalamud, a GitHub release, and updates the stable entries in `repo.json` on `main`. If it is newer than the testing build, it also becomes the testing build
  - `test_release.yml`: a tag like `testing_0.0.0.8` makes a Debug build against `stg` Dalamud, a prerelease, and updates only the testing entries in `repo.json`
  - Every build first builds the overlay helper with cargo (cached in `actions/cache`), using the Rust and LLVM preinstalled on the Windows runners
  - The zip is the build output minus DalamudPackager's own `LoggingWayPlugin/` folder. Download links in `repo.json` are rebuilt from the tag, and API levels come from the built manifest

## Layout (`LoggingWayPlugin/`)
- `Plugin.cs`: entry point. Wires together the hooks, parsers, RPC manager, windows, and commands (`/loggingway`, `/loggingwaymeter`)
- `Service.cs`: static Dalamud service locator
- `Notifier.cs`: Dalamud toasts for every status message, callable from any thread. Chat is only used to answer chat commands
- `Configuration.cs`: plugin config (API endpoint, session, overlay server, meter scope)
- `Providers/PacketHandlersHooks`: hooks ActionEffect and ActorControl and forwards them to `EncounterRecorder` and `LiveMeter`
- `Meter/`: the live meter, local only
  - `LiveMeter`: follows the NativeMeters internal parser rules, so it shows the same numbers as the overlay. An encounter runs from the first in-scope damage to the end of combat (`InCombat`), and an ended one is timed up to its last damage. Pets count for their owner, limit breaks get their own row, and only players and companions are listed. Everyone is tracked, but only in-scope actors (the local player, party, alliance, and their pets) can start an encounter. DoT ticks go to the applier in the packet, or else to the only actor with that status on the target. Anything else is counted as unattributed
  - `MeterSnapshot`: an immutable copy rebuilt every 500 ms. `View(MeterScope)` returns only the local player (`Self`), the party view (`Party`), or every combatant (`All`). Shares and totals cover only the rows shown
- `Overlay/`: `OverlayServer` (an OverlayPlugin-compatible WebSocket) and `OverlayBridge`, which publishes the meter's party view as ACT `CombatData`
  - `BrowserOverlays`: one `Windows/BrowserOverlayWindow` per enabled `Configuration.BrowserOverlays` entry, applied on the next framework tick. The helper only starts once an overlay is enabled. `/loggingway overlays` hides or shows all of them
  - `Browser/OverlayHostProcess`: starts `overlay/LoggingWayOverlay.exe` in a kill-on-close job object (it dies with the game), talks to it over two named pipes (one per direction, a synchronous pipe handle serializes reads and writes), and restarts it when it exits (3 times per 5 minutes, then gives up until a reload). Views are recreated from their last state after a restart
  - `Browser/OverlayProtocol` mirrors `OverlayHost/src/protocol.rs`: change both together and bump `ProtocolVersion`. Frames don't go through the pipe: each view has a double-buffered shared memory section (`OverlayHost/src/frames.rs`, read by `SharedFrameReader`) of straight alpha RGBA. `FrameTexture` copies the newest frame into one of two dynamic textures on the render thread and only shows it if the helper didn't overwrite it mid-copy
  - Input: the mouse goes to the page while hovered. Keys only go to the page while its window is focused and an editable element is focused (Servo asks for an input method), so game keybinds keep working. The helper sends the DOM wheel event first and scrolls unless a script prevented it. Scrolls requested from inside a Servo delegate callback are ignored, so they're queued and applied after `spin_event_loop`
- `Recording/`: what gets uploaded, built from the contracts rather than the proto events
  - `EncounterRecorder`: one encounter per pull (duty start/recommence to wipe/clear, dropped on territory change). Records actions, hits and ticks from the hooks, and hands clears and wipes (wipes are not ranked) to the `UploadQueue`
  - `UploadQueue`: saves every pull to `<config dir>/encounters/` (`<id>.lwenc` is the brotli compressed MessagePack body as sent, `<id>.json` its status) before uploading it, so nothing is lost to a server outage or a game restart. One background worker uploads pending entries oldest first: transient errors (network, 5xx, 401, 429) back off from 30 s up to 15 min, or for as long as the server's `Retry-After` says, other rejections (including 413 over the 32 MB limit) are marked failed and only retried from the UI. The server deduplicates identical payloads per user, so resending an upload whose reply was lost returns the first job. Uploaded entries are never re-sent and are pruned on startup after `KeepUploadedEncountersDays`. A clear whose earlier attempt failed only gets a toast once ranked (`UploadView.AnnounceWhenReady`), so flushing a backlog does not take over the result window
  - `EncounterLog`: monotonic clock, events and the actor table. Only the local player's side is kept: their and their pets' actions, what hits them, and enemies for the fight timeline. Other players only appear as job and level
  - `StatePoller`: per-frame diffs for what has no hook: statuses, casts, HP/MP/shield, targetability, the local player's stats and gauge (gauge only on non-timer changes)
  - `GaugeMapper`: Dalamud job gauges to contract gauges
- `Api/`: REST backend client
  - `LoggingwayApiClient`: HttpClient, routes, and bearer access/refresh tokens with single-flight refresh
  - `LoggingwayManager`: façade for the UI and parsers. Handles login state and the browser flows, and pushes every call off the framework thread
  - `LocalCallbackServer`: loopback listener (`localhost:6767/callback`) for xivauth login and enrollment via PKCE
- `Logging/`: raw packet logs (`.lwlog`), independent of the proto pipeline
  - `LogFormat`: the on-disk schema. It is a MessagePack stream made of one `LogHeader` (string-keyed map) followed by `LogRecord` unions (`[tag, [fields]]`). Never renumber keys or union tags. Add new ones and bump `LogFormat.Version` when the meaning changes
  - `PacketCapture`: hooks zone Rx/Tx at frame level (signatures from Chronofoil) and deobfuscates. Chat and lobby are intentionally not captured
  - `LogWriter`: a channel feeding a background pump. All file I/O happens off the framework thread
  - `LogManager`: off by default (`EnableRawLogging`). Opens one file per duty (or per zone with `LogAllZones`), rotates on territory change, and writes territory and duty markers. Every session starts with an `ActorSnapshotRecord` (`ActorSnapshots`), because actors that already exist have no spawn packet in the log. Logs and their dumps are pruned on startup after `KeepRawLogsDays`
  - `Decoding/PacketDecoder`: turns packets into readable summaries, fields, and `NarrativeEvent`s for the debug window and dumps. A packet's kind is resolved in this order: user overrides from "Decode as" (`Configuration.OpcodeOverrides`, per game version), Unscrambler opcode names, our own `InferredOpcodes`, then `Decoding/OpcodeTable`. Every decoder checks payload size, so a stale opcode shows up as a size mismatch instead of garbage
  - `Decoding/Opcodes/<game version>.json`: opcode names vendored from zhyupe/ffxiv-opcode-worker (AGPL-3.0). For each new patch, add the new build's JSON (see the `OpcodeTable` comment). Directions come from a hardcoded client-name list, because client and server opcodes collide
  - `LogReader`: reads a log back. `LogDumper` turns a log (including the active one) into a `.txt` with a hex dump and an opcode summary
- Debugging raw logs: open `Windows/DebugWindow` with `/loggingway debug`. It has these tabs:
  - Live packets: decoded table and hex view
  - Combat log: human-readable events from `Decoding/CombatNarrator`, which pairs action requests with results and warns about missing, mismatched, scrambled, or misdecoded packets. Right click a line to open its packet
  - Actors
  - Session: capture counters, key state, and session controls
  You can also use `/loggingway log start|stop|split|dump|snapshot|marker <text>`. Dumps include the same narrative lines
- `Profile/`: adventure plate sharing
  - `PlateSharer`: when the player presses Read Plate in `PlateWindow` (`/loggingway plate`) with their own plate open in game, waits for the portrait to settle and keeps a local copy. It never opens or requests a plate itself, and uploads only from the Upload button
  - `PlateReader`: reads `AgentCharaCard.Storage` into an `AdventurePlateUpload` (row ids only, the server rebuilds the plate)
  - `PortraitCapture`: samples the rendered portrait for 3 s (weapon VFX animate on the paused pose) and encodes it with ImageSharp as WebP: one frame if it never changes, otherwise an animation looped where a frame best matches the first
- `RPC/`: holds only `OperationState` and `UploadJobState`, which are UI state. Their namespace stays `RPC` because the saved config embeds `$type` names
- `Game/`, `Events/`: game enums, structs, and constants for packet decoding
- `Windows/`: ImGui UI. Main, Config, Meter, Debug, LocalEncounters (saved pulls with retry/delete, `/loggingway encounters`), Plate (adventure plate preview and upload), Onboarding (opened once on a fresh install, `/loggingway welcome`), and Result/Upload views (a clear's ranking and breakdown, or a toast when the window is closed). `MeterWindow` mirrors the overlay's default layout. The header button picks the `MeterScope`, and row tooltips hold the details

## Data flow
Zone frames → `PacketCapture` → `LogManager`/`LogWriter` → `<config dir>/logs/*.lwlog` (local only, not uploaded yet)

Game packets → `PacketHandlersHooks` → `LiveMeter` → `MeterSnapshot` → `MeterWindow` and `OverlayBridge` (WebSocket)

`OverlayServer` → web overlay page in Servo (`LoggingWayOverlay.exe`) → shared memory → `FrameTexture` → `BrowserOverlayWindow` (ImGui)

Own adventure plate open in game + "Read Plate" → `PlateSharer` (local copy) → "Upload" in `PlateWindow` → `PUT me/plate` (multipart: `AdventurePlateUpload` MessagePack + WebP portrait)

Game packets → `PacketHandlersHooks` + per-frame `StatePoller` → `EncounterRecorder` → `UploadQueue` (disk) → `POST encounters` (`EncounterUpload`, MessagePack + brotli) → `GET jobs/{id}` polling (clears only) → `ResultWindow`

## Planned rework (from the README)
- ~~Remove the gRPC service dependency~~ (done: replaced by the REST client in `Api/`)
- ~~Replace the "PlayerJoin" (`PlayerEnterCombat`) handling~~ (done: identity is in the `EncounterUpload` header, and the meter reads the raw hooks)
- ~~Rebuild the live meter, then drop `combat_events.proto` and Google.Protobuf~~ (done: `Meter/` replaces it. It uses the raw hooks rather than the recorder, because the recorder only keeps the local player's side)
- Expect the Providers, Meter, and Api layers to change significantly. Don't treat the current structure as stable.

## Threading rules
- Overlays: `BrowserView` setters are safe from any thread and only queue pipe messages. `UpdateTexture` and `Dispose` run on the render thread. In the helper, Servo and its views live on the main thread, and the pipe reader and writer threads only pass messages through channels
- ImGui draw and Framework.Update run on the game's main thread. Never `.Result` or `.Wait()` there, and don't do I/O there
- Run network work through `Task.Run` and use `ConfigureAwait(false)`. State the UI polls goes in volatile fields
- Do config writes and notifications through `Service.Framework.RunOnFrameworkThread`. Never `await` that call from inside a framework callback

## Code style
- Minimize comments. Only document business logic or unusual behavior (e.g. "cfcId 0 means all duties", "queue is snapshotted because the next pull clears it")
- No spec or RFC citations, no section banners, and no comments that restate what the code does

## Notes
- License: AGPL-3.0
- Only the signed-in player's registered characters are saved or ranked, but all players are parsed
- Don't hand-edit `repo.json`. CI manages it.
