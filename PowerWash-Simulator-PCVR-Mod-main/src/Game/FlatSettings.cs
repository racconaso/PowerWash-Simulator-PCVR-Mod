using MelonLoader;

namespace PowerWashVR.Game;

// In the second game this added the mod's rows (Auto Detect SteamVR)
// to the game's own settings pages. Here the mod's rows are added by VrSettings
// (VR GRAPHICS / VR CONTROLS / VR SETTINGS) while VR runs.
internal sealed class FlatSettings
{
    private readonly MelonLogger.Instance log;

    internal FlatSettings(MelonLogger.Instance log)
    {
        this.log = log;
    }

    internal void Update(Settings settings)
    {
    }
}
