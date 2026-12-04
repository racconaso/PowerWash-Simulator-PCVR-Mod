PowerWash VR for PowerWash Simulator (the first game) - Linux (Steam + Proton)

Install
  1. Start the game once through Steam (that creates its Proton prefix), then close it.
  2. Run:  bash install.sh
     It finds the game through Steam, installs MelonLoader 0.7.3, copies
     Mods/PowerWashVR.dll into the game and puts the .NET 6 runtime that
     MelonLoader needs into the game's Proton prefix.
     Needs curl, unzip and sha256sum.
  3. In Steam: right-click PowerWash Simulator > Properties > General >
     Launch Options, and enter:
         WINEDLLOVERRIDES="version=n,b" %command%

Play
  VR: start SteamVR first, then the game.
  Without a headset: just start the game. It runs flat, and you still see VR
  players' hands, washer and backpack.

Updates
  At each game start the mod looks for a newer release on GitHub and installs
  it; the new version is used from the next start. Switch "Mod Auto-Updates"
  off in the VR settings to stop this.

Multiplayer
  Every player needs this same version.

Uninstall
  Run:  bash uninstall.sh
  (add --remove-melonloader to remove MelonLoader too, then clear the Launch
  Options line in Steam).

Problems: send <game>/MelonLoader/Latest.log.
