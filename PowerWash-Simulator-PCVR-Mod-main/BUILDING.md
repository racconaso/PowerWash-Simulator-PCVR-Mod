# Building PowerWash VR (PowerWash Simulator 1)

## What you need
- Windows, with PowerWash Simulator installed through Steam.
- The .NET SDK (6.0 or newer): https://dotnet.microsoft.com/download
- MelonLoader 0.7.3 installed in the game, and the game started **once** with it. That first start generates `MelonLoader\Il2CppAssemblies`, which the project compiles against. The easiest way is to run `installer\Install.cmd` once.

## Build
From this folder:

```
dotnet build PowerWashVR.csproj -c Release -p:GamePath="C:\Program Files (x86)\Steam\steamapps\common\PowerWash Simulator"
```

Use your own game folder for `GamePath` if the game is in another Steam library. The mod is written to `bin\Release\net6.0\PowerWashVR.dll`. Copy it to `<game>\Mods\PowerWashVR.dll`.

About 300 `CA1416` warnings are normal. Only `error CS…` lines matter.

## Layout
- `src/`: the mod.
  - `Mod.cs`: the entry point; `Mod.Version` is the release number the auto-updater compares.
  - `OpenXR/`: drives the game's own Unity OpenXR plugin.
  - `Game/`: everything that changes the game. Harmony patches are in `Game/Patches.cs` and are installed only once VR runs.
  - `Updater.cs`: the auto-updater (GitHub releases, `Update-Files.zip`).
- `installer/`: Windows install and uninstall scripts (`.cmd` runs the `.ps1`).
- `installer-linux/`: Linux (Steam + Proton) install and uninstall scripts.

## Releases
- Raise `Mod.Version` in `src/Mod.cs` and tag the release with the same number.
- Attach `Update-Files.zip` with `Mods/PowerWashVR.dll` at its top level; the auto-updater installs that file for players on an older version.
