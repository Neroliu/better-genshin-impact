# BetterGI (better-genshin-impact) Headless Cloud Gaming Container (Linux)
#
# Stage 1: Build BetterGenshinImpact.Headless (.NET 10) with Linux OpenCvSharp4 / ONNX Runtime / ClearScript V8 & BetterGI.Assets.*
# Stage 2: .NET 10 ASP.NET runtime + Chromium + CJK fonts + OpenCV/ONNX/Skia system libs + tini
#
# Build: docker build -t better-genshin-impact-headless .
# Run:   docker compose up -d --build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

WORKDIR /src

# Restore dependencies first for better layer caching
COPY Fischless.WindowsInput/Fischless.WindowsInput.csproj Fischless.WindowsInput/
COPY BetterGenshinImpact.Headless/BetterGenshinImpact.Headless.csproj BetterGenshinImpact.Headless/
RUN dotnet restore BetterGenshinImpact.Headless/BetterGenshinImpact.Headless.csproj -r linux-x64

# Copy full repository source and publish self-contained Linux x64 binary
COPY Fischless.WindowsInput/ Fischless.WindowsInput/
COPY Fischless.GameCapture/ Fischless.GameCapture/
COPY BetterGenshinImpact/ BetterGenshinImpact/
COPY BetterGenshinImpact.Headless/ BetterGenshinImpact.Headless/

RUN dotnet publish BetterGenshinImpact.Headless/BetterGenshinImpact.Headless.csproj \
        -c Release \
        -r linux-x64 \
        --self-contained true \
        --no-restore \
        -p:DebugType=none \
        -o /app/publish


FROM debian:bookworm-slim

ENV BGI_HOST=0.0.0.0 \
    BGI_PORT=5078 \
    BGI_DATA_DIR=/app/data \
    BGI_HEADLESS=true \
    BGI_MUTE_AUDIO=true \
    BGI_BROWSER_PATH=/usr/local/bin/chromium-container \
    DOTNET_EnableDiagnostics=0 \
    TZ=Asia/Shanghai

# Install native Debian Chromium (non-snap) + CJK fonts + .NET ICU + OpenCV (manylinux_2_28 GTK3) / ONNX / Skia / ClearScript system libs + tini
RUN apt-get update && apt-get install -y --no-install-recommends \
        ca-certificates \
        curl \
        chromium \
        fonts-noto-cjk \
        libatomic1 \
        libfreetype6 \
        libgl1 \
        libglib2.0-0 \
        libgomp1 \
        libgtk-3-0 \
        libharfbuzz0b \
        libicu72 \
        libjpeg62-turbo \
        libpng16-16 \
        libtiff6 \
        libwebp7 \
        tini \
    && rm -rf /var/lib/apt/lists/*

# Wrapper script ensuring container-safe Chromium flags
RUN printf '#!/bin/sh\nexec /usr/bin/chromium --no-sandbox --disable-dev-shm-usage "$@"\n' \
        > /usr/local/bin/chromium-container \
    && chmod +x /usr/local/bin/chromium-container

WORKDIR /app

COPY --from=build /app/publish ./
COPY scripts/docker-entrypoint.sh /usr/local/bin/docker-entrypoint.sh
RUN chmod +x /usr/local/bin/docker-entrypoint.sh

VOLUME ["/app/data"]

EXPOSE 5078

HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
    CMD curl -fsS http://127.0.0.1:${BGI_PORT:-5078}/api/health >/dev/null || exit 1

ENTRYPOINT ["/usr/bin/tini", "--", "/usr/local/bin/docker-entrypoint.sh"]
