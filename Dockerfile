FROM debian:bookworm-slim AS furnace-build
ARG FURNACE_REF=fa0859f800e98cde73ea072f685e7335d4bdcc81
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates cmake g++ git libgl-dev make pkg-config \
    && rm -rf /var/lib/apt/lists/*
RUN git clone --recursive https://github.com/tildearrow/furnace.git /furnace \
    && cd /furnace \
    && git checkout "$FURNACE_REF" \
    && git submodule update --init --recursive
RUN cmake -S /furnace -B /furnace/build \
      -DBUILD_GUI=OFF -DUSE_SDL2=OFF -DUSE_RTMIDI=OFF -DWITH_LOCALE=OFF \
      -DWITH_DEMOS=OFF -DWITH_INSTRUMENTS=OFF -DWITH_WAVETABLES=OFF \
      -DWITH_JACK=OFF -DWITH_PORTAUDIO=OFF -DUSE_BACKWARD=OFF \
      -DCMAKE_CXX_FLAGS="-include climits -include cstring -include algorithm" \
    && cmake --build /furnace/build --parallel 2
COPY native/chiptune-renderer/main.cpp /furnace/src/main.cpp
RUN touch /furnace/src/main.cpp \
    && cmake --build /furnace/build --parallel 2 \
    && cp /furnace/build/furnace /homelynx-chiptune-renderer

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY src/ ./src/
RUN dotnet restore src/TorrentBot2.sln
RUN dotnet publish src/TorrentBot.Adapters.Telegram.Host/TorrentBot.Adapters.Telegram.Host.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
WORKDIR /app
ARG TARGETARCH=amd64
ARG DENO_VERSION=2.9.4
ARG FASTER_WHISPER_VERSION=1.2.1
ARG OPENCODE_VERSION=2.4.5
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg chromium ca-certificates curl unzip python3 python3-venv \
    && case "$TARGETARCH" in \
         amd64) YTDLP_ASSET=yt-dlp_linux ;; \
         arm64) YTDLP_ASSET=yt-dlp_linux_aarch64 ;; \
         *) echo "Unsupported architecture: $TARGETARCH" && exit 1 ;; \
       esac \
    && case "$TARGETARCH" in \
         amd64) DENO_ASSET=deno-x86_64-unknown-linux-gnu.zip ;; \
         arm64) DENO_ASSET=deno-aarch64-unknown-linux-gnu.zip ;; \
         *) echo "Unsupported architecture: $TARGETARCH" && exit 1 ;; \
       esac \
    && case "$TARGETARCH" in \
         amd64) OPENCODE_ASSET=opencode-linux-x64.tar.gz ;; \
         arm64) OPENCODE_ASSET=opencode-linux-arm64.tar.gz ;; \
         *) echo "Unsupported architecture: $TARGETARCH" && exit 1 ;; \
       esac \
    && curl -fsSL "https://github.com/yt-dlp/yt-dlp-master-builds/releases/download/2026.08.19.064229/${YTDLP_ASSET}" -o /usr/local/bin/yt-dlp \
    && curl -fsSL "https://github.com/denoland/deno/releases/download/v${DENO_VERSION}/${DENO_ASSET}" -o /tmp/deno.zip \
    && unzip -q /tmp/deno.zip -d /usr/local/bin \
    && curl -fsSL "https://github.com/anomalyco/opencode/releases/download/v${OPENCODE_VERSION}/${OPENCODE_ASSET}" -o /tmp/opencode.tar.gz \
    && tar -xzf /tmp/opencode.tar.gz -C /usr/local/bin opencode \
    && chmod +x /usr/local/bin/deno /usr/local/bin/yt-dlp /usr/local/bin/opencode \
    && apt-get purge -y --auto-remove curl \
    && rm -rf /var/lib/apt/lists/* /tmp/deno.zip /tmp/opencode.tar.gz
# Speech-to-text for sources without captions (Twitch VODs). Models download
# on first use into MEDIA_TRANSCRIBE_MODEL_DIR, which lives on the /data volume.
RUN python3 -m venv /opt/whisper \
    && /opt/whisper/bin/pip install --no-cache-dir "faster-whisper==${FASTER_WHISPER_VERSION}"
COPY native/transcriber/homelynx_transcribe.py /opt/whisper/homelynx_transcribe.py
COPY native/transcriber/homelynx-transcribe /usr/local/bin/homelynx-transcribe
RUN chmod 755 /usr/local/bin/homelynx-transcribe
# Subtitle summaries through OpenCode. Its login and cache live on the /data
# volume (MEDIA_SUMMARY_STATE_DIR); the script needs only the standard library.
COPY native/summarizer/homelynx_summarize.py /opt/homelynx/homelynx_summarize.py
COPY native/summarizer/homelynx-summarize /usr/local/bin/homelynx-summarize
RUN chmod 755 /usr/local/bin/homelynx-summarize
COPY --from=build /app/publish .
COPY --from=furnace-build /homelynx-chiptune-renderer /usr/local/bin/homelynx-chiptune-renderer
COPY --from=furnace-build /furnace/LICENSE.GPLv2 /usr/share/doc/homelynx-chiptune-renderer/LICENSE.GPLv2
COPY --from=furnace-build /furnace/LICENSE.GPLv3 /usr/share/doc/homelynx-chiptune-renderer/LICENSE.GPLv3
COPY THIRD_PARTY_NOTICES.md /usr/share/doc/homelynx-chiptune-renderer/THIRD_PARTY_NOTICES.md
ENV TORRENTBOT_ENABLE_NEW_ENGINE=true
ENV TORRENTBOT_ENABLE_LEGACY_PYTHON=false
ENV YTDLP_PATH=/usr/local/bin/yt-dlp
ENV FFMPEG_PATH=/usr/bin/ffmpeg
ENV PLAYWRIGHT_EXECUTABLE_PATH=/usr/bin/chromium
ENV CHIPTUNE_RENDERER_PATH=/usr/local/bin/homelynx-chiptune-renderer
ENV MEDIA_TRANSCRIBER_PATH=/usr/local/bin/homelynx-transcribe
ENV MEDIA_TRANSCRIBE_MODEL_DIR=/data/models/whisper
ENV HF_HUB_DISABLE_TELEMETRY=1
ENV MEDIA_SUMMARIZER_PATH=/usr/local/bin/homelynx-summarize
ENV MEDIA_SUMMARY_OPENCODE_PATH=/usr/local/bin/opencode
ENV MEDIA_SUMMARY_STATE_DIR=/data/opencode
LABEL org.homelynx.component="bot"
ENTRYPOINT ["dotnet", "TorrentBot.Adapters.Telegram.Host.dll"]
