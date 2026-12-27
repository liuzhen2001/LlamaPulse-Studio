#!/usr/bin/env bash
set -euo pipefail

ARCH="${1:-arm64}"
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
DIST_DIR="${REPO_ROOT}/dist"
STAGE_DIR="${SCRIPT_DIR}/.stage_${ARCH}"
APP_NAME="LlamaPulse Studio.app"
APP_DIR="${DIST_DIR}/${APP_NAME}"
DMG_PATH="${DIST_DIR}/LlamaPulse-Studio-macos-${ARCH}.dmg"
ICONSET_DIR="${STAGE_DIR}/AppIcon.iconset"

if [[ "${ARCH}" != "arm64" && "${ARCH}" != "x64" ]]; then
  echo "Usage: $0 [arm64|x64]" >&2
  exit 1
fi

echo "==> Building LlamaPulse Studio for macOS (${ARCH})"
rm -rf "${STAGE_DIR}" "${APP_DIR}" "${DMG_PATH}" "${DMG_PATH}.sha256"
mkdir -p "${STAGE_DIR}" "${DIST_DIR}" "${APP_DIR}/Contents/MacOS" "${APP_DIR}/Contents/Resources/public"

# 1. Generate AppIcon.icns from macos/AppIcon.png
mkdir -p "${ICONSET_DIR}"
SRC_ICON="${SCRIPT_DIR}/AppIcon.png"
for sz in 16 32 128 256 512; do
  sips -z "${sz}" "${sz}" "${SRC_ICON}" --out "${ICONSET_DIR}/icon_${sz}x${sz}.png" >/dev/null
  sz2=$((sz * 2))
  sips -z "${sz2}" "${sz2}" "${SRC_ICON}" --out "${ICONSET_DIR}/icon_${sz}x${sz}@2x.png" >/dev/null
done
iconutil -c icns "${ICONSET_DIR}" -o "${APP_DIR}/Contents/Resources/AppIcon.icns"

# 2. Publish .NET 8 single-file self-contained backend
PUBLISH_DIR="${STAGE_DIR}/backend"
dotnet publish "${SCRIPT_DIR}/LlamaPulse.MacBackend.csproj" \
  -c Release \
  -r "osx-${ARCH}" \
  --self-contained true \
  -o "${PUBLISH_DIR}"
cp "${PUBLISH_DIR}/llamapulse-backend" "${APP_DIR}/Contents/MacOS/llamapulse-backend"
chmod +x "${APP_DIR}/Contents/MacOS/llamapulse-backend"

# 3. Compile Swift WKWebView host
SWIFT_ARCH="${ARCH}"
if [[ "${ARCH}" == "x64" ]]; then
  SWIFT_ARCH="x86_64"
fi
SDK_PATH="$(xcrun --show-sdk-path)"
swiftc -O \
  -sdk "${SDK_PATH}" \
  -target "${SWIFT_ARCH}-apple-macos13.0" \
  -framework Cocoa \
  -framework WebKit \
  "${SCRIPT_DIR}/LlamaPulseHost.swift" \
  -o "${APP_DIR}/Contents/MacOS/LlamaPulse"
chmod +x "${APP_DIR}/Contents/MacOS/LlamaPulse"

# 4. Bundle Info.plist & public frontend assets
cp "${SCRIPT_DIR}/Info.plist" "${APP_DIR}/Contents/Info.plist"
cp "${REPO_ROOT}/public/index.html" \
   "${REPO_ROOT}/public/styles.css" \
   "${REPO_ROOT}/public/i18n.js" \
   "${REPO_ROOT}/public/app.js" \
   "${APP_DIR}/Contents/Resources/public/"

# 5. Ad-hoc codesign bundle
codesign --force --deep --sign - "${APP_DIR}"
EXPECTED_MACHO="arm64"
if [[ "${ARCH}" == "x64" ]]; then
  EXPECTED_MACHO="x86_64"
fi
for bin in "${APP_DIR}/Contents/MacOS/LlamaPulse" "${APP_DIR}/Contents/MacOS/llamapulse-backend"; do
  BIN_INFO="$(file "${bin}")"
  echo "    ${BIN_INFO}"
  if [[ "${BIN_INFO}" != *"${EXPECTED_MACHO}"* ]]; then
    echo "ERROR: expected ${EXPECTED_MACHO} Mach-O binary for ${bin}, got: ${BIN_INFO}" >&2
    exit 1
  fi
done
codesign --verify --deep --strict "${APP_DIR}"

# 6. Live macOS backend smoke test
echo "==> Running live macOS backend smoke test..."
SMOKE_BIN="${APP_DIR}/Contents/MacOS/llamapulse-backend"
if [[ "$(uname -m)" == "x86_64" && "${ARCH}" == "arm64" ]]; then
  echo "    (Cross-building arm64 on x86_64 host: publishing host x64 backend for live macOS smoke test)"
  dotnet publish "${SCRIPT_DIR}/LlamaPulse.MacBackend.csproj" \
    -c Release \
    -r "osx-x64" \
    --self-contained true \
    -o "${STAGE_DIR}/smoke_backend"
  SMOKE_BIN="${STAGE_DIR}/smoke_backend/llamapulse-backend"
  chmod +x "${SMOKE_BIN}"
fi
SMOKE_OUT="${STAGE_DIR}/smoke_out.txt"
SMOKE_ERR="${STAGE_DIR}/smoke_err.txt"
SMOKE_FIFO="${STAGE_DIR}/smoke_stdin"
mkfifo "${SMOKE_FIFO}"
"${SMOKE_BIN}" --public-dir "${APP_DIR}/Contents/Resources/public" < "${SMOKE_FIFO}" > "${SMOKE_OUT}" 2> "${SMOKE_ERR}" &
BACKEND_PID=$!
exec 3>"${SMOKE_FIFO}"

cleanup_smoke() {
  exec 3>&- || true
  wait "${BACKEND_PID}" 2>/dev/null || true
}
trap cleanup_smoke EXIT

READY_LINE=""
for _ in $(seq 1 40); do
  if [[ -s "${SMOKE_OUT}" ]]; then
    READY_LINE="$(head -n 1 "${SMOKE_OUT}")"
    break
  fi
  if ! kill -0 "${BACKEND_PID}" 2>/dev/null; then
    echo "Backend exited early! stderr:" >&2
    cat "${SMOKE_ERR}" >&2 || true
    exit 1
  fi
  sleep 0.25
done

if [[ -z "${READY_LINE}" ]]; then
  echo "Backend did not emit ready JSON! stderr:" >&2
  cat "${SMOKE_ERR}" >&2 || true
  exit 1
fi

PORT="$(python3 -c 'import json,sys; print(json.loads(sys.argv[1])["port"])' "${READY_LINE}")"
TOKEN="$(python3 -c 'import json,sys; print(json.loads(sys.argv[1])["token"])' "${READY_LINE}")"
echo "    Backend ready on 127.0.0.1:${PORT}"

# Probe API endpoints using session cookie
COOKIE_JAR="${STAGE_DIR}/cookies.txt"
curl -sfSL -b "${COOKIE_JAR}" -c "${COOKIE_JAR}" -o /dev/null "http://127.0.0.1:${PORT}/auth?token=${TOKEN}"
STATE_JSON="$(curl -sfS -b "${COOKIE_JAR}" "http://127.0.0.1:${PORT}/api/state")"
curl -sfS -b "${COOKIE_JAR}" "http://127.0.0.1:${PORT}/api/chats" >/dev/null
curl -sfS -b "${COOKIE_JAR}" "http://127.0.0.1:${PORT}/api/app/version" >/dev/null
SSE_SAMPLE="$(curl -sfS --max-time 2 -b "${COOKIE_JAR}" "http://127.0.0.1:${PORT}/api/events" || true)"

python3 - "${STATE_JSON}" "${SSE_SAMPLE}" <<'PY'
import json, sys
state = json.loads(sys.argv[1])
sse = sys.argv[2]
eng = state.get("engine", {})
hw = state.get("hardware", {})
assert eng.get("platform") == "macos", f"expected macos engine platform, got {eng.get('platform')}"
assert hw.get("platform") == "macos", f"expected macos hw platform, got {hw.get('platform')}"
assert hw.get("cpuPhysicalCores", 0) > 0, f"expected cpuPhysicalCores > 0, got {hw.get('cpuPhysicalCores')}"
assert "event: init" in sse, f"SSE init event missing: {sse[:200]}"
print(f"    Smoke OK: gpu={hw.get('gpuName')} vramTotalMiB={hw.get('vramTotalMiB')} cores={hw.get('cpuPhysicalCores')} ramGB={hw.get('ramTotalGB')}")
PY

# Trigger clean shutdown by closing stdin
exec 3>&-
wait "${BACKEND_PID}"
SMOKE_RC=$?
trap - EXIT
if [[ "${SMOKE_RC}" -ne 0 ]]; then
  echo "Backend exited with non-zero code ${SMOKE_RC}" >&2
  cat "${SMOKE_ERR}" >&2 || true
  exit 1
fi
echo "    Clean shutdown OK (exit 0)"

# 7. Package .dmg with /Applications symlink
DMG_STAGE="${STAGE_DIR}/dmg_root"
mkdir -p "${DMG_STAGE}"
cp -R "${APP_DIR}" "${DMG_STAGE}/${APP_NAME}"
ln -s /Applications "${DMG_STAGE}/Applications"

hdiutil create \
  -volname "LlamaPulse Studio" \
  -srcfolder "${DMG_STAGE}" \
  -ov \
  -format UDZO \
  "${DMG_PATH}"

SHA_HEX="$(shasum -a 256 "${DMG_PATH}" | awk '{print $1}')"
echo "${SHA_HEX}  $(basename "${DMG_PATH}")" > "${DMG_PATH}.sha256"

rm -rf "${STAGE_DIR}"
echo "==> Done: ${DMG_PATH}"
echo "    SHA256: ${SHA_HEX}"
