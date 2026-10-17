# Functionality

## Interfaces

Homelynx exposes explicit Telegram slash commands and an explicit CLI capability interface. Plain chat text is not converted into commands.

## Torrent and download workflow

Typical flow:

1. `/search <query>` searches through Jackett and stores the displayed result set for the current session.
2. `/select <index>` or a Telegram selection button selects an item from that stored result set.
3. Protected download/start actions use the normal confirmation mechanism where required.
4. `/downloads`, `/torrents`, `/pause`, `/resume` and `/cancel` expose current transfer control. `/cancel <job-id>` cancels the tracked job and its external process; `/job_cancel` remains an alias.
5. `/jobs` lists active jobs owned by the current user. `/jobs all` includes terminal jobs for administrators.
6. Maintenance commands keep cleanup explicit and bounded:
   - `/cleanup [preview|apply] [temp|incomplete|failed|cache|all] [olderThan=24h]` previews first; applying requires the literal `confirm`.
   - `/cancel_all [media|torrents|all]` requests confirmation, cancels active jobs, preserves completed files/torrent payloads, and may remove media work directories.
   - `/disk` reports free space and usage of download/cache roots.
   - `/orphans` previews incomplete media files; use `/cleanup apply orphaned confirm` to remove the selected files.
   - `/clear_all` is a short alias for a full cleanup preview; it never deletes without the explicit apply/confirm form.
   - `/delete_failed`, `/delete_incomplete` and `/clear_cache` are scoped cleanup aliases; they also preview first and require `apply ... confirm` to delete.
   - `/duplicates` finds identical media files by size and SHA-256 without deleting them.
   - `/clear_history` requests confirmation before removing completed media entries from in-memory history.
6. Background job monitoring tracks work that continues after the command response.

## System

System capabilities include help/capability listing, health, ping, status, metrics and event diagnostics according to the registered plugin surface.

## Media

Media capabilities provide media-library listing through the configured filesystem and optional TTS through an externally configured HTTP integration. The default compose stack does not start a TTS service.

For media downloads, `mp4 <quality> clip <start> <end> srt <language>` downloads the clip, aligns source captions to the clip, removes repeated rows from YouTube's rolling captions, burns the selected language into the MP4, and saves the aligned SRT beside it. A request for `srt <language>` without `mp4` downloads only the subtitle file. MP4 downloads without a clip retain separate subtitle files when subtitles are requested.

`storyboard [start end] every=<interval>|count=<frames>` creates timestamped contact sheets from one downloaded video stream. Options include source `quality`, frame `width`, `cols`, `subs`, `timestamps`, `output=sheet|zip|both`, `format=jpg|png|webp`, and `image_quality`. Large sheets are split into pages and delivered as a ZIP.

## Query

`query.execute` provides structured read-only access to registered runtime snapshot sources through DuckDB.

## Security

ACL rules limit capability access by user. Capabilities declare risk and scope metadata. Operations configured as confirmation-required must receive an explicit confirmation before execution.

## Session state

State is retained only where a deterministic workflow requires it, chiefly search-result selection and pending confirmations. Telegram callback buttons can resolve these pending actions; ordinary text cannot.
