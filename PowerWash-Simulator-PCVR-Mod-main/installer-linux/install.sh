#!/usr/bin/env bash
# PowerWash VR - Linux installer (Steam + Proton)
#
# PowerWash VR for PowerWash Simulator (the first game).
# Puts into the PowerWash Simulator folder:
#   1. MelonLoader v0.7.3 (the mod loader)          - from its GitHub release
#   2. Mods/PowerWashVR.dll (this mod)              - from this folder
# (the game already ships Unity's OpenXR plugin, which the mod uses)
# and the .NET 6 runtime (x64, Windows) into the game's Proton prefix, which
# MelonLoader needs. The MelonLoader download is checked against a known
# SHA-256. Nothing is installed outside the game folder and its Proton prefix.
#
#   bash install.sh [path/to/PowerWash Simulator]
#
# Needs: curl, unzip, sha256sum. The game must have been started once
# through Steam (that creates its Proton prefix).

set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
EXE="PowerWashSimulator.exe"
FOLDER="PowerWash Simulator"

ML_URL="https://github.com/LavaGang/MelonLoader/releases/download/v0.7.3/MelonLoader.x64.zip"
ML_SHA="5b2b2f3d1cd42b59ec886c5bdc2663edae87a0097a4f4a8f58c0965a99dda416"
DOTNET_URL="https://builds.dotnet.microsoft.com/dotnet/Runtime/6.0.36/dotnet-runtime-6.0.36-win-x64.zip"

say()  { printf '%s\n' "$*"; }
ok()   { printf '\033[32m%s\033[0m\n' "$*"; }
warn() { printf '\033[33m%s\033[0m\n' "$*"; }
fail() { printf '\n\033[31m%s\033[0m\n\n' "$*"; exit 1; }
hash() { sha256sum "$1" | cut -d' ' -f1; }

for tool in curl unzip sha256sum; do
  command -v "$tool" >/dev/null 2>&1 || fail "'$tool' is needed (install it with your package manager)."
done

# ---- find the game -------------------------------------------------------
steam_roots() {
  for root in "$HOME/.steam/steam" "$HOME/.local/share/Steam" "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam" "$HOME/snap/steam/common/.local/share/Steam"; do
    [ -d "$root/steamapps" ] && printf '%s\n' "$root"
  done
}

libraries() {
  steam_roots | while read -r root; do
    printf '%s\n' "$root"
    vdf="$root/steamapps/libraryfolders.vdf"
    [ -f "$vdf" ] && sed -n 's/.*"path"[[:space:]]*"\([^"]*\)".*/\1/p' "$vdf" || true
  done | awk '!seen[$0]++'
}

GAME="${1:-}"
LIB=""
if [ -z "$GAME" ]; then
  if [ -f "$HERE/$EXE" ]; then GAME="$HERE"; fi
  if [ -z "$GAME" ] && [ -f "$HERE/../$EXE" ]; then GAME="$(cd "$HERE/.." && pwd)"; fi
  if [ -z "$GAME" ]; then
    while read -r lib; do
      candidate="$lib/steamapps/common/$FOLDER"
      if [ -f "$candidate/$EXE" ]; then GAME="$candidate"; LIB="$lib"; break; fi
    done < <(libraries)
  fi
fi
[ -n "$GAME" ] && [ -f "$GAME/$EXE" ] || fail "PowerWash Simulator was not found. Run: bash install.sh \"/path/to/$FOLDER\""
GAME="$(cd "$GAME" && pwd)"
[ -n "$LIB" ] || LIB="$(cd "$GAME/../../.." && pwd)"
say "Game: $GAME"

[ -f "$HERE/Mods/PowerWashVR.dll" ] || fail "Mods/PowerWashVR.dll is missing next to this script."

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

# ---- 1. MelonLoader ----------------------------------------------------------
if [ -f "$GAME/version.dll" ] && [ -f "$GAME/MelonLoader/net6/MelonLoader.dll" ]; then
  say "MelonLoader: already installed"
else
  say "MelonLoader 0.7.3:"
  curl -fL --progress-bar -o "$TMP/ml.zip" "$ML_URL"
  [ "$(hash "$TMP/ml.zip")" = "$ML_SHA" ] || fail "The MelonLoader download does not match its known checksum. Nothing was changed."
  unzip -oq "$TMP/ml.zip" -d "$GAME"
  ok "  installed"
fi

# ---- 2. The mod --------------------------------------------------------------
mkdir -p "$GAME/Mods"
cp -f "$HERE/Mods/PowerWashVR.dll" "$GAME/Mods/PowerWashVR.dll"
ok "PowerWash VR: installed"

# ---- 3. .NET 6 in the Proton prefix -----------------------------------------
APPID=""
for manifest in "$LIB"/steamapps/appmanifest_*.acf; do
  [ -f "$manifest" ] || continue
  if grep -q "\"installdir\"[[:space:]]*\"$FOLDER\"" "$manifest"; then
    APPID="$(basename "$manifest" .acf)"; APPID="${APPID#appmanifest_}"; break
  fi
done
PFX=""
[ -n "$APPID" ] && PFX="$LIB/steamapps/compatdata/$APPID/pfx"
if [ -n "$PFX" ] && [ -d "$PFX/drive_c" ]; then
  DOTNET="$PFX/drive_c/Program Files/dotnet"
  if ls "$DOTNET/shared/Microsoft.NETCore.App" 2>/dev/null | grep -q '^6\.'; then
    say ".NET 6 runtime: already in the Proton prefix"
  else
    say ".NET 6 runtime (into the Proton prefix):"
    if curl -fL --progress-bar -o "$TMP/dotnet.zip" "$DOTNET_URL" && unzip -tq "$TMP/dotnet.zip" >/dev/null 2>&1; then
      mkdir -p "$DOTNET"
      unzip -oq "$TMP/dotnet.zip" -d "$DOTNET"
      ok "  installed"
    elif command -v protontricks >/dev/null 2>&1; then
      warn "  direct download failed; using protontricks (this can take a few minutes)"
      protontricks "$APPID" -q dotnet6 && ok "  installed" || warn "  protontricks did not finish: run  protontricks $APPID dotnet6  yourself"
    else
      warn "  could not be downloaded. Install it yourself, then start the game:"
      warn "    protontricks $APPID dotnet6"
      warn "  (or unzip $DOTNET_URL into the prefix's C:\\Program Files\\dotnet)"
    fi
  fi
else
  warn "The game's Proton prefix was not found (start the game once through Steam, then run this again),"
  warn "or install .NET 6 into it yourself:  protontricks ${APPID:-<appid>} dotnet6"
fi

say ""
ok "Done. One more step in Steam:"
say "  Right-click PowerWash Simulator > Properties > General > Launch Options, and enter:"
say ""
say '      WINEDLLOVERRIDES="version=n,b" %command%'
say ""
say "  (Proton loads MelonLoader's version.dll only with that.) Then start SteamVR and the game."
say "  The first launch takes a minute while MelonLoader prepares itself."
