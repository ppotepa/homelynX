"""Speech-to-SRT transcriber used by MediaDownloader when a source has no captions.

The bot runs this script as a separate process. It decodes any media file with
FFmpeg, finds speech once with the Silero VAD bundled in faster-whisper, and
transcribes only the speech, in groups of bounded size, so memory stays flat
for multi-hour VODs. Timestamps are shifted by --offset, so audio cut from the
middle of a video keeps the source video's timeline.

Protocol on stdout, one record per line:
  speech <speech_seconds> <total_seconds>
  language <code> <probability>
  progress <0..1>
  timing <stage> <seconds>
  done <cue_count>
Exit codes: 0 success, 3 no speech found, 4 speech is in a language that was not
requested, 2 bad arguments, 1 any other failure (message on stderr).
"""

import argparse
import ctypes
import gc
import os
import subprocess
import sys
import time
from concurrent.futures import ThreadPoolExecutor

EXIT_NO_SPEECH = 3
EXIT_LANGUAGE_MISMATCH = 4
SAMPLE_RATE = 16000
# VAD runs over windows of this length so only one window is ever held as float32.
VAD_WINDOW_SECONDS = 600
# Each window in flight holds ~240 MB of Silero buffers; 4 at once cut VAD of
# 3 hours from 19 s to 6.5 s. Shorter windows were faster still but pad every
# window edge, adding ~4% audio to transcribe and dropping some real speech.
VAD_WORKERS = 4
# Speech is transcribed in groups of at most this much audio. faster-whisper's
# own VAD path concatenates every chunk into one array (quadratic copying and
# ~6 GB peak for a 4-hour VOD); bounded groups keep it near the model's size.
GROUP_SPEECH_SECONDS = 600
# Batched decoding feeds 30 s windows; VAD chunks stay below that with padding.
MAX_CHUNK_SECONDS = 29
BATCH_SPAN_SECONDS = 30
LANGUAGE_SAMPLE_SECONDS = 90
# Very short cues flash past; they are held this long unless the next cue starts.
MIN_CUE_SECONDS = 0.8
# Longer cues are split between words: two subtitle lines' worth of text, a
# few seconds on screen, and never across a pause (including cut silence).
MAX_CUE_SECONDS = 6.0
MAX_CUE_CHARS = 84
PAUSE_SPLIT_SECONDS = 1.0
BREAK_AFTER = (".", ",", "?", "!", ";", ":")
# Whisper continues the style of its own previous text, so casual speech can
# drift into long stretches with no punctuation at all (0-19 sentence marks
# per 100 words across one VOD). These sentences are passed as hotwords, which
# faster-whisper puts in the prompt of every 30 s window, so the style holds.
# Measured on a Twitch VOD: 7.4 -> 15 sentence marks per 100 words over the
# whole VOD (the large-v3-turbo reference writes 19.8), word error rate
# 11.8% -> 12.9% and 14.1% -> 14.4% on two 20-30 minute stretches; it costs
# 2-10% more time on those stretches and 31% on the full 3-hour VOD.
STYLE_PROMPTS = {
    "en": "Hello, everyone. Welcome back to the stream! How are you doing today? I'm good, thanks. Let's go.",
    "pl": "Cześć wszystkim. Witajcie z powrotem na streamie! Jak się macie? U mnie dobrze, dzięki. Lecimy.",
}


def parse_args():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--input", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--offset", type=float, default=0.0,
                        help="seconds added to every timestamp")
    parser.add_argument("--languages", default="all",
                        help="comma-separated language codes, or 'all'")
    parser.add_argument("--fast", action="store_true",
                        help="batched decoding; English uses --fast-model")
    parser.add_argument("--model", default="small")
    parser.add_argument("--fast-model", default="base.en")
    parser.add_argument("--no-style-prompt", action="store_true",
                        help="skip the punctuation style prompt: faster, less punctuation")
    parser.add_argument("--english-model", default="",
                        help="model for English speech in the default mode; empty keeps --model")
    parser.add_argument("--model-dir", default=None)
    parser.add_argument("--threads", type=int, default=0,
                        help="CPU threads; 0 picks the physical core count")
    parser.add_argument("--batch-size", type=int, default=8)
    parser.add_argument("--min-silence-ms", type=int, default=2000)
    parser.add_argument("--ffmpeg", default="ffmpeg")
    return parser.parse_args()


def emit(*fields):
    print(*fields, flush=True)


def release_memory():
    """Returns freed heap to the OS. glibc keeps it after the decoder's output
    buffer and the VAD threads are gone: ~350 MB on 3 hours of audio, which
    otherwise stays resident under the whole transcription."""
    try:
        ctypes.CDLL("libc.so.6").malloc_trim(0)
    except (OSError, AttributeError):
        pass


def default_threads():
    try:
        logical = len(os.sched_getaffinity(0))
    except AttributeError:
        logical = os.cpu_count() or 1
    # CTranslate2 gains nothing from hyper-threads: measured 8 threads on an
    # 8-core/16-thread CPU beat 16, and 4 workers x 2 threads did no better.
    return max(1, logical // 2) if logical >= 4 else logical


def decode(ffmpeg, path):
    """Returns 16 kHz mono audio as int16 (half the memory of float32)."""
    import numpy as np

    result = subprocess.run(
        [ffmpeg, "-nostdin", "-v", "error", "-i", path, "-vn", "-f", "s16le",
         "-ac", "1", "-ar", str(SAMPLE_RATE), "-"],
        capture_output=True, check=False)
    if result.returncode != 0:
        raise RuntimeError("ffmpeg could not decode the audio: "
                           + result.stderr.decode(errors="replace").strip()[-500:])
    return np.frombuffer(result.stdout, np.int16)


def to_float(pcm):
    audio = pcm.astype(np.float32)
    audio /= 32768.0
    return audio


def find_speech(pcm, vad, workers=1):
    """Speech chunks as {start, end} sample positions on the whole recording.

    Silero runs single-threaded and keeps its state per call, so windows are
    independent and run in parallel with the same result.
    """
    window = VAD_WINDOW_SECONDS * SAMPLE_RATE

    def scan(start):
        return [{"start": chunk["start"] + start, "end": chunk["end"] + start}
                for chunk in get_speech_timestamps(to_float(pcm[start:start + window]), vad)]

    with ThreadPoolExecutor(max_workers=max(1, workers)) as pool:
        return [chunk for found in pool.map(scan, range(0, len(pcm), window)) for chunk in found]


def group_chunks(chunks):
    limit = GROUP_SPEECH_SECONDS * SAMPLE_RATE
    groups, current, size = [], [], 0
    for chunk in chunks:
        length = chunk["end"] - chunk["start"]
        if current and size + length > limit:
            groups.append(current)
            current, size = [], 0
        current.append(chunk)
        size += length
    if current:
        groups.append(current)
    return groups


def speech_audio(pcm, chunks):
    return np.concatenate([to_float(pcm[c["start"]:c["end"]]) for c in chunks])


def batch_spans(chunks):
    """Splits concatenated speech into <=30 s spans at chunk boundaries (seconds)."""
    spans, start, length = [], 0.0, 0.0
    for chunk in chunks:
        seconds = (chunk["end"] - chunk["start"]) / SAMPLE_RATE
        if length and length + seconds > BATCH_SPAN_SECONDS:
            spans.append({"start": start, "end": start + length})
            start, length = start + length, 0.0
        length += seconds
    spans.append({"start": start, "end": start + length})
    return spans


def language_sample(pcm, chunks):
    limit = LANGUAGE_SAMPLE_SECONDS * SAMPLE_RATE
    selected, size = [], 0
    for chunk in chunks:
        selected.append(chunk)
        size += chunk["end"] - chunk["start"]
        if size >= limit:
            break
    return speech_audio(pcm, selected)


def transcribe_group(model, batched, audio, group, language, batch_size, on_progress, style=True):
    """Returns (start, end, text) cues on the whole recording's timeline."""
    if batched is not None:
        segments, _ = batched.transcribe(
            audio, language=language, clip_timestamps=batch_spans(group),
            batch_size=batch_size, without_timestamps=False)
    else:
        # Sequential decoding keeps the previous text as context, which gives
        # clearly better punctuation and casing than batching. Cue times come
        # from word alignment: the decoder's own timestamp tokens can lock into
        # one cue per exact second (203 of 355 cues in one 10-minute group of a
        # 4-hour VOD), while the aligned words stay on the real speech.
        segments, _ = model.transcribe(
            audio, language=language, vad_filter=False, word_timestamps=True,
            hotwords=STYLE_PROMPTS.get(language) if style else None)

    timeline = SpeechTimestampsMap(group, SAMPLE_RATE)
    cues = []
    for segment in segments:
        if segment.words:
            # A word belongs to the speech chunk holding its middle, so its
            # time maps back to the recording even next to cut silence.
            words = []
            for word in segment.words:
                chunk = timeline.get_chunk_index((word.start + word.end) / 2)
                words.append((timeline.get_original_time(word.start, chunk),
                              timeline.get_original_time(word.end, chunk), word.word))
            for part in split_words(words):
                text = "".join(word for _, _, word in part).strip()
                if text and part[-1][1] > part[0][0]:
                    cues.append((part[0][0], part[-1][1], text))
        else:
            text = segment.text.strip()
            start = timeline.get_original_time(segment.start)
            end = timeline.get_original_time(segment.end, is_end=True)
            if text and end > start:
                cues.append((start, end, text))
        on_progress(segment.end)
    return hold_short_cues(cues)


def split_words(words):
    """Splits (start, end, text) words into cues of readable length.

    A cue ends at a pause, or when it would grow past MAX_CUE_SECONDS or
    MAX_CUE_CHARS; then it is cut after the last punctuation in its second
    half when there is one, so lines end where the sentence does.
    """
    parts, current = [], []
    for word in words:
        if current:
            pause = word[0] - current[-1][1]
            span = word[1] - current[0][0]
            chars = len("".join(w[2] for w in current).strip()) + len(word[2])
            if pause > PAUSE_SPLIT_SECONDS or span > MAX_CUE_SECONDS or chars > MAX_CUE_CHARS:
                cut = len(current)
                if pause <= PAUSE_SPLIT_SECONDS:
                    for index in range(len(current) - 1, len(current) // 2 - 1, -1):
                        if current[index][2].strip().endswith(BREAK_AFTER):
                            cut = index + 1
                            break
                parts.append(current[:cut])
                current = current[cut:]
        current.append(word)
    if current:
        parts.append(current)
    return parts


def hold_short_cues(cues):
    held = []
    for index, (start, end, text) in enumerate(cues):
        limit = cues[index + 1][0] if index + 1 < len(cues) else float("inf")
        held.append((start, max(end, min(start + MIN_CUE_SECONDS, limit)), text))
    return held


def choose_language(detected, probability, all_probabilities, allowed):
    if not allowed:
        return detected, probability
    ranked = {code: p for code, p in all_probabilities}
    best = max(allowed, key=lambda code: ranked.get(code, 0.0))
    if detected not in allowed and probability >= 0.8 and ranked.get(best, 0.0) < 0.05:
        return None, probability
    return best, ranked.get(best, 0.0)


def timestamp(seconds):
    millis = max(0, int(round(seconds * 1000)))
    hours, millis = divmod(millis, 3_600_000)
    minutes, millis = divmod(millis, 60_000)
    secs, millis = divmod(millis, 1000)
    return f"{hours:02}:{minutes:02}:{secs:02},{millis:03}"


def main():
    args = parse_args()
    clock = time.monotonic()

    def lap(stage):
        # "timing <stage> <seconds>" lines show where a run spends its time.
        nonlocal clock
        now = time.monotonic()
        emit("timing", stage, f"{now - clock:.1f}")
        clock = now

    pcm = decode(args.ffmpeg, args.input)
    release_memory()
    lap("decode")
    total = len(pcm) / SAMPLE_RATE
    # Only batched decoding needs chunks under 30 s; the sequential path keeps
    # faster-whisper's own default of unlimited chunk length.
    vad = VadOptions(min_silence_duration_ms=args.min_silence_ms,
                     max_speech_duration_s=MAX_CHUNK_SECONDS if args.fast else float("inf"))
    threads = args.threads if args.threads > 0 else default_threads()
    chunks = find_speech(pcm, vad, min(threads, VAD_WORKERS))
    release_memory()
    lap("vad")
    speech = sum(c["end"] - c["start"] for c in chunks) / SAMPLE_RATE
    emit("speech", f"{speech:.1f}", f"{total:.1f}")
    if speech <= 0:
        print("No speech detected in the audio.", file=sys.stderr)
        return EXIT_NO_SPEECH

    model = WhisperModel(args.model, device="cpu", compute_type="int8",
                         cpu_threads=threads, download_root=args.model_dir)
    lap("load")
    allowed = [code for code in args.languages.lower().split(",")
               if code and code not in ("all", "auto", "fast")]
    detected, probability, all_probabilities = model.detect_language(
        language_sample(pcm, chunks), language_detection_segments=3)
    language, probability = choose_language(detected, probability, all_probabilities, allowed)
    lap("language")
    if language is None:
        print(f"Speech is in '{detected}' ({probability:.2f}); requested: {','.join(allowed)}.",
              file=sys.stderr)
        emit("language", detected, f"{probability:.2f}")
        return EXIT_LANGUAGE_MISMATCH
    emit("language", language, f"{probability:.2f}")

    # --model detects the language; English, the most common case, can then
    # switch to an English-only model that is as accurate here and faster.
    batched = None
    switch_to = args.fast_model if args.fast else args.english_model
    if language == "en" and switch_to and switch_to != args.model:
        # Free the detection model first; both resident cost ~420 MB more.
        del model
        gc.collect()
        release_memory()
        model = WhisperModel(switch_to, device="cpu", compute_type="int8",
                             cpu_threads=threads, download_root=args.model_dir)
        lap("load-english")
    if args.fast:
        batched = BatchedInferencePipeline(model)

    temporary = args.output + ".partial"
    cues = 0
    done = 0.0
    reported = 0.0

    def report(seconds_into_group):
        nonlocal reported
        fraction = min(1.0, (done + seconds_into_group) / speech)
        if fraction - reported >= 0.005:
            reported = fraction
            emit("progress", f"{fraction:.4f}")

    with open(temporary, "w", encoding="utf-8") as srt:
        for group in group_chunks(chunks):
            audio = speech_audio(pcm, group)
            group_cues = transcribe_group(model, batched, audio, group, language,
                                          args.batch_size, report, not args.no_style_prompt)
            for start, end, text in group_cues:
                cues += 1
                srt.write(f"{cues}\n{timestamp(start + args.offset)} --> "
                          f"{timestamp(end + args.offset)}\n{text}\n\n")
            done += len(audio) / SAMPLE_RATE
            del audio

    if cues == 0:
        os.remove(temporary)
        print("Speech was detected but produced no text.", file=sys.stderr)
        return EXIT_NO_SPEECH
    os.replace(temporary, args.output)
    lap("transcribe")
    emit("done", cues)
    return 0


if __name__ == "__main__":
    try:
        import numpy as np
        from faster_whisper import BatchedInferencePipeline, WhisperModel
        from faster_whisper.vad import SpeechTimestampsMap, VadOptions, get_speech_timestamps

        sys.exit(main())
    except Exception as error:  # surface one readable line to the bot
        print(f"{type(error).__name__}: {error}", file=sys.stderr)
        sys.exit(1)
