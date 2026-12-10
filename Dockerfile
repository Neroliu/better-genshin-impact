# BetterGI (better-genshin-impact) Headless Cloud Gaming Container (Linux)
#
# Stage 1: Build BetterGenshinImpact.Headless (.NET 10) with Linux OpenCvSharp4 / ONNX Runtime / ClearScript V8 & BetterGI.Assets.*
# Stage 2: .NET 10 ASP.NET runtime + Chromium + CJK fonts + OpenCV/ONNX/Skia system libs + tini
#
# Build: docker build -t better-genshin-impact-headless .
# Run:   docker compose up -d --build

FROM mcr.microsoft.com/dotnet/sdk:10.0-bookworm-slim AS build

ARG TARGETARCH=amd64
WORKDIR /src

# Restore dependencies first for better layer caching
COPY Fischless.WindowsInput/Fischless.WindowsInput.csproj Fischless.WindowsInput/
COPY BetterGenshinImpact.Headless/BetterGenshinImpact.Headless.csproj BetterGenshinImpact.Headless/
RUN dotnet restore BetterGenshinImpact.Headless/BetterGenshinImpact.Headless.csproj

# Copy full repository source and publish
COPY Fischless.WindowsInput/ Fischless.WindowsInput/
COPY Fischless.GameCapture/ Fischless.GameCapture/
COPY BetterGenshinImpact/ BetterGenshinImpact/
COPY BetterGenshinImpact.Headless/ BetterGenshinImpact.Headless/

RUN dotnet publish BetterGenshinImpact.Headless/BetterGenshinImpact.Headless.csproj \
        -c Release \
        --no-restore \
        -o /app/publish


FROM mcr.microsoft.com/dotnet/aspnet:10.0-bookworm-slim

ENV BGI_HOST=0.0.0.0 \
    BGI_PORT=5078 \
    BGI_DATA_DIR=/app/data \
    BGI_HEADLESS=true \
    BGI_MUTE_AUDIO=true \
    BGI_BROWSER_PATH=/usr/local/bin/chromium-container \
    DOTNET_EnableDiagnostics=0 \
    TZ=Asia/Shanghai

# Install headless Chromium + CJK fonts + OpenCV / ONNX / Skia / ClearScript native system libs + tini
RUN apt-get update && apt-get install -y --no-install-recommends \
        ca-certificates \
        curl \
        chromium \
        fonts-noto-cjk \
        libatomic1 \
        libgl1 \
        libglib2.0-0 \
        libgomp1 \
        libicu72 \
        libjpeg62-turbo \
        libpng16-16 \
        libtiff6 \
        libwebp7 \
        libnss3 \
        libatk1.0-0 \
        libatk-bridge2.0-0 \
        libcups2 \
        libdrm2 \
        libxkbcommon0 \
        libxcomposite1 \
        libxdamage1 \
        libxfixes3 \
        libxrandr2 \
        libgbm1 \
        libasound2 \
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
