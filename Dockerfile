# syntax=docker/dockerfile:1
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY KINORA.Server.csproj .
RUN dotnet restore -a $TARGETARCH
COPY . .
RUN dotnet publish --no-restore -c Release -a $TARGETARCH --self-contained false \
    -p:PublishSingleFile=false -p:EnableCompressionInSingleFile=false -o /app

# Najnowsze stabilne FFmpeg z kompletem kodeków, niezależne od systemu na serwerze.
# ADD sprawdza plik sum przy każdym budowaniu, więc nowe wydanie samo unieważnia pamięć podręczną.
FROM --platform=$BUILDPLATFORM alpine:3 AS ffmpeg
ARG TARGETARCH
ADD https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/checksums.sha256 /tmp/sums
RUN apk add --no-cache curl tar xz \
 && case "$TARGETARCH" in amd64) a=linux64;; arm64) a=linuxarm64;; *) echo "Nieobsługiwana architektura: $TARGETARCH"; exit 1;; esac \
 && file="$(awk '{print $2}' /tmp/sums | grep -E "^ffmpeg-n[0-9.]+-latest-$a-gpl-shared-[0-9.]+\.tar\.xz$" | sort -V | tail -n 1)" \
 && test -n "$file" && echo "FFmpeg: $file" && cd /tmp \
 && curl -fsSL --retry 3 -o "$file" "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/$file" \
 && grep " $file\$" sums | sha256sum -c - \
 && mkdir -p /opt/ffmpeg && tar -xJf "$file" -C /opt/ffmpeg --strip-components=1 \
 && rm -rf /opt/ffmpeg/include /opt/ffmpeg/doc /opt/ffmpeg/man /opt/ffmpeg/bin/ffplay /opt/ffmpeg/lib/pkgconfig

FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN apt-get update \
 && apt-get install -y --no-install-recommends curl \
 && rm -rf /var/lib/apt/lists/* \
 && install -d -o 1000 -g 1000 /var/lib/kinora
COPY --from=ffmpeg /opt/ffmpeg /opt/ffmpeg
RUN echo /opt/ffmpeg/lib > /etc/ld.so.conf.d/ffmpeg.conf && ldconfig \
 && ln -s /opt/ffmpeg/bin/ffmpeg /opt/ffmpeg/bin/ffprobe /usr/local/bin/ && ffmpeg -version && ffprobe -version
COPY --from=build /app /opt/kinora
ENV KINORA_CONTAINER=1 \
    KINORA_LISTEN=http://0.0.0.0:8787 \
    KINORA_DATA_DIR=/var/lib/kinora
WORKDIR /var/lib/kinora
VOLUME /var/lib/kinora
EXPOSE 8787
USER 1000:1000
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s CMD curl -fsS http://127.0.0.1:8787/health || exit 1
ENTRYPOINT ["/opt/kinora/kinora-server"]
