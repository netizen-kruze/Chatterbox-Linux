#!/usr/bin/env bash
# Build the Chatterbox release for Linux: one self-contained linux-x64
# file — the .NET runtime, the interface and the speech natives are all
# inside it — written to releases/Chatterbox-<version>-linux-x64, checked,
# and signed: <file>.manifest.json + <file>.manifest.sig go beside it and
# are uploaded with it (the in-app updater installs nothing without them).
# The binary installs itself into the app grid (--install), so nothing
# else ships beside it.
#
#   ./build.sh                 # Release, signed
#   ./build.sh Debug
#   ./build.sh --no-sign       # a local build that will not be published
#
# The private signing key is never in this repository. Its path comes from
# CHATTERBOX_SIGNING_KEY, else (under WSL) the Windows profile's
# Claude\Keys\chatterbox-release-signing.pem, else
# ~/Claude/Keys/chatterbox-release-signing.pem.
set -euo pipefail
cd "$(dirname "$0")"
CONFIG=Release
SIGN=1
for arg in "$@"; do
  case "$arg" in
    --no-sign) SIGN=0 ;;
    -*) echo "unknown option: $arg"; exit 2 ;;
    *) CONFIG="$arg" ;;
  esac
done
PROJ=src/Chatterbox/Chatterbox.csproj
VER="$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' "$PROJ" | head -n 1)"
[ -n "$VER" ] || { echo "No <Version> in the csproj."; exit 1; }

signing_key() {
  if [ -n "${CHATTERBOX_SIGNING_KEY:-}" ]; then echo "$CHATTERBOX_SIGNING_KEY"; return; fi
  local rel=Claude/Keys/chatterbox-release-signing.pem
  if grep -qi microsoft /proc/version 2>/dev/null; then
    # WSL: the Windows profile's copy. Asked of Windows when interop works…
    local winprofile=""
    if command -v cmd.exe >/dev/null 2>&1 && command -v wslpath >/dev/null 2>&1; then
      winprofile="$(cd /mnt/c 2>/dev/null && cmd.exe /c 'echo %USERPROFILE%' 2>/dev/null | tr -d '\r')" || winprofile=""
    fi
    if [ -n "$winprofile" ] && [ -f "$(wslpath "$winprofile")/$rel" ]; then echo "$(wslpath "$winprofile")/$rel"; return; fi
    # …else the one profile under /mnt/c/Users that has the key.
    local found=() f
    for f in /mnt/c/Users/*/"$rel"; do [ -f "$f" ] && found+=("$f"); done
    if [ "${#found[@]}" -eq 1 ]; then echo "${found[0]}"; return; fi
  fi
  echo "$HOME/$rel"
}

if [ "$SIGN" = 1 ]; then
  KEY="$(signing_key)"
  [ -f "$KEY" ] || { echo "Signing key not found: $KEY (set CHATTERBOX_SIGNING_KEY, or --no-sign for a local build)"; exit 1; }
fi

rm -rf publish
echo "==> Publishing Chatterbox $VER ($CONFIG, linux-x64, self-contained, single file)"
dotnet publish "$PROJ" -c "$CONFIG" -r linux-x64 --self-contained -o publish \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -p:DebugType=embedded

mkdir -p releases
OUT="releases/Chatterbox-$VER-linux-x64"
cp publish/Chatterbox "$OUT"
chmod 0755 "$OUT" publish/Chatterbox

# The release must be what the updater and a first-time user expect: one
# x86-64 ELF program, not a script or an empty file.
if [ "$(head -c 4 "$OUT" | od -An -c | tr -d ' ')" != '177ELF' ]; then
  echo "Unexpected release file: $OUT is not an ELF program"; exit 1
fi

rm -f "$OUT.manifest.json" "$OUT.manifest.sig"
if [ "$SIGN" = 1 ]; then
  SIGNER=tools/ReleaseSigner/ReleaseSigner.csproj
  SHALINE="$(dotnet run --project "$SIGNER" -c Release -- sign "$OUT" "$VER" "$KEY" linux-x64)"
  # The check the app itself makes, with the key built into it.
  dotnet run --project "$SIGNER" -c Release --no-build -- verify "$OUT" -
  echo "==> Signed. Release-notes line (read by versions before 1.8.0): $SHALINE"
else
  echo "==> NOT signed (--no-sign): the in-app updater will refuse this file"
fi
echo "==> Done: $OUT ($(du -h "$OUT" | cut -f1))"
echo "    SHA-256: $(sha256sum "$OUT" | cut -d' ' -f1)"
