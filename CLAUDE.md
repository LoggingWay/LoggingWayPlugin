# CLAUDE.md

## What this is
LoggingWay Dalamud plugin for FFXIV. It hooks game packet handlers to parse combat events, shows a local damage meter, and uploads encounter logs to the LoggingWay backend for rankings and leaderboards. Auth goes through xivauth. The project is early alpha, and major rework is planned.

## Tech stack
- C# on `Dalamud.NET.Sdk` (see `LoggingWayPlugin/LoggingWayPlugin.csproj`), with nullable and unsafe code enabled and LangVersion preview
- FFXIVClientStructs, Lumina, and Reloaded.Hooks come from Dalamud
- Protobuf messages are generated from the `Proto/` git submodule (`Proto/combat_events.proto`, `GrpcServices="None"`). They're used for combat events and as API DTOs (proto3 JSON mapping)
- CsWin32 for Win32 interop (`NativeMethods.txt`)
- MessagePack 3.x for local raw logs. Stay on 3.x: 4.x is a different API
- Unscrambler.XIV deobfuscates zone packets. Bump it every game patch, or logs get written with `deobfuscated: false`

## Build
- `git submodule update --init --recursive` (Proto is required to build)
- `dotnet build -c Release` (needs Dalamud dev hooks installed locally)
- CI: `.github/workflows/` builds on push. Tags trigger a release and update `repo.json`.

## Layout (`LoggingWayPlugin/`)
- `Plugin.cs`: entry point. Wires together the hooks, parsers, RPC manager, windows, and commands (`/loggingway`, `/loggingwaymeter`)
- `Service.cs`: static Dalamud service locator
- `Configuration.cs`: plugin config (gRPC endpoint, session, UI toggles, encounter timeout)
- `Providers/`: event sources
  - `IProvider`: exposes the `OnNewCombatEvent` event, which emits `Proto.CombatEvent`
  - `PacketHandlersHooks`: hooks ActionEffect, ActorControl, and EffectResult and converts them into proto events
  - `ProtoMapper`: maps job gauges to proto messages
- `Parsers/`: consumers of provider events
  - `DamageParser`: live DPS/HPS meter data
  - `LoggingParser`: encounter start/end detection, event queuing, and upload through `LoggingwayManager`
  - `DebugParser`: debug output
- `Api/`: REST backend client
  - `LoggingwayApiClient`: HttpClient, routes, and bearer access/refresh tokens with single-flight refresh
  - `LoggingwayManager`: façade for the UI and parsers. Handles login state and the browser flows, and pushes every call off the framework thread
  - `LocalCallbackServer`: loopback listener (`localhost:6767/callback`) for xivauth login and enrollment via PKCE
- `Logging/`: raw packet logs (`.lwlog`), independent of the proto pipeline
  - `LogFormat`: the on-disk schema. It is a MessagePack stream made of one `LogHeader` (string-keyed map) followed by `LogRecord` unions (`[tag, [fields]]`). Never renumber keys or union tags. Add new ones and bump `LogFormat.Version` when the meaning changes
  - `PacketCapture`: hooks zone Rx/Tx at frame level (signatures from Chronofoil) and deobfuscates. Chat and lobby are intentionally not captured
  - `LogWriter`: a channel feeding a background pump. All file I/O happens off the framework thread
  - `LogManager`: opens one file per duty (or per zone with `LogAllZones`), rotates on territory change, and writes territory and duty markers. Every session starts with an `ActorSnapshotRecord` (`ActorSnapshots`), because actors that already exist have no spawn packet in the log
  - `Decoding/PacketDecoder`: turns packets into readable summaries, fields, and `NarrativeEvent`s for the debug window and dumps. A packet's kind is resolved in this order: user overrides from "Decode as" (`Configuration.OpcodeOverrides`, per game version), Unscrambler opcode names, our own `InferredOpcodes`, then `Decoding/OpcodeTable`. Every decoder checks payload size, so a stale opcode shows up as a size mismatch instead of garbage
  - `Decoding/Opcodes/<game version>.json`: opcode names vendored from zhyupe/ffxiv-opcode-worker (AGPL-3.0). For each new patch, add the new build's JSON (see the `OpcodeTable` comment). Directions come from a hardcoded client-name list, because client and server opcodes collide
  - `LogReader`: reads a log back. `LogDumper` turns a log (including the active one) into a `.txt` with a hex dump and an opcode summary
- Debugging raw logs: open `Windows/DebugWindow` with `/loggingway debug`. It has these tabs:
  - Live packets: decoded table and hex view
  - Combat log: human-readable events from `Decoding/CombatNarrator`, which pairs action requests with results and warns about missing, mismatched, scrambled, or misdecoded packets. Right click a line to open its packet
  - Actors
  - Session: capture counters, key state, and session controls
  You can also use `/loggingway log start|stop|split|dump|snapshot|marker <text>`. Dumps include the same narrative lines
- `RPC/`: holds only `OperationState` and `UploadJobState`, which are UI state. Their namespace stays `RPC` because the saved config embeds `$type` names
- `Game/`, `Events/`: game enums, structs, and constants for packet decoding
- `Windows/`: ImGui UI. Main, Config, Parsing (meter), and Result/Upload views

## Data flow
Zone frames → `PacketCapture` → `LogManager`/`LogWriter` → `<config dir>/logs/*.lwlog` (local only, not uploaded yet)

Game packets → `PacketHandlersHooks` → `CombatEvent` (proto) → `DamageParser` (meter UI) and `LoggingParser` (encounter buffer) → `POST encounters` (binary protobuf) → `GET jobs/{id}` polling → `ResultWindow`

## Planned rework (from the README)
- ~~Remove the gRPC service dependency~~ (done: replaced by the REST client in `Api/`)
- Replace the "PlayerJoin" (`PlayerEnterCombat`) handling
- Expect the Providers, Parsers, and Api layers to change significantly. Don't treat the current structure as stable.

## Threading rules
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
