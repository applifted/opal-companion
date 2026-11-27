#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
DOTNET_BIN="${DOTNET_BIN:-$([ -x /opt/homebrew/opt/dotnet@10/bin/dotnet ] && echo /opt/homebrew/opt/dotnet@10/bin/dotnet || command -v dotnet)}"
VERSION="${1:-1.1.0.0}"
ABI="${JELLYFIN_ABI:-12.4.0.0}"
OUT_DIR="${ROOT}/dist"
PUBLISH_DIR="${OUT_DIR}/publish"
STAGE_DIR="${OUT_DIR}/stage"
ZIP_NAME="chroma-companion_${VERSION}.zip"
ZIP_PATH="${OUT_DIR}/${ZIP_NAME}"

rm -rf "${PUBLISH_DIR}" "${STAGE_DIR}" "${ZIP_PATH}"
mkdir -p "${STAGE_DIR}"

"${DOTNET_BIN}" publish "${ROOT}/Chroma.Plugin/Chroma.Plugin.csproj" -c Release -o "${PUBLISH_DIR}"

# Copy Chroma.Plugin.dll and its non-Jellyfin runtime dependencies (e.g. YoutubeExplode, AngleSharp).
for dll in "${PUBLISH_DIR}"/*.dll; do
  base="$(basename "${dll}")"
  case "${base}" in
    Jellyfin.*|MediaBrowser.*)
      echo "Refusing to bundle Jellyfin host assembly: ${base}" >&2
      exit 1
      ;;
    *)
      cp "${dll}" "${STAGE_DIR}/"
      ;;
  esac
done

echo "Packaged assemblies:"
ls -lh "${STAGE_DIR}"

(cd "${STAGE_DIR}" && zip -q -r "${ZIP_PATH}" ./*.dll)
rm -rf "${PUBLISH_DIR}" "${STAGE_DIR}"

if command -v md5 >/dev/null 2>&1; then
  CHECKSUM="$(md5 -q "${ZIP_PATH}")"
else
  CHECKSUM="$(md5sum "${ZIP_PATH}" | awk '{print $1}')"
fi

echo "Built plugin archive: ${ZIP_PATH}"
echo "Version: ${VERSION}"
echo "Target ABI: ${ABI}"
echo "MD5 Checksum: ${CHECKSUM}"
