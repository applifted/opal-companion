#!/usr/bin/env bash
# Renders the plugin artwork in assets/ from the Opal mark in assets/source/opal-mark.png.
# The mark and background match the Opal app icon (OpalMobile/AppIcon.icon in applifted/opal).
# Everything is drawn in Display P3, the mark's colour space, and tagged with its profile.
#
# Requires ImageMagick 6 or 7 and the Inter Display font.
# Usage: scripts/render-artwork.sh
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
MARK="${ROOT}/assets/source/opal-mark.png"
OUT="${ROOT}/assets"
IM="$(command -v magick || command -v convert)"
WORK="$(mktemp -d)"
trap 'rm -rf "${WORK}"' EXIT

# App icon background: black at the top to deep purple at the bottom (Display P3).
TOP="rgb(0,0,0)"
BOTTOM="rgb(33,25,64)"
TITLE_FONT="Inter-Display-SemiBold"
BODY_FONT="Inter-Display-Regular"

"${IM}" "${MARK}" "${WORK}/p3.icc"

# Background of the given size.
background() { "${IM}" -size "$1" "gradient:${TOP}-${BOTTOM}" "$2"; }

# Mark scaled to a height, shifted right like the app icon so the play shape looks centred.
place_mark() { # canvas, mark height, x centre, y centre, output
  local height="$2" width shift
  width=$(( height * 972 / 1024 ))
  shift=$(( width * 58 / 1000 ))
  "${IM}" "$1" \( "${MARK}" -resize "x${height}" \) -gravity northwest \
    -geometry "+$(( $3 - width / 2 + shift ))+$(( $4 - height / 2 ))" -composite "$5"
}

# Tag with Display P3 without converting the pixel values.
finish() { "${IM}" "$1" -depth 8 +profile '*' -profile "${WORK}/p3.icc" -define png:exclude-chunks=date,time "$2"; }

# Icon: the app icon composition, rounded, 512 px.
background 1024x1024 "${WORK}/icon-bg.png"
place_mark "${WORK}/icon-bg.png" 728 512 512 "${WORK}/icon.png"
"${IM}" -size 1024x1024 xc:none -fill white -draw "roundrectangle 0,0,1023,1023,225,225" "${WORK}/mask.png"
"${IM}" "${WORK}/icon.png" "${WORK}/mask.png" -alpha off -compose CopyOpacity -composite -resize 512x512 "${WORK}/icon-512.png"
finish "${WORK}/icon-512.png" "${OUT}/icon.png"

# Catalogue image: landscape, mark only (Jellyfin shows the plugin name under it).
background 1280x720 "${WORK}/thumb-bg.png"
place_mark "${WORK}/thumb-bg.png" 400 640 360 "${WORK}/thumb.png"
finish "${WORK}/thumb.png" "${OUT}/thumb.png"

# GitHub social preview: mark and name.
background 1280x640 "${WORK}/social-bg.png"
place_mark "${WORK}/social-bg.png" 300 300 320 "${WORK}/social.png"
"${IM}" "${WORK}/social.png" -fill white -font "${TITLE_FONT}" -pointsize 84 -gravity northwest \
  -annotate +500+218 "Opal Companion" \
  -fill "rgb(201,195,224)" -font "${BODY_FONT}" -pointsize 38 \
  -annotate +504+338 "Jellyfin plugin for the Opal app" "${WORK}/social-text.png"
finish "${WORK}/social-text.png" "${OUT}/social-preview.png"

echo "Rendered icon.png, thumb.png and social-preview.png in ${OUT}"
