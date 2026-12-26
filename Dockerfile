# syntax=docker/dockerfile:1
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY KINORA.Server.csproj .
RUN dotnet restore -a $TARGETARCH
COPY . .
RUN dotnet publish --no-restore -c Release -a $TARGETARCH --self-contained false \
    -p:PublishSingleFile=false -p:EnableCompressionInSingleFile=false -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN apt-get update \
 && apt-get install -y --no-install-recommends ffmpeg curl \
 && rm -rf /var/lib/apt/lists/* \
 && install -d -o 1000 -g 1000 /var/lib/kinora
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
