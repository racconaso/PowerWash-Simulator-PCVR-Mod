#!/usr/bin/env bash
# PowerWash VR - Linux uninstaller: removes the mod from the game folder.
# MelonLoader stays unless you pass --remove-melonloader, because other mods
# may use it. The game's own OpenXR files stay (they belong to the game), and
# so does the .NET runtime in the Proton prefix (harmless).
#
#   bash uninstall.sh [--remove-melonloader] [path/to/PowerWash Simulator]

set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
EXE="PowerWashSimulator.exe"
FOLDER="PowerWash Simulator"

REMOVE_ML=0
GAME=""
for arg in "$@"; do
  case "$arg" in
    --remove-melonloader) REMOVE_ML=1 ;;
    *) GAME="$arg" ;;
  esac
done

# Found the same way as the installer does: next to this script, one folder
# up, or in any Steam library.
if [ -z "$GAME" ]; then
  if [ -f "$HERE/$EXE" ]; then GAME="$HERE"; fi
  if [ -z "$GAME" ] && [ -f "$HERE/../$EXE" ]; then GAME="$(cd "$HERE/.." && pwd)"; fi
fi
libraries() {
  for root in "$HOME/.steam/steam" "$HOME/.local/share/Steam" "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam" "$HOME/snap/steam/common/.local/share/Steam"; do
    [ -d "$root/steamapps" ] || continue
    printf '%s\n' "$root"
    vdf="$root/steamapps/libraryfolders.vdf"
    [ -f "$vdf" ] && sed -n 's/.*"path"[[:space:]]*"\([^"]*\)".*/\1/p' "$vdf" || true
  done | awk '!seen[$0]++'
}
if [ -z "$GAME" ]; then
  while read -r lib; do
    if [ -f "$lib/steamapps/common/$FOLDER/$EXE" ]; then GAME="$lib/steamapps/common/$FOLDER"; break; fi
  done < <(libraries)
fi
[ -n "$GAME" ] && [ -f "$GAME/$EXE" ] || { echo "PowerWash Simulator was not found. Run: bash uninstall.sh \"/path/to/$FOLDER\""; exit 1; }
echo "Game: $GAME"

rm -f  "$GAME/Mods/PowerWashVR.dll" "$GAME/Mods/PowerWashVR.dll.old" "$GAME/Mods/PowerWashVR.dll.new"
rmdir "$GAME/Mods" 2>/dev/null || true
if [ "$REMOVE_ML" -eq 1 ]; then
  rm -f  "$GAME/version.dll"
  rm -rf "$GAME/MelonLoader"
  echo "Removed PowerWash VR and MelonLoader. Also clear the game's Launch Options in Steam (the WINEDLLOVERRIDES line)."
else
  echo "Removed PowerWash VR. The game runs flat again. (MelonLoader stays; pass --remove-melonloader to remove it too.)"
fi
echo "Your mod settings stay in $GAME/UserData (delete it too for a clean slate)."
