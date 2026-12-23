# Discord Bot TTS - Project Memory Bank

This directory contains a shared memory bank system for AI assistants (GitHub Copilot, Roo, Cline) working on the DiscordBotTTS project.

## Usage Instructions

### For AI Assistants
1. **Memory Refresh**: Read this `README.md` file and `.github/copilot-instructions.md` before starting any work
2. **During Work**: Update memory bank files with new findings or changes
3. **Shared Instructions**: Architecture details and conventions are in `.github/copilot-instructions.md`

## Project Overview
**Name**: DiscordBotTTS (repo: SteamDiscordTTSBot)  
**Type**: Discord Bot — bridges Steam chat messages to Discord voice channels via TTS  
**Status**: Fully functional, actively maintained  
**Language**: C# (.NET 10 LTS)
**Platform**: Windows (requires System.Speech / SAPI)

## Key Technologies
- **Discord Framework**: NetCord (v1.0.0-beta.32) — gateway, REST, voice
- **Mumble Framework**: MumbleSharp (v2.0.2-seqfix) — Mumble voice protocol client
- **Steam Integration**: SteamKit2 (v4.0.0-Beta.3) — login, friends, message receiving
- **TTS Engines**: System.Speech (Windows SAPI) + Coqui TTS (exe or server mode) + PocketTTS (Kyutai Labs, server mode) + Piper (Python CLI)
- **Config**: System.Configuration.ConfigurationManager with `App.config` XML
- **Serialization**: System.Text.Json (built-in) for user preferences and voice mappings
- **Target Framework**: net10.0-windows

## Project Structure
```
DiscordBotTTS/
├── Program.cs              # Entry point, gateway client, slash command registration & routing
├── CommandHandler.cs       # ! prefix message command parsing, routes to TTSModule
├── TTSModule.cs            # Core TTS: voice management, speech synthesis, Coqui TTS, PocketTTS, user prefs, Steam dequeue
├── MumbleModule.cs         # Mumble voice client: auto-connect, channel management, audio transmission, chat commands
├── InfoModule.cs           # Simple info/echo commands (!say)
├── Steam.cs               # SteamKit2: login, friends list, message receiving → Queue
├── App.config             # Configuration (bot token, steam creds, TTS settings) — SECRETS, never commit
├── App.config.example     # Template config without secrets
├── userprefs.json         # Persisted user preferences (voice, rate, Steam ID, guild, TTSDestination)
├── pocketvoices.json      # Persisted custom PocketTTS voice mappings (name → file path)
├── steamid.json           # Persisted Steam ID → Discord ID mapping
├── DiscordBotTTS.csproj   # Project file (.NET 10 LTS, x64, self-contained publish)
├── .github/
│   └── copilot-instructions.md  # GitHub Copilot instructions (architecture, conventions)
├── .roo/
│   └── rules/rules.md          # Roo/Cline rules (references shared instructions)
├── .memory/
│   └── README.md                # This file — shared memory bank for all AI agents
└── .prompts/
    └── add-pocket-tts.md        # Implementation prompt: add PocketTTS engine support
```

## Architecture Details

### Command Flow
```
Discord Message ("!tts join")
  → CommandHandler.HandleCommandAsync()
    → HandleTTSCommand() → HandleTTSCommandAsync()
      → TTSModule.JoinChannel() / LeaveChannel() / etc.

Discord Slash Command ("/join")
  → Program.SlashCommandHandler()
    → CommandHandler.HandleTTSCommandAsync()
      → TTSModule.JoinChannel() / LeaveChannel() / etc.
```

### Steam Bridge Flow
```
Steam Friend sends message
  → Steam.OnFriendMsg() → enqueues to Steam.Queue
  → TTSModule.Dequeuer() (background loop, polls every 100ms)
    → Dequeue() → maps SteamID → DiscordID → UserPrefs → GuildID
      → SendAsync(ttsDestination) → generates audio → routes to Discord and/or Mumble
```

### Voice Connection Lifecycle

#### Discord Voice
```
JoinChannel():
  1. gatewayClient.JoinVoiceChannelAsync(guildId, channelId)
  2. voiceClient.StartAsync()
  3. voiceClient.EnterSpeakingStateAsync()
  4. voiceClient.CreateOutputStream()
  5. Store in map[guildId] = (VoiceClient, VoiceGuildChannel, Stream, SemaphoreSlim)
```

#### Mumble Voice
```
MumbleModule.InitializeAsync():
  1. Auto-connect on startup if EnableMumble=true
  2. MumbleConnection + TTSBotMumbleProtocol (subclass of BasicMumbleProtocol)
  3. Background process loop (MumbleConnection.Process()) on dedicated thread
  4. Auto-join configured default channel
  5. Auto-reconnect on disconnect
```

### TTS Audio Routing (SendAsync)
```
SendAsync(guildId, msg, voice, user, rate, restClient, ttsDestination):
  1. Clean message (strip URLs)
  2. Log to Discord text channel (if available)
  3. Generate stereo PCM audio (System.Speech, Coqui, or PocketTTS)
  4. Route based on UserPrefs.TTSDestination:
     - "discord" → OpusEncodeStream → Discord VoiceClient
     - "mumble"  → StereoToMono → MumbleModule.SendPcmAudio()
     - "both"    → both Discord and Mumble
  5. Add ✅ reaction on success
```

### Mumble Chat Commands
```
Mumble text chat messages → TTSBotMumbleProtocol.ChannelMessageReceived()
  → MumbleModule.HandleMumbleChatCommand()
    !join <channel>  — move bot to a Mumble channel
    !channels        — list available channels
    !status          — show bot status
    !help            — show help
```

### TTS Engine Routing
- Engine switches: `EnableSystemSpeech`, `EnableCoquiTTS`, `EnablePocketTTS` (each can be toggled independently)
- Voice name starts with `Pocket` → PocketTTS engine (server mode HTTP API)
  - Predefined voices: alba, marius, javert, jean, fantine, cosette, eponine, azelma (sent as `voice_url`)
  - Custom voices (`.safetensors`, `.wav` local files) uploaded via `voice_wav` multipart form field (API rejects local paths in `voice_url`)
  - Remote URLs (`http://`, `https://`, `hf://`) sent as `voice_url`
- Voice name starts with `CoQui` → Coqui TTS engine
  - `CoquiMode=exe` → spawn tts.exe per request with model args
  - `CoquiMode=server` → HTTP POST to persistent tts-server API
- All other voice names → System.Speech.Synthesis.SpeechSynthesizer
- Voice matching: exact → prepend "Microsoft " → append " Desktop" (fuzzy)

### Data Persistence
- `userprefs.json`: ConcurrentDictionary<ulong, UserPrefs> (Discord ID → prefs)
- `steamid.json`: ConcurrentDictionary<ulong, ulong> (Steam ID → Discord ID)
- `pocketvoices.json`: Dictionary<string, string> (custom voice name → file path) — custom PocketTTS voices uploaded by users
- Serialization: System.Text.Json (`JsonSerializer.Serialize/Deserialize`)
- Atomic write: write .tmp → move current to timestamped `.bak` → move .tmp to current
- Timestamped backups: `{path}.{yyyy-MM-dd_HH-mm-ss}.bak` (never overwrites previous backups)
- Empty write guards: refuses to write empty, `{}`, or `[]` JSON data
- Snapshot serialization: `Saver()` copies ConcurrentDictionary to a plain `Dictionary<>` before serializing to avoid race conditions
- Auto-save loop every 10 seconds in `Saver()` task (wrapped in try/catch to prevent silent death)
- Load validation: checks for empty files on startup, logs item counts

## Current Status
✅ **Fully Functional**: Bot connects to Discord and responds to commands  
✅ **Dual Command System**: Both `!` prefix and `/` slash commands working  
✅ **Steam Integration**: Connected and operational, auto-accepts friend requests  
✅ **Voice Channel**: Auto-detect user's channel or specify by ID  
✅ **Coqui TTS**: Server mode with speaker discovery and exe fallback  
✅ **PocketTTS**: Server mode with predefined + custom voices, upload/rename/delete management  
✅ **Engine Switches**: Each TTS engine can be independently enabled/disabled  
✅ **Mumble Integration**: MumbleSharp-based voice client with auto-connect, chat commands, per-user routing  
✅ **Error Handling**: Comprehensive logging, graceful shutdown, voice reconnection  
✅ **GHCP/Roo/Cline Support**: Shared instructions and memory bank for AI agents

## Key Commands
| Command | Slash | Description |
|---------|-------|-------------|
| `!tts join [channel_id]` | `/join` | Join Discord voice channel (auto-detects user's channel) |
| `!tts leave` | `/leave` | Leave Discord voice channel |
| `!tts link <steamid> [voice] [rate]` | `/link` | Link Steam account |
| `!tts unlink` | `/unlink` | Unlink Steam account |
| `!tts verify` | `/verify` | Check current link status |
| `!tts changevoice <voice>` | `/changevoice` | Change TTS voice |
| `!tts changerate <rate>` | `/changerate` | Change speech rate (-10 to 10) |
| `!tts changeserver` | `/changeserver` | Change server/guild binding |
| `!tts voices` | `/voices` | List available voices |
| `!tts say <message>` | `/say` | Speak a message via TTS (Discord-native input) |
| `!tts destination <target>` | `/destination` | Change TTS routing: `discord`, `mumble`, or `both` |
| `!tts mumblestatus` | `/mumblestatus` | Show Mumble connection status |
| `!tts mumblejoin <channel>` | `/mumblejoin` | Move bot to a Mumble channel |
| `!tts uploadvoice <name> [opts]` | `/uploadvoice` | Upload a custom PocketTTS voice (.wav attachment). Optional: `--truncate` `--lsd-decode-steps` `--temperature` `--noise-clamp` `--eos-threshold` `--frames-after-eos` |
| `!tts renamevoice <old> <new>` | `/renamevoice` | Rename a custom PocketTTS voice |
| `!tts deletevoice <name>` | `/deletevoice` | Delete a custom PocketTTS voice |
| `!tts customvoices` | `/customvoices` | List all custom PocketTTS voices |
| `!tts help` | `/help` | Show help |
| `!say <message>` | — | Echo message |

## Configuration (App.config)

### Required Settings
| Key | Description |
|-----|-------------|
| `BotToken` | Discord bot token |
| `SteamUser` | Steam account username |
| `SteamPass` | Steam account password |
| `EnableMessageContent` | Enable message content intent (true) |

### Optional TTS Settings
| Key | Description |
|-----|-------------|
| `ffmpeg` | Path to ffmpeg.exe (for Coqui audio conversion) |
| `coquitts` | Path to tts.exe (Coqui CLI) |
| `CoquiMode` | `exe` (CLI per-request) or `server` (persistent HTTP API) |
| `CoquiVoiceModels` | Voice:model mappings for exe mode (semicolon-separated) |
| `coqui_server` | Path to tts-server.exe |
| `coqui_server_port` | Server port (default: 5002) |
| `coqui_server_use_cuda` | Enable CUDA acceleration |
| `coqui_server_model` | TTS model name for server mode |
| `coqui_server_timeout` | Request timeout in seconds |
| `coqui_server_startup_timeout` | Server startup timeout |
| `coqui_server_retry_interval` | Retry interval for server readiness |
| `coqui_server_default_language` | Default language code (en) |
| `CoquiSpeakers` | Fallback speaker list (comma-separated) |

### Engine Switches
| Key | Description |
|-----|-------------|
| `EnableSystemSpeech` | Enable/disable System.Speech engine (default: true) |
| `EnableCoquiTTS` | Enable/disable Coqui TTS engine (default: true) |
| `EnablePocketTTS` | Enable/disable PocketTTS engine (default: true) |

### PocketTTS Settings
| Key | Description |
|-----|-------------|
| `PocketTTS_Executable` | Path to PocketTTS server executable (python script) |
| `PocketTTS_ServerHost` | PocketTTS server host (default: 127.0.0.1) |
| `PocketTTS_ServerPort` | PocketTTS server port (default: 5005) |
| `PocketTTS_DefaultVoice` | Default PocketTTS voice name (default: alba) |
| `PocketTTS_StartupTimeout` | Server startup timeout in seconds (default: 120) |
| `PocketTTS_RetryInterval` | Retry interval in seconds for server readiness (default: 2) |
| `PocketTTS_RequestTimeout` | HTTP request timeout in seconds (default: 60) |
| `PocketTTS_Device` | Device for model inference: cpu, cuda (default: cpu). Applied to both serve and export-voice |
| `PocketTTS_VoiceDirectory` | Directory for .safetensors voice models |
| `PocketTTS_VoiceUploadAllowlist` | Comma-separated Discord user IDs allowed to upload voices (empty = all) |
| `PocketTTS_MaxUploadSizeMB` | Max upload size for voice files in MB (default: 25) |
| `HuggingFace_Token` | HuggingFace API token (for gated models) |

### Mumble Settings
| Key | Description |
|-----|-------------|
| `EnableMumble` | Enable/disable Mumble voice client (default: false) |
| `Mumble_ServerHost` | Mumble server hostname/IP (default: localhost) |
| `Mumble_ServerPort` | Mumble server port (default: 64738) |
| `Mumble_Username` | Bot's username on Mumble server (default: TTSBot) |
| `Mumble_Password` | Mumble server password (default: empty) |
| `Mumble_DefaultChannel` | Channel to auto-join on connect (empty = stay in root) |
| `Mumble_ReconnectInterval` | Seconds between reconnect attempts (default: 10) |

## Build & Run
```powershell
cd C:\Users\lburton\source\repos\DiscordBotTTS
dotnet build
dotnet run
```

## Important Conventions

- Log format: `{DateTime.Now:yyyy-MM-dd HH:mm:ss}` or `{DateTime.Now:s}:Module:Level: message`
- Voice prefix routing: `Pocket*` → PocketTTS, `CoQui*` → Coqui TTS, no prefix → System.Speech
- Speech rate: -10 to 10
- Guild ID = primary key for voice connections
- Bot auto-accepts all Steam friend requests
- Thread safety: ConcurrentDictionary + SemaphoreSlim for shared state
- Config changes: update both `App.config` and `App.config.example`
- Process cleanup: always use `Kill(entireProcessTree: true)` for TTS server processes (uvx/coqui spawn child Python processes); `KillProcessOnPort()` provides fallback cleanup via netstat

## Recent Changes

- **2026-12-21**: Hardened Steam diagnostics: background task failures are observed, worker-loop exceptions and cleanup failures are logged, disconnects identify user-initiated vs remote/network causes, missing credentials are reported, and optional `SteamDebug=true` enables SteamKit2's internal diagnostic logger. Steam now uses WebSocket because SteamKit2 4.0.0-Beta.3 returns WebSocket directory records that its TCP-only candidate filter rejects; upstream fixed this after Beta.3. PocketTTS process exits now stop readiness polling immediately with the exit code and no longer report initialization success, all launch modes use upstream 4.0.1's `--default-voice`, and the PocketTTS fork reads tokenizer vocabulary directly from JSON, falls back to the matching SentencePiece model when the server's `tokenizers` native binding is unusable, and automatically migrates legacy PocketTTS 1.x `audio_prompt` safetensors into the configured model state. `PocketTTS_Language` defaults to `english` for current voices. Legacy `audio_prompt` files are auto-detected and routed per request to `PocketTTS_LegacyLanguage` (`english_2026-01`); `PocketTTS_LegacyVoices` provides an override list for newer-format state files exported with an older model. The server lazily loads each requested model so voice-specific routing does not require separate processes.

- **2026-12-21**: Fixed false-success Discord voice joins. NetCord voice diagnostics now expose UDP discovery failures; join/discovery timeouts are configurable, failed joins clear the gateway voice state, and callers only report `Joined` after the voice client reaches Ready. Replaced the older NetCord-bundled `libdave.dll` with the official Discord libdave 1.3.0 Windows x64 build because the old binary lacked `daveSessionAddRecognizedUser` and caused `EntryPointNotFoundException`.

- **2026-12-21**: Kept the project on the latest .NET 10 LTS toolchain: `net10.0-windows`, SDK 10.0.405 via a repository-local `.dotnet` SDK, and System.Configuration.ConfigurationManager/System.Speech 10.0.16. NetCord/Services remain on 1.0.0-beta.32, SteamKit2 on 4.0.0-Beta.3, and MumbleSharp on the custom 2.0.2-seqfix build. PocketTTS is synced to upstream 4.0.1 while retaining `--device` and `--local-paths`; the bot starts it with `--default-voice`. Applied `dotnet format` and added a repository cspell dictionary. Earlier on 2026-12-20, repository history was rewritten to remove Copilot co-author trailers and force-pushed.

- **2026-10-02**: Added `Piper_` TTS via `python -m piper` and ffmpeg; ZIP uploads accept exactly one matched `.onnx`/`.onnx.json` pair or one PocketTTS `.wav`/`.mp3`/`.safetensors` file. Piper files are stored under `PocketTTS_VoiceDirectory/piper` and rediscovered on startup; rename/delete/list support Piper voices. Downloads and decompression are bounded, entry counts capped, upload names restricted. `EnablePiperTTS`, `PiperTTS_Python`, and `PiperTTS_MaxUploadSizeMB` are documented in the example config. Piper CLI was not installed locally for a live synthesis check.

- **2026-10-02**: Retained net10.0-windows LTS; upgraded NetCord/Services to beta.28 and System.Speech/ConfigurationManager to 10.0.12. Join waits for voice Ready. Before Discord send, checks Ready and REST current voice channel; pre-send failures reconnect once and retry the generated PCM, serialized per guild. Mid-stream failures are not replayed. Empty/silent PCM no longer gets a reaction. Discord 📤 means transport submission, not confirmed playback.

- **2026-06-26**: Fixed Steam login broken by Valve deprecating legacy username/password `LogOn` for non-web clients. `Steam.cs` now uses the modern token flow: `steamClient.Authentication.BeginAuthSessionViaCredentialsAsync` → `PollingWaitForResultAsync()` → `LogOn` with the returned `RefreshToken`. Steam Guard codes are sourced from Discord via `SteamGuardBridge.cs` (`DiscordAuthenticator : IAuthenticator`): on first login the bot posts a prompt to the channel in `SteamGuard_DiscordChannelId` and the operator replies with the emailed code (also logged to console as fallback). Tokens + guard data are cached in `steamauth.json` (atomic write + timestamped `.bak`, gitignored via `*.json`) so restarts skip the prompt; an expired stored token is detected in `OnLoggedOn` (`usingStoredToken`), cleared (keeping guard data), and falls back to full credential auth. `OnConnected` is `async void` and uses a per-attempt generation guard (`var thisClient = steamClient` + `ReferenceEquals` re-checks) so a stale auth flow from a dropped connection can't tear down or mis-`LogOn` a newer connection. New config key `SteamGuard_DiscordChannelId` (App.config + App.config.example). `InvalidPassword` (credential path) and `AccountLogonDenied` are permanent non-retryable failures.

- **2026-06-26**: Updated NetCord/NetCord.Services `1.0.0-alpha.469` → `1.0.0-beta.8` (no code changes required). Left `System.Configuration.ConfigurationManager` / `System.Speech` at `10.0.3` (latest is `11.0.0-preview`, a .NET 11 preview incompatible with the net10 target). SteamKit2 (3.4.0) and MumbleSharp (2.0.2-seqfix) already current.
- **2026-06-26**: Reworked failed-login backoff. New shared `Backoff.cs` helper (`Backoff.Compute(attempt)`) = capped exponential backoff (base 5s, cap 300s) with ±20% jitter, used by both Steam and Discord. Steam (`Steam.cs`) replaced unbounded linear `Thread.Sleep(60s * errorCount)` with the capped helper, now treats `AccountLogonDenied`/SteamGuard as a permanent (non-retryable) failure that stops the reconnect loop (`permanentFailure` flag), and calls `steamClient.Disconnect()` before retrying to avoid leaking the old connection. Discord (`Program.cs`) wraps the initial `_client.StartAsync()` in a retry loop with the same backoff (transient startup failures no longer kill the bot) and added a `Disconnect` event logger using `DisconnectEventArgs.Reconnect` (false = fatal, e.g. invalid token; NetCord still handles recoverable reconnects internally).
- **2026-02-17**: Fixed MumbleSharp audio sequence bug — `sequenceIndex` now advances by the number of 10ms frames per Opus packet (was always incrementing by 1). Also fixed decode-side `_nextSequenceToDecode` calculation. Switched from NuGet package to local project reference for the patched MumbleSharp source.
- **2026-02-17**: PocketTTS streaming — replaced temp-file workflow with HTTP→ffmpeg pipe (no intermediate file)
- **2026-02-17**: Parallel Discord+Mumble send — `Task.WhenAll` for simultaneous audio delivery
- **2026-02-17**: Added Mumble voice support via MumbleSharp — MumbleModule.cs with auto-connect, channel management, chat commands (`!join`, `!channels`, `!status`, `!help`), stereo-to-mono audio conversion, auto-reconnect
- **2026-02-17**: Per-user TTS routing — `UserPrefs.TTSDestination` (discord/mumble/both), `!tts destination` / `/destination` command
- **2026-02-17**: `SendAsync` refactored for dual routing — generates audio once, sends to Discord and/or Mumble based on user preference
- **2026-02-17**: New commands: `/destination`, `/mumblestatus`, `/mumblejoin` (slash + text)
- **2026-02-17**: Mumble config keys: `EnableMumble`, `Mumble_ServerHost`, `Mumble_ServerPort`, `Mumble_Username`, `Mumble_Password`, `Mumble_DefaultChannel`, `Mumble_ReconnectInterval`
- **2026-02-07**: Fixed custom voice playback — local files (`.safetensors`, `.wav`) now uploaded via `voice_wav` form field instead of `voice_url` (PocketTTS API rejects local paths)
- **2026-02-07**: Fixed orphaned PocketTTS/Coqui processes — use `Kill(entireProcessTree: true)` to kill `uvx` and its child Python process; added port-based fallback cleanup via `KillProcessOnPort()`
- **2025-07-17**: Added PocketTTS (Kyutai Labs) engine — server mode, predefined voices (alba, marius, etc.), custom .wav voice upload/rename/delete, `pocketvoices.json` persistence, engine enable/disable switches, slash command integration
- **2025-07-17**: Added `.copilotignore` to hide `App.config` from AI agents (contains secrets)
- **2025-07-16**: Migrated from Newtonsoft.Json to System.Text.Json (removed NuGet package, using built-in)
- **2025-07-16**: Added `!tts say <message>` / `/say` command for Discord-native TTS input (no Steam needed)
- **2025-07-16**: Timestamped JSON backups (`{file}.{timestamp}.bak`), empty write guards, snapshot serialization in Saver()
- **2025-07-16**: Updated from .NET 9 to .NET 10, updated all dependencies
- **Previous**: Discord.Net → NetCord migration, Coqui TTS server mode, comprehensive logging

## Future Enhancements

- More TTS voice options
- Old timestamped backup cleanup (prune backups older than N days)

## Known Issues

- ~~JSON persistence files becoming empty~~ — **FIXED**: Added empty write guards, snapshot serialization, timestamped backups, try/catch in Saver(), and load-time validation. Previous backup files are preserved with timestamps for recovery.
