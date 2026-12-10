#!/bin/sh
set -eu

DATA_DIR="${BGI_DATA_DIR:-/app/data}"
mkdir -p "${DATA_DIR}/User" "${DATA_DIR}/Data" "${DATA_DIR}/log" "${DATA_DIR}/profiles"

if [ -x /app/BetterGI.Headless ]; then
    exec /app/BetterGI.Headless \
        --serve \
        --host "${BGI_HOST:-0.0.0.0}" \
        --port "${BGI_PORT:-5078}" \
        --data-dir "${DATA_DIR}" \
        "$@"
fi

exec dotnet /app/BetterGI.Headless.dll \
    --serve \
    --host "${BGI_HOST:-0.0.0.0}" \
    --port "${BGI_PORT:-5078}" \
    --data-dir "${DATA_DIR}" \
    "$@"
