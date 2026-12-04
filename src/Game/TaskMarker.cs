using MelonLoader;

namespace PowerWashVR.Game;

// The second game's task finder (a marker over the next dirty part) has no
// counterpart in the first game, so nothing is drawn; the class stays so the
// frame order is the same as in the second game's version.
internal sealed class TaskMarker
{
    internal TaskMarker(MelonLogger.Instance log)
    {
    }

    internal void Update(PlayerRig rig, GameState state)
    {
    }

    internal void Reapply(PlayerRig rig)
    {
    }
}
