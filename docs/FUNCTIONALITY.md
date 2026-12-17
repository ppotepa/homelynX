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

When the source offers no captions in the requested languages, the subtitles are transcribed from speech instead:

- Audio comes from the media file already downloaded for `mp4`, `mp3` or `storyboard`. For a standalone `srt` request, only the audio is fetched. An HLS source (Twitch) is read as parallel segment requests (`MEDIA_HLS_CONCURRENCY`, default 16), and with `clip` only the segments covering that range are fetched. Other sources go through yt-dlp with `--download-sections`.
- The transcriber (`native/transcriber`, faster-whisper int8 on CPU) skips silence with Silero VAD and writes timestamps on the source timeline. The clip is then aligned and burned exactly like downloaded captions.
- `small` detects the language. English speech is then transcribed with `base.en` (`MEDIA_TRANSCRIBE_ENGLISH_MODEL`; empty keeps `small`), other languages with `small`. On 30 minutes of a Twitch VOD (807 s of speech), measured against `large-v3-turbo`: `base.en` 43.8 s at 11.8% word error rate, `small` 120.5 s at 13.0%, `small.en` 115.2 s at 15.0%, `tiny.en` 21.1 s at 16.0%, `distil-small.en` dropped text. Batched decoding (`fast`) saves another quarter but loses most punctuation and casing, since every 30 s window is decoded without context. `best` uses `large-v3-turbo` (`MEDIA_TRANSCRIBE_BEST_MODEL`), 284 s for the same audio.
- Speech is found once and decoded in groups of at most 10 minutes. Memory stays around 2.5 GB for a 4-hour VOD, where faster-whisper's own VAD path needed over 6 GB. Cue times come from word alignment rather than Whisper's timestamp tokens. Those tokens can lock into one cue per exact second, which on that VOD affected 12% of cues. Cues are split between words at pauses over 1 s and before they exceed 6 s or 84 characters (two lines), preferably after punctuation, and are held on screen for at least 0.8 s unless the next cue starts sooner. Four 10-minute VAD windows run at a time (19 s → 6.5 s for 3 hours of audio). Shorter windows pad every window edge and add audio to transcribe; shorter transcription groups lose text at their edges (word error rate 11.9% → 16.7% with 2-minute groups); and with 10-minute groups, two model workers with 4 threads each were no faster than one with 8, since one already keeps the CPU busy.
- Whisper continues the style of its own previous text, so casual speech can drift into long stretches without punctuation (0 to 19 sentence marks per 100 words across one VOD). For English and Polish a few punctuated sentences are passed as `hotwords`, which faster-whisper adds to the prompt of every 30 s window: over a 3-hour VOD 7.4 → 15 sentence marks per 100 words (`large-v3-turbo` writes 19.8) and 36% → 78% of cues ending at punctuation, with word error rate within 1 point. It costs 2–10% more time on 20–30 minute stretches and 31% on that whole VOD; `MEDIA_TRANSCRIBE_STYLE_PROMPT=false` turns it off. Turning off conditioning on previous text instead lost words (WER +4–5 points). The Polish prompt follows the English one and is not measured yet.
- The spoken language is detected and limited to the requested codes. If the speech is clearly in another language, the job fails and names that language instead of producing a forced translation. If there is no speech, the job fails with a "no speech" message rather than delivering an empty file.
- `fast` uses `base.en` with batched decoding for English, about 1.4× faster than the default with weaker punctuation and casing. The default sequential decoding keeps context between sentences.
- Transcription has its own time limit (`MEDIA_TRANSCRIBE_TIMEOUT_SECONDS`, default 2 h) and runs one job at a time (`MEDIA_TRANSCRIBE_MAX_CONCURRENCY`), because it uses every core. On an 8-core i7-11800H a 2 h 52 min Twitch VOD with 73 minutes of speech takes 5 minutes (was 13 with `small` for everything): 10 s to fetch the audio, 8 s to decode, 6 s VAD, 273 s transcribing (208 s without the style prompt), at 2.0 GB peak memory. The detection model is freed before the English model loads; keeping both resident cost ~420 MB.
- A Twitch VOD whose broadcast is still running is reported as live by yt-dlp. It is accepted only for subtitles, which are transcribed from a snapshot of its playlist up to the current moment.
- `MEDIA_DOWNLOAD_MAX_DURATION_SECONDS` limits the length actually processed, so a clip of a longer VOD is allowed.

`summary` (also `streszczenie`, `tldr`) adds a text summary of the subtitles, sent as a message after the file and kept beside it as `<name>.summary.txt`:

- The summarizer (`native/summarizer`) joins cues into one-minute paragraphs, each led by its time on the source timeline (a clip's offset is added back), and asks an OpenCode model (`MEDIA_SUMMARY_MODEL`) for a short overview and the key moments with times, in `MEDIA_SUMMARY_LANGUAGE`. A transcript longer than `MEDIA_SUMMARY_CHUNK_CHARS` (default 100,000 characters, about 1.5 hours of speech) is summarized in parts and the notes are then combined.
- Spoken text is untrusted, so the model runs as an OpenCode agent whose permissions are all denied, in an empty working directory, and the prompt tells it to treat the transcript as data.
- A missing summary never fails the job: the subtitles are delivered and a message says why (quota, timeout `MEDIA_SUMMARY_TIMEOUT_SECONDS`, no text). OpenCode's free models share a small quota; connecting a provider is described in the README.

`storyboard [start end] every=<interval>|count=<frames>` creates timestamped contact sheets from one downloaded video stream. Options include source `quality`, frame `width`, `cols`, `subs`, `timestamps`, `output=sheet|zip|both`, `format=jpg|png|webp`, and `image_quality`. Large sheets are split into pages and delivered as a ZIP.

## Query

`query.execute` provides structured read-only access to registered runtime snapshot sources through DuckDB.

## Security

ACL rules limit capability access by user. Capabilities declare risk and scope metadata. Operations configured as confirmation-required must receive an explicit confirmation before execution.

## Session state

State is retained only where a deterministic workflow requires it, chiefly search-result selection and pending confirmations. Telegram callback buttons can resolve these pending actions; ordinary text cannot.
