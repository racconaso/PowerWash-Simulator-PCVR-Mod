using MelonLoader;
using UnityEngine;

namespace PowerWashVR.Game;

// Canvases the flat game draws "on the camera": Screen Space - Camera
// canvases, and world-space canvases hanging under the player's camera. In a
// headset each of these is a flat sheet floating in front of the face (the
// screen-space overlay ones are handled by UiPresenter). While you play they
// are switched off - the wrist display carries the HUD - and switched back on
// for menus and when VR stops.
internal sealed class FaceHud
{
    private readonly MelonLogger.Instance log;
    private readonly List<Canvas> off = new();
    private readonly HashSet<string> logged = new();
    private float nextScan;
    private int scans;

    internal FaceHud(MelonLogger.Instance log)
    {
        this.log = log;
    }

    internal void Update(PlayerRig rig, UiPresenter ui, UiMode mode, bool active)
    {
        if (!active || mode != UiMode.Gameplay)
        {
            Restore();
            return;
        }

        // Kept off: the game switches its HUD canvases back on as it pleases.
        for (var index = off.Count - 1; index >= 0; index--)
        {
            var canvas = off[index];
            if (canvas is null || canvas == null)
            {
                off.RemoveAt(index);
                continue;
            }

            if (canvas.enabled)
                canvas.enabled = false;
        }

        var now = Time.unscaledTime;
        if (now < nextScan)
            return;
        nextScan = now + (scans++ < 10 ? 1f : 3f);

        try
        {
            var camera = rig.CameraTransform;
            var root = ui.Root;
            var all = Compat.FindAll<Canvas>();
            for (var index = 0; index < all.Length; index++)
            {
                var canvas = all[index];
                if (canvas is null || canvas == null || !canvas.enabled || !canvas.isRootCanvas)
                    continue;
                if (root is not null && canvas.Pointer == root.Pointer)
                    continue;
                if (Ours(canvas.transform))
                    continue;

                var onCamera = canvas.renderMode == RenderMode.ScreenSpaceCamera
                    || (canvas.renderMode == RenderMode.WorldSpace && camera is not null && canvas.transform.IsChildOf(camera));
                if (!onCamera)
                    continue;

                // The game's own wheels have a canvas of their own: left alone.
                if (canvas.GetComponentInChildren<Il2CppPWS.UI.RadialMenu>(true) is not null)
                    continue;

                canvas.enabled = false;
                off.Add(canvas);
                var path = Path(canvas.transform);
                if (logged.Add(path))
                    log.Msg($"hud: \"{path}\" ({canvas.renderMode}) switched off while playing (it floats in front of the face)");
            }
        }
        catch
        {
            // Next scan.
        }
    }

    internal void Restore()
    {
        if (off.Count == 0)
            return;
        foreach (var canvas in off)
        {
            if (canvas is not null && canvas != null)
                canvas.enabled = true;
        }

        off.Clear();
        nextScan = 0f;
        scans = 0;
    }

    private static bool Ours(Transform node)
    {
        for (var at = node; at is not null && at != null; at = at.parent)
        {
            if (at.name.StartsWith("PowerWashVR", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static string Path(Transform node)
    {
        var path = node.name;
        for (var at = node.parent; at is not null && at != null; at = at.parent)
            path = at.name + "/" + path;
        return path;
    }
}
