using System.Linq;
using Il2CppPWS;
using MelonLoader;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.SceneManagement;

namespace PowerWashVR.Game;

// The main menu in the headset: instead of black (or the blue void), the
// first job's place - the garage of the van job - loaded around you, with
// the van itself taken away. Loaded when the main menu's buttons first come
// up, unloaded the moment you leave the menus for a level.
internal sealed class MenuGarage
{
    private const string SceneName = "Game_Vehicle_DirtBike";

    private readonly MelonLogger.Instance log;
    private AsyncOperationHandle<SceneInstance> handle;
    private bool loading, loaded, failed;
    private Scene scene;
    private float deadline;
    private Vector3 spot;
    private float spotYaw;
    private Camera? heldCamera;
    private int savedMask;
    private CameraClearFlags savedClear;
    private Color savedBackground;
    private float savedFar, savedNear;
    private bool logged, centred;
    private int heldFrames;

    internal MenuGarage(MelonLogger.Instance log)
    {
        this.log = log;
    }

    internal static bool Showing { get; private set; }

    // True while the garage is drawn (the void is then not wanted).
    internal bool Update(Camera camera, bool wanted)
    {
        if (!wanted)
        {
            // A load still running is finished, then unloaded straight away.
            if (loading)
            {
                try { Poll(); } catch { loading = false; }
            }

            Release();
            return false;
        }

        if (failed)
            return false;

        try
        {
            if (!loading && !loaded)
                Begin();
            if (loading)
                Poll();
            if (!loaded)
                return false;

            Hold(camera);
            Showing = true;
            return true;
        }
        catch (Exception exception)
        {
            failed = true;
            log.Warning($"menu garage: {exception.GetType().Name}: {exception.Message} - the blue backdrop instead");
            Release();
            return false;
        }
    }

    private void Begin()
    {
        GameLocation? location = null;
        foreach (var candidate in Resources.FindObjectsOfTypeAll<GameLocation>())
        {
            if (candidate is not null && candidate != null && candidate.SceneName == SceneName)
            {
                location = candidate;
                break;
            }
        }

        var reference = location?.SceneAssetReference;
        // (Its location may not be loaded in the menu: the scene's own
        // address then.)
        Il2CppSystem.Object key = reference is not null && reference.RuntimeKeyIsValid()
            ? reference.RuntimeKey
            : (Il2CppSystem.Object)(Il2CppSystem.String)("Assets/PWS/Content/Core/Scenes/Game/" + SceneName + ".unity");
        handle = Addressables.LoadSceneAsync(key, LoadSceneMode.Additive, true, 100);
        loading = true;
        deadline = Time.unscaledTime + 60f;
        log.Msg($"menu garage: loading {SceneName} behind the main menu");
    }

    private void Poll()
    {
        if (!handle.IsDone)
        {
            if (Time.unscaledTime > deadline)
            {
                failed = true;
                loading = false;
                log.Msg("menu garage: took too long to load; the blue backdrop instead");
            }

            return;
        }

        loading = false;
        if (handle.Status != AsyncOperationStatus.Succeeded)
        {
            failed = true;
            log.Msg("menu garage: could not be loaded; the blue backdrop instead");
            return;
        }

        scene = handle.Result.Scene;
        loaded = true;
        Strip();
    }

    // The van out, and everything you could pick up; the scene's own
    // cameras, canvases and event systems switched off (a second event system
    // took the menu's input away). You stand where the van usually is.
    private void Strip()
    {
        var roots = scene.GetRootGameObjects();
        var names = new List<string>();
        var van = new Bounds();
        var vanFound = false;
        var spawnFound = false;
        var anchor = Vector3.zero;
        var anchorFound = false;
        var spawn = Vector3.zero;
        var spawnYaw = 0f;
        foreach (var root in roots)
        {
            if (root is null || root == null)
                continue;
            names.Add(root.name);
            foreach (var node in root.GetComponentsInChildren<Transform>(true))
            {
                if (node is null || node == null)
                    continue;
                var name = node.name;
                if (IsVan(name) && name.StartsWith("WASH_", StringComparison.Ordinal) && !anchorFound)
                {
                    // The washable's own root: where it stands.
                    anchor = node.position;
                    anchorFound = true;
                }

                if (IsVan(name))
                {
                    foreach (var renderer in node.GetComponentsInChildren<Renderer>(true))
                    {
                        if (renderer is null || renderer == null)
                            continue;
                        if (!vanFound)
                        {
                            van = renderer.bounds;
                            vanFound = true;
                        }
                        else
                        {
                            van.Encapsulate(renderer.bounds);
                        }
                    }
                }
                else if (!spawnFound && (name.Contains("Spawn", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("PlayerStart", StringComparison.OrdinalIgnoreCase)))
                {
                    spawn = node.position;
                    spawnYaw = node.eulerAngles.y;
                    spawnFound = true;
                }
            }
        }

        var off = 0;
        foreach (var root in roots)
        {
            if (root is null || root == null)
                continue;
            foreach (var camera in root.GetComponentsInChildren<Camera>(true))
            {
                if (camera is not null && camera != null)
                    camera.enabled = false;
            }

            foreach (var canvas in root.GetComponentsInChildren<Canvas>(true))
            {
                if (canvas is not null && canvas != null && canvas.gameObject.activeSelf)
                {
                    canvas.gameObject.SetActive(false);
                    off++;
                }
            }

            foreach (var behaviour in root.GetComponentsInChildren<Behaviour>(true))
            {
                if (behaviour is null || behaviour == null)
                    continue;
                var type = behaviour.GetIl2CppType().Name;
                if (type is "EventSystem" or "StandaloneInputModule" or "InputSystemUIInputModule" or "RewiredStandaloneInputModule"
                    or "AudioListener" or "PhysicsRaycaster" or "GraphicRaycaster")
                {
                    behaviour.enabled = false;
                    off++;
                }
            }

            // Anything you could pick up or move.
            foreach (var movable in root.GetComponentsInChildren<BaseMovableItem>(true))
            {
                if (movable is not null && movable != null && movable.gameObject.activeSelf)
                {
                    movable.gameObject.SetActive(false);
                    off++;
                }
            }

            foreach (var node in root.GetComponentsInChildren<Transform>(true))
            {
                if (node is not null && node != null && IsVan(node.name) && node.gameObject.activeSelf)
                {
                    node.gameObject.SetActive(false);
                    off++;
                }
            }
        }

        // Where the game puts players at the start: the middle of its spawn
        // points (inside the playable area), facing as the first one does.
        var spawnRoot = roots.FirstOrDefault(root => root is not null && root != null && root.name == "SpawnPositions");
        var spawnCount = 0;
        var spawnSum = Vector3.zero;
        var firstYaw = 0f;
        if (spawnRoot is not null)
        {
            for (var child = 0; child < spawnRoot.transform.childCount; child++)
            {
                var point = spawnRoot.transform.GetChild(child);
                if (point is null || point == null)
                    continue;
                if (spawnCount == 0)
                    firstYaw = point.eulerAngles.y;
                spawnSum += point.position;
                spawnCount++;
            }
        }

        if (vanFound)
            HideShadows(roots, van);
        if (spawnCount > 0)
        {
            spot = spawnSum / spawnCount;
            spotYaw = firstYaw;
            log.Msg($"menu garage: standing at the middle of {spawnCount} player spawn point(s)");
        }
        else if (vanFound)
        {
            spot = anchorFound ? anchor : new Vector3(van.center.x, van.min.y, van.center.z);
            spotYaw = 180f;
            log.Msg("menu garage: no spawn points; standing where the bike is");
        }
        else if (spawnFound)
        {
            spot = spawn;
            spotYaw = spawnYaw + 180f;
            log.Msg("menu garage: no van found; standing at the player spawn");
        }
        else
        {
            spot = Vector3.zero;
            log.Msg("menu garage: no van or spawn found; standing at the scene's origin");
        }

        log.Msg($"menu garage: loaded ({roots.Length} root(s): {string.Join(", ", names.Take(12))}); {off} van part(s), pick-ups, cameras and UI switched off");
    }

    // A shadow blob or decal left under the washable, if it is a separate
    // object (a shadow baked into the floor's lighting stays).
    private void HideShadows(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<GameObject> roots, Bounds van)
    {
        var shadows = 0;
        foreach (var root in roots)
        {
            if (root is null || root == null)
                continue;
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer is null || renderer == null || !renderer.gameObject.activeInHierarchy)
                    continue;
                var name = renderer.name;
                var looksLikeShadow = name.Contains("Shadow", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Decal", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("_AO", StringComparison.Ordinal) || name.StartsWith("AO", StringComparison.Ordinal);
                var centre = renderer.bounds.center;
                if (looksLikeShadow && Mathf.Abs(centre.x - van.center.x) < van.extents.x + 0.5f
                    && Mathf.Abs(centre.z - van.center.z) < van.extents.z + 0.5f)
                {
                    renderer.gameObject.SetActive(false);
                    shadows++;
                }
            }
        }

        log.Msg(shadows == 0 ? "menu garage: no separate shadow under the washable (baked into the floor)" : $"menu garage: {shadows} shadow object(s) under the washable hidden");
    }

    private static bool IsVan(string name) =>
        name.Contains("PWVan", StringComparison.OrdinalIgnoreCase) || name.Contains("DirtBike", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("WASH_", StringComparison.Ordinal)
        || name.Contains("Van", StringComparison.Ordinal) && name.Contains("Wash", StringComparison.OrdinalIgnoreCase);

    // The menu's camera stood in the garage and drawing it.
    private void Hold(Camera camera)
    {
        if (heldCamera is not null && (heldCamera == null || heldCamera.Pointer != camera.Pointer))
            RestoreCamera();
        if (heldCamera is null)
        {
            heldCamera = camera;
            savedMask = camera.cullingMask;
            savedClear = camera.clearFlags;
            savedBackground = camera.backgroundColor;
            savedFar = camera.farClipPlane;
            savedNear = camera.nearClipPlane;
        }

        camera.cullingMask = ~0;
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = new Color(0.55f, 0.7f, 0.85f);
        // (Its scene is not made the active one - the game's own menu objects
        // must not land in it - so its sky light is lent here.)
        if (!ambientHeld)
        {
            ambientHeld = true;
            savedAmbientMode = RenderSettings.ambientMode;
            savedAmbient = RenderSettings.ambientLight;
        }

        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
        RenderSettings.ambientLight = new Color(0.5f, 0.5f, 0.55f);
        if (camera.farClipPlane < 500f)
            camera.farClipPlane = 500f;
        if (camera.nearClipPlane > 0.05f)
            camera.nearClipPlane = 0.05f;

        // The rig takes the camera's own placement as where the game wants
        // it, and puts the headset on top.
        var transform = camera.transform;
        // Where the view really was last frame (the headset's offset on top
        // of where it was put).
        var drawnAt = transform.position;
        var eye = spot + Vector3.up * 1.6f;
        var rotation = Quaternion.Euler(0f, spotYaw, 0f);
        var parent = transform.parent;
        if (parent is not null && parent != null)
        {
            transform.localPosition = parent.InverseTransformPoint(eye);
            transform.localRotation = Quaternion.Inverse(parent.rotation) * rotation;
        }
        else
        {
            transform.SetPositionAndRotation(eye, rotation);
        }

        // Once it has been drawn: wherever you physically stand in your room,
        // the view starts on the spot.
        if (!centred && ++heldFrames >= 3)
        {
            centred = true;
            var off = drawnAt - eye;
            off.y = 0f;
            spot -= off;
        }

        if (!logged)
        {
            logged = true;
            log.Msg($"menu garage: shown around the main menu (at {spot.x:0.0}, {spot.y:0.0}, {spot.z:0.0})");
        }
    }

    private bool ambientHeld;
    private UnityEngine.Rendering.AmbientMode savedAmbientMode;
    private Color savedAmbient;

    private void RestoreCamera()
    {
        if (ambientHeld)
        {
            ambientHeld = false;
            RenderSettings.ambientMode = savedAmbientMode;
            RenderSettings.ambientLight = savedAmbient;
        }

        if (heldCamera is not null && heldCamera != null)
        {
            heldCamera.cullingMask = savedMask;
            heldCamera.clearFlags = savedClear;
            heldCamera.backgroundColor = savedBackground;
            heldCamera.farClipPlane = savedFar;
            heldCamera.nearClipPlane = savedNear;
        }

        heldCamera = null;
    }

    internal void Release()
    {
        Showing = false;
        RestoreCamera();
        if (!loaded && !loading)
            return;
        try
        {
            if (loaded && scene.IsValid() && scene.isLoaded)
                SceneManager.UnloadSceneAsync(scene);
            log.Msg("menu garage: unloaded (leaving the main menu)");
        }
        catch (Exception exception)
        {
            log.Warning($"menu garage: unloading threw {exception.GetType().Name}");
        }

        // A load still running is left to finish and unloaded next time round.
        if (loaded)
        {
            loaded = false;
            logged = false;
            centred = false;
            heldFrames = 0;
        }
    }
}
