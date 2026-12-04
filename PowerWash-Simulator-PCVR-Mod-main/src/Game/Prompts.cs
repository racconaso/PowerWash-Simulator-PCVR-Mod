using MelonLoader;

namespace PowerWashVR.Game;

// The second game swapped its button glyphs for VR controller glyphs. The
// first game draws its prompts from ControllerTemplateGlyphs per Rewired
// controller; with the keyboard and mouse switched off it falls back to its
// gamepad glyphs, which is close enough. Nothing is patched.
internal static class Prompts
{
    internal static void Install(HarmonyLib.Harmony harmony, MelonLogger.Instance logger)
    {
    }
}
