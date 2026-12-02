#!/usr/bin/env bash
# Builds the plugin and packages it as a Jellyfin plugin zip in dist/.
# The version comes from build.yaml. Prints the zip's path and MD5 checksum as
# key=value lines on stdout (build output goes to stderr).
#
# Usage: scripts/package-plugin.sh
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
read -r VERSION ARTIFACTS < <(python3 - "${ROOT}/build.yaml" <<'EOF'
import sys, yaml
build = yaml.safe_load(open(sys.argv[1]))
print(build["version"], ",".join(build["artifacts"]))
EOF
)
DIST="${ROOT}/dist"
PUBLISH="${DIST}/publish"
ZIP="${DIST}/opal-companion_${VERSION}.zip"

rm -rf "${PUBLISH}" "${ZIP}"
dotnet publish "${ROOT}/Opal.Plugin/Opal.Plugin.csproj" -c Release -o "${PUBLISH}" \
  -p:Version="${VERSION%.*}" -p:AssemblyVersion="${VERSION}" -p:FileVersion="${VERSION}" >&2

# Jellyfin provides its own assemblies; shipping copies would break the server.
if compgen -G "${PUBLISH}/Jellyfin.*.dll" > /dev/null || compgen -G "${PUBLISH}/MediaBrowser.*.dll" > /dev/null; then
  echo "Refusing to package Jellyfin's own assemblies:" >&2
  ls "${PUBLISH}"/Jellyfin.*.dll "${PUBLISH}"/MediaBrowser.*.dll 2>/dev/null >&2
  exit 1
fi

IFS=, read -r -a FILES <<< "${ARTIFACTS}"
(cd "${PUBLISH}" && zip -q -X "${ZIP}" "${FILES[@]}")
rm -rf "${PUBLISH}"

echo "zip=${ZIP}"
echo "md5=$(md5sum "${ZIP}" | cut -d ' ' -f 1)"
