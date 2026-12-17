# Homelynx

Homelynx is a .NET 8 homelab media-control application with explicit Telegram and CLI commands.

Core flow:

`Telegram / CLI → command routing → capability registry → handler → integration → response`

There is no natural-language command planner. User actions are explicit commands such as `/search ubuntu`, `/select 2`, `/downloads`, `/status` and `/health`. Telegram buttons are supported for explicit selection and confirmation callbacks.

## Services

The Docker stack contains the Homelynx bot plus qBittorrent, Jackett, FlareSolverr and Jellyfin. TTS is optional and can be provided by an external HTTP service through `TORRENTBOT_TTS_URL`; it is not started by the default compose stack.

## Install

```bash
./install.sh
```

Docker must be available. Some host setup performed by the installer can require elevated privileges.

Reinstall without intentionally wiping application data:

```bash
./install.sh --reinstall
```

### Development

```bash
cd src
dotnet run --project TorrentBot.Adapters.Telegram.Host -- --harness
dotnet run --project TorrentBot.Adapters.Cli -- capability call system.health --json
```

Production bot container:

```bash
docker compose up -d --build homelynx-bot
docker compose logs -f homelynx-bot
```

## Main capabilities

- torrent search, selection and torrent control
- download start/list/cancel
- jobs and download completion tracking (`/jobs`, `/jobs all`)
- media listing and optional TTS integration
- system status, health, metrics and capability help
- read-only structured queries through DuckDB
- ACL and confirmation checks for protected operations

For a YouTube clip with English captions burned into the MP4, send:

```text
https://www.youtube.com/watch?v=JXXbMDSl4dA mp4 720 clip 0:26 0:47 srt en
```

`/download_media` accepts the same options. The bot also saves a clip-aligned `.en.srt` beside the MP4. Repeated lines in YouTube's rolling captions are shown once so they do not jump between rows. A standalone `srt en` request downloads captions without a video.

When a source has no captions, such as a Twitch VOD, the bot transcribes the speech with Whisper (`faster-whisper`, CPU). For a time range, only that part of the audio is fetched and transcribed:

```text
https://www.twitch.tv/videos/<id> srt en clip 1:00:00 1:20:00
```

Silence is skipped, so a mostly quiet stream transcribes quickly and gets no invented lines. English speech uses `base.en`, other languages `small`. Add `fast` (`srt en fast`) for about 1.4× more speed with weaker punctuation (English only), or `best` (`srt en best`) for `large-v3-turbo`, the most accurate model, about 6× slower. A VOD whose broadcast is still running can be transcribed up to the current moment. Models download on first use into `/data/models/whisper`.

Add `summary` (or `streszczenie`, `tldr`) to get a short text summary after the subtitles, made by an [OpenCode](https://opencode.ai) model: a few sentences on what the video is, then the key moments with their times in the source video. `summary` alone implies `srt`:

```text
https://www.twitch.tv/videos/<id> srt en clip 1:00:00 1:20:00 summary
https://www.twitch.tv/videos/<id> summary
```

The summary is written in `MEDIA_SUMMARY_LANGUAGE` (default `pl`) with `MEDIA_SUMMARY_MODEL` (default `opencode/big-pickle`, one of OpenCode's free models, which have a small shared quota). For regular use, connect a provider once with `docker compose exec homelynx-bot sh -c 'XDG_DATA_HOME=/data/opencode/data XDG_CONFIG_HOME=/data/opencode/config opencode auth login'` and set `MEDIA_SUMMARY_MODEL` to one of its models (`opencode models`). The model runs with every OpenCode permission denied, so text spoken in a video cannot make it run commands or read files. If the summary fails, the subtitles are still delivered with a note saying why.

Generate a timestamped contact sheet directly from a video URL with `storyboard`:

```text
https://www.youtube.com/watch?v=JXXbMDSl4dA storyboard 1:00 3:00 every=10s quality=720 width=480 cols=3 subs=pl output=both
```

Use `count=20` instead of `every=` for evenly distributed frames. `output=sheet` sends a contact sheet, `output=zip` sends individual frames, and `output=both` packages both. Image formats are `jpg`, `png`, and `webp`.

Search state is intentionally retained between `/search` and `/select`; this is application session state, not conversational inference.

## Practical tools

The bot also exposes deterministic utility commands:

```text
/chiptune notes="C4/8 E4/8 G4/4" bpm=140 chip=gb format=mp3
/chiptune notes="C4/8 E4/8 G4/4" chip=gbc       # MP3 is the default
/chiptune degrees="1/8 3/8 5/8 8/4" key=D scale=minor chip=nes
/chiptune generate=riff key=E scale=phrygian chip=sms bars=4 seed=42
/chiptune generate=song key=D scale=minor progression="i VI III VII" chip=genesis wave=fm
/chiptune generate=bassline key=E scale=minor chip=c64_8580 wave=saw
/chiptune format=mp3             # attach a .mid file
/chiptune inspect                # attach a .mid file and inspect programs, polyphony and arrangement loss
/read https://example.com/article
/screenshot https://example.com device=mobile format=png
/track add RR123456789PL label="Parcel" notify=important
/home set 52.2297 21.0122
/location save work 50.0614 19.9383
/distance home work
/map home
/verbosity medium       # plan status + periodic orchestrator heartbeat
/verbosity full         # live pipeline stages and heartbeat summary
```

Maintenance commands are explicit and safe by default:

```text
/cleanup                         # preview removable temporary/failed/cache files
/cleanup preview failed olderThan=7d
/cleanup apply failed olderThan=7d confirm
/cancel_all                     # asks for confirmation; cancels media and torrents
/cancel <job-id>                # immediately cancels one owned job and its real process
/job_cancel <job-id>            # compatibility alias for /cancel
/jobs                           # list active jobs owned by the current user
/jobs all                       # admins may also list terminal jobs
/disk                            # show free space and configured root usage
/duplicates                     # find identical media files; never deletes
/orphans                        # preview incomplete download files
/clear_all                      # full cleanup preview alias
/delete_failed apply confirm    # scoped cleanup alias (preview first)
/delete_incomplete              # preview incomplete files
/clear_cache                    # preview cache cleanup
/clear_history                  # asks before removing finished media history
```

Screenshots are delivered as Telegram photos when possible and automatically fall back to documents when Telegram rejects an oversized or very tall image. Web Reader and screenshots require Chromium (`/usr/bin/chromium` in Docker). Parcel polling uses AfterShip when `AFTERSHIP_API_KEY` is configured; without it, `/track` keeps a local record and manual lookup link. Location commands store only coordinates explicitly supplied by each user.

Chiptune rendering uses a pinned headless Furnace build in Docker for Game Boy, NES, SNES, Sega Master System, C64/SID 6581/8580, YM2612/Genesis, PC Engine, Atari TIA/POKEY, PC Speaker and ZX Beeper profiles. Composer buttons remain valid for seven days in the tools SQLite database.

Telegram progress verbosity defaults to `medium`. After `plan: submitting to orchestrator`, the existing status message is refreshed every 10 seconds with elapsed time while a long operation is running. Use `verbosity full` for live pipeline stages; use `verbosity off` to disable progress edits.

Job cancellation is idempotent and process-aware: cancelling a download calls the provider, marks the engine job as `Cancelled` only after the provider operation succeeds, and prevents the background monitor from restoring an old `running` status. Job listings are scoped to the current user unless an administrator explicitly requests `/jobs all`.

## Project layout

```text
homelynX/
├── install.sh
├── docker-compose.yaml
├── Dockerfile
├── acl/
├── services/
├── src/
└── docs/
```

See [docs/README.md](docs/README.md) for architecture and capability documentation.
