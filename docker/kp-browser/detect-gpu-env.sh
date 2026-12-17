#!/usr/bin/env bash
set -euo pipefail

# Generates compose.gpu.override.yml for kp-capture services by probing /dev/dri/renderD* on the host.
OUT_FILE="${1:-compose.gpu.override.yml}"
SERVICES="${KP_GPU_SERVICES:-kp-capture-tox kp-capture-shield kp-capture-3}"

NODE=""
for cand in /dev/dri/renderD*; do
  if [ -e "$cand" ]; then
    NODE="$cand"
    break
  fi
done

if [ -z "$NODE" ]; then
  cat > "$OUT_FILE" << 'EOF'
services: {}
EOF
  echo "gpu=none vaapi=0 override=$OUT_FILE"
  exit 0
fi

GID_NUM="$(stat -c '%g' "$NODE")"
NAME="$(basename "$NODE")"
VENDOR=""
if [ -r "/sys/class/drm/$NAME/device/vendor" ]; then
  VENDOR="$(tr '[:upper:]' '[:lower:]' < "/sys/class/drm/$NAME/device/vendor" | tr -d '[:space:]')"
fi

DRIVER="auto"
case "$VENDOR" in
  0x1002) DRIVER="radeonsi" ;;
  0x8086) DRIVER="iHD" ;;
esac

{
  echo "services:"
  for svc in $SERVICES; do
    cat << EOF
  $svc:
    devices:
      - $NODE:$NODE
    group_add:
      - "$GID_NUM"
    environment:
      HOME_KP_CHROME_VAAPI: "1"
      LIBVA_DRIVER_NAME: "$DRIVER"
EOF
  done
} > "$OUT_FILE"

echo "gpu=$NODE gid=$GID_NUM vendor=${VENDOR:-unknown} driver=$DRIVER override=$OUT_FILE"
