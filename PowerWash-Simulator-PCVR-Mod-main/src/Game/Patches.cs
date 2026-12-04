using System.Linq;
using System.Reflection;
using HarmonyLib;
using Il2CppPWS;
using MelonLoader;

namespace PowerWashVR.Game;

// The few places where the game's own code has to be told about VR. Every
// patch is a no-op unless VR is running.
internal static class Patches
{
    internal static bool VrActive;

    internal static Action? CameraPreRender;
    internal static Action? CameraPostRender;

    // While the mod runs a wheel, the game's radial menu reads the mod's
    // direction instead of the mouse or the right stick.
    internal static bool WheelForced;
    internal static UnityEngine.Vector2 WheelDirection;

    // The washer is driven by the controllers, not by the game's bindings:
    // while VR runs, BaseInput.Fire of the local player reads this.
    internal static bool FireWanted;
    internal static IntPtr InputPointer;
    internal static long FireReads;

    // Kept for the code shared with the second game's version.
    internal static bool AimValid;
    internal static UnityEngine.Vector3 AimPosition;
    internal static UnityEngine.Quaternion AimRotation = UnityEngine.Quaternion.identity;
    internal static IntPtr LocalPlayer;
    internal static IntPtr LocalController;
    internal static bool KeepFirstPersonVisuals;
    internal static long GrassSkips;
    internal static string DataLogKinds = "";

    private static MelonLogger.Instance? patchLog;
    private static bool packsInstalled;

    // Without VR (Auto Detect SteamVR found no SteamVR): only the render
    // scale guard.
    internal static void InstallPacks(HarmonyLib.Harmony harmony, MelonLogger.Instance log)
    {
        if (packsInstalled)
            return;
        packsInstalled = true;
        patchLog ??= log;
        Prefix(harmony, log, typeof(UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset).GetProperty("renderScale")?.GetSetMethod(),
            nameof(BeforeRenderScaleSet), "UniversalRenderPipelineAsset.renderScale (set)");
    }

    private static HarmonyLib.Harmony? harmonyRef;
    private static bool vrOnlyInstalled;

    // Patches needed only while VR runs, put in when it first starts.
    internal static void InstallVrOnly(MelonLogger.Instance log)
    {
        if (vrOnlyInstalled || harmonyRef is null)
            return;
        vrOnlyInstalled = true;
        Prefix(harmonyRef, log, Find(typeof(SavedGraphicsSettings), "Apply", new[] { typeof(Il2CppSystem.Threading.CancellationToken) }),
            nameof(BeforeGraphicsApply), "SavedGraphicsSettings.Apply(CancellationToken)");
    }

    private static bool installed;

    internal static void Install(HarmonyLib.Harmony harmony, MelonLogger.Instance log)
    {
        if (installed)
            return;
        installed = true;
        log.Msg("patches: VR is running, the game's VR patches go in now");
        patchLog = log;
        InstallPacks(harmony, log);

        // Settings: the game keeps them in one PlayerPrefs entry written by
        // PwsSettings.Save. In VR the save writes your own (flat) values there
        // and VR's values go to the mod's own files (VrSettings).
        var save = Find(typeof(PwsSettings), "Save", Type.EmptyTypes);
        Prefix(harmony, log, save, nameof(BeforeSettingsSave), "PwsSettings.Save");
        Postfix(harmony, log, save, nameof(AfterSettingsSave), "PwsSettings.Save (after)");

        // Applying graphics settings swaps the render pipeline asset; doing
        // that under a running XR session crashes Unity. In VR the parts that
        // can change in place are applied to the asset in use instead.
        // (Installed only once VR runs: InstallVrOnly. With it in place from
        // the start, the game sometimes died in its own graphics apply at the
        // main menu.)
        harmonyRef = harmony;


        // (Screen.SetResolution is not patched: with the patch the game died
        // inside it at the main menu. In VR the game's graphics Apply - its
        // only caller - is skipped by BeforeGraphicsApply anyway.)

        // The jets leave along the barrel the controller points, not toward
        // the screen's crosshair.
        EnsureRaycastPatch(log);
        // The "ding" of an item washed completely: a short rumble.
        Postfix(harmony, log, Find(typeof(Il2CppPWS.GameplayAudioManager), "OnItemWashedCompletely", null),
            nameof(AfterItemWashed), "GameplayAudioManager.OnItemWashedCompletely");
        Postfix(harmony, log, typeof(BaseInput).GetProperty("Fire", BindingFlags.Instance | BindingFlags.Public)?.GetGetMethod(),
            nameof(AfterFire), "BaseInput.get_Fire");

        // Which game button really reacted to a click.
        Postfix(harmony, log, Find(typeof(Il2CppFuturLab.PlayFmodEventOnButtonPress), "OnButtonClick", Type.EmptyTypes),
            nameof(AfterButtonSound), "PlayFmodEventOnButtonPress.OnButtonClick");

        // The radial menu: the mod's wheel direction instead of the stick.
        Prefix(harmony, log, Find(typeof(Il2CppPWS.UI.RadialMenu), "GetOffsetJoystick", null),
            nameof(BeforeWheelOffset), "RadialMenu.GetOffsetJoystick");
        Prefix(harmony, log, Find(typeof(Il2CppPWS.UI.RadialMenu), "UpdateInput", null),
            nameof(BeforeWheelUpdate), "RadialMenu.UpdateInput");
        Prefix(harmony, log, Find(typeof(Il2CppPWS.UI.RadialMenu), "OpenRadialMenu", null),
            nameof(BeforeWheelOpen), "RadialMenu.OpenRadialMenu");

        // The controls tab is the mod's VR CONTROLS page in VR: the game's key
        // rebinding (which takes over input) does not start.
        Prefix(harmony, log, Find(typeof(OptionsScreen), "ToggleInputRemapping", null),
            nameof(SkipInVr), "OptionsScreen.ToggleInputRemapping");

        // The game places the washer toward the crosshair with PositionToFOV;
        // in VR the controller places it.
        Prefix(harmony, log, Find(typeof(PositionToFOV), "LateUpdate", Type.EmptyTypes),
            nameof(SkipOwnFov), "PositionToFOV.LateUpdate");

        // (The game's own head-driven carrying is stopped in HandAim, without
        // patching: patching the movables' MoveItem crashed the game as VR
        // started, 2026-11-26 11:53 PM build.)
    }

    // Before and after each camera renders (URP's own events): the washer is
    // re-asserted for the eye cameras, and the mirror copies the right eye.
    private static System.Action<UnityEngine.Rendering.ScriptableRenderContext, UnityEngine.Camera>? beginCamera, endCamera;

    internal static void HookCameras()
    {
        if (beginCamera is not null)
            return;
        beginCamera = (_, camera) =>
        {
            if (Diag.Tracing)
                Diag.Step("begin camera " + (camera is null ? "null" : camera.name));
            if (VrActive && camera is not null && camera.stereoTargetEye != UnityEngine.StereoTargetEyeMask.None)
                CameraPreRender?.Invoke();
        };
        endCamera = (_, camera) =>
        {
            if (Diag.Tracing)
                Diag.Step("end camera " + (camera is null ? "null" : camera.name));
            if (VrActive && camera is not null && camera.stereoTargetEye != UnityEngine.StereoTargetEyeMask.None)
                CameraPostRender?.Invoke();
        };
        UnityEngine.Rendering.RenderPipelineManager.add_beginCameraRendering(
            Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Action<UnityEngine.Rendering.ScriptableRenderContext, UnityEngine.Camera>>(beginCamera));
        UnityEngine.Rendering.RenderPipelineManager.add_endCameraRendering(
            Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Action<UnityEngine.Rendering.ScriptableRenderContext, UnityEngine.Camera>>(endCamera));
    }

    private static MethodInfo? Find(Type type, string name, Type[]? parameters)
    {
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly;
            return parameters is null ? type.GetMethod(name, flags) : type.GetMethod(name, flags, parameters);
        }
        catch (AmbiguousMatchException)
        {
            return null;
        }
    }

    private static void Prefix(HarmonyLib.Harmony harmony, MelonLogger.Instance log, MethodInfo? target,
        string handler, string label) => Patch(harmony, log, target, handler, label, true);

    private static void Postfix(HarmonyLib.Harmony harmony, MelonLogger.Instance log, MethodInfo? target,
        string handler, string label) => Patch(harmony, log, target, handler, label, false);

    private static void Patch(HarmonyLib.Harmony harmony, MelonLogger.Instance log, MethodInfo? target,
        string handler, string label, bool prefix)
    {
        if (target is null)
        {
            log.Warning($"patch: {label} not found in this game version");
            return;
        }

        try
        {
            var method = new HarmonyMethod(typeof(Patches).GetMethod(handler, BindingFlags.Static | BindingFlags.NonPublic));
            if (prefix)
                harmony.Patch(target, prefix: method);
            else
                harmony.Patch(target, postfix: method);
        }
        catch (Exception exception)
        {
            log.Warning($"patch: {label} failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    internal static IntPtr LastClickedButton;
    internal static int LastClickedFrame = -1;
    internal static bool ButtonHookSeen;
    internal static bool SoundHookSeen;

    // Almost every game button plays its click sound when it is clicked:
    // proof the button reacted.
    private static void AfterButtonSound(Il2CppFuturLab.PlayFmodEventOnButtonPress __instance)
    {
        try
        {
            var button = __instance is null ? null : __instance.m_button;
            if (button is null || button == null)
                return;
            LastClickedButton = button.Pointer;
            LastClickedFrame = UnityEngine.Time.frameCount;
            SoundHookSeen = true;
            ButtonHookSeen = true;
        }
        catch
        {
        }
    }

    internal static int PipelineApplySkips;
    internal static string PipelineApplied = "";

    private static bool BeforeGraphicsApply(SavedGraphicsSettings __instance, ref Il2CppSystem.Threading.Tasks.Task __result)
    {
        Diag.Trace("game: graphics apply");
        if (!VrActive)
            return true;
        PipelineApplySkips++;
        PipelineApplied = VrSettings.ApplyGraphicsInPlace(__instance);
        __result = Il2CppSystem.Threading.Tasks.Task.CompletedTask;
        return false;
    }

    private static bool BeforeGraphicsApplyNow(SavedGraphicsSettings __instance)
    {
        if (!VrActive)
            return true;
        PipelineApplySkips++;
        PipelineApplied = VrSettings.ApplyGraphicsInPlace(__instance);
        return false;
    }

    // The render scale asked for while VR runs (shown in the log; used from
    // the next start).
    internal static float DeferredRenderScale = -1f;

    internal static int ResolutionSkips;

    private static bool BeforeSetResolution()
    {
        Diag.Trace("game: set resolution");
        if (!VrActive)
            return true;
        ResolutionSkips++;
        return false;
    }

    private static int renderScaleBlocks;

    internal static float RequestedRenderScale = -1f;
    private static bool forcingScale;

    internal static void ForceRenderScale(UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset asset, float scale)
    {
        forcingScale = true;
        try
        {
            asset.renderScale = scale;
        }
        finally
        {
            forcingScale = false;
        }
    }

    private static bool BeforeRenderScaleSet(UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset __instance, float __0)
    {
        Diag.Trace($"game: render scale {__0}");
        if (forcingScale)
            return true;
        RequestedRenderScale = __0;

        if (!VrActive || VrSettings.Applying)
            return true;
        try
        {
            if (UnityEngine.Mathf.Abs(__instance.renderScale - __0) < 1e-4f)
                return true;
        }
        catch
        {
        }

        DeferredRenderScale = __0;
        renderScaleBlocks++;
        return false;
    }

    internal static int RenderScaleBlocks => renderScaleBlocks;

    private static void BeforeSettingsSave(PwsSettings __instance)
    {
        Diag.Trace("game: settings save");
        try
        {
            VrSettings.Current?.BeforeGameSave(__instance);
        }
        catch (Exception exception)
        {
            patchLog?.Warning($"settings: save split failed ({exception.GetType().Name}: {exception.Message})");
        }
    }

    private static void AfterSettingsSave(PwsSettings __instance)
    {
        try
        {
            VrSettings.Current?.AfterGameSave(__instance);
        }
        catch (Exception exception)
        {
            patchLog?.Warning($"settings: VR values not put back after the save ({exception.GetType().Name}: {exception.Message})");
        }
    }

    private static bool SkipInVr() => !VrActive;

    private static bool SkipWhileVr() => !(VrActive && WasherFixes.Active);

    // Only this player's washer: other players' washers (in multiplayer)
    // keep the game's own spray direction and placement - except another VR
    // player's, which the game would aim at where they look (see
    // StraightenWasher).
    private static bool SkipOwnWashDirection(WashEquipment __instance)
    {
        if (__instance is not null && BodySync.RemoteWashers.Contains(__instance.Pointer))
            return false;

        if (!VrActive || !WasherFixes.Active || __instance is null)
            return true;
        return __instance.Pointer != WasherFixes.EquipmentPointer;
    }

    internal static UnityEngine.Transform? OwnAssembly;

    private static bool SkipOwnFov(PositionToFOV __instance)
    {
        if (!VrActive || !WasherFixes.Active || __instance is null)
            return true;
        try
        {
            var own = OwnAssembly;
            return own is null || own == null || !__instance.transform.IsChildOf(own);
        }
        catch
        {
            return true;
        }
    }

    internal static Action? ItemCleaned;

    private static void AfterItemWashed()
    {
        if (!VrActive)
            return;
        try { ItemCleaned?.Invoke(); } catch { }
    }

    internal static HarmonyLib.Harmony? HarmonyFor;
    private static bool raycastPatched;

    // The jets' patch: this player's VR washer, and other VR players' washers
    // (their jets come with their body). Put in when either is first needed.
    internal static void EnsureRaycastPatch(MelonLogger.Instance log)
    {
        if (raycastPatched || HarmonyFor is null)
            return;
        raycastPatched = true;
        patchLog ??= log;
        Prefix(HarmonyFor, log, Find(typeof(WashEquipment), "SetWashDirection", null),
            nameof(SkipOwnWashDirection), "WashEquipment.SetWashDirection");
        Prefix(HarmonyFor, log, Find(typeof(WashEquipment), "RaycastUpdate", Type.EmptyTypes),
            nameof(BeforeRaycastUpdate), "WashEquipment.RaycastUpdate (other VR players, before)");
        Postfix(HarmonyFor, log, Find(typeof(WashEquipment), "RaycastUpdate", Type.EmptyTypes),
            nameof(AfterRaycastUpdate), "WashEquipment.RaycastUpdate");
        Prefix(HarmonyFor, log, Find(typeof(Il2CppPWS.WasherVfxManager), "UpdateVfx", null),
            nameof(BeforeVfxUpdate), "WasherVfxManager.UpdateVfx (other VR players)");
    }

    // ---- another VR player's washer, as drawn on this machine ----
    //
    // The game aims another player's nozzle at where they look: it turns the
    // nozzle locators and each nozzle's ray spawn point (which carries the
    // spray effect) towards their look, part-way through the frame, before
    // the mod has put their hand where they hold it. So the spray left at an
    // angle to the washer, ignored how it was tilted, and the nozzle trailed
    // a frame behind the washer. For a VR player all of that is held straight
    // on the washer as drawn here, the same way this player's own washer is
    // (WasherFixes), and the spray goes straight out along it.

    private static readonly HashSet<IntPtr> straightLogged = new();
    private static readonly Dictionary<IntPtr, UnityEngine.Quaternion> lastTurn = new();
    private static int rollLogs;

    // The locators and spawn points put straight on the washer; returns how
    // many jets were set. With fill, the game's rays are set along them too.
    internal static int StraightenWasher(WashEquipment equipment, bool fill)
    {
        try
        {
            var locators = equipment.m_nozzleLocatorsRoot;
            if (locators is not null && locators != null)
            {
                // The nozzle mount turned exactly as on their own washer: rotating
                // the nozzle is the game's own little animation on this mount,
                // sent by them as it plays (flag 64). Nothing else turns it
                // any more (the game's aiming of it is skipped), so without
                // their turn (an older build) it is left to the game.
                if (BodySync.RemoteNozzleTurn.TryGetValue(equipment.Pointer, out var want))
                {
                    var was = locators.localRotation;
                    if (UnityEngine.Quaternion.Angle(was, want) > 0.01f)
                    {
                        if (straightLogged.Add(equipment.Pointer))
                            patchLog?.Msg($"spray sync: their washer's nozzles held on it as they hold them (the game had them turned {was.eulerAngles})");
                        locators.localRotation = want;
                    }

                    if (!lastTurn.TryGetValue(equipment.Pointer, out var shown) || UnityEngine.Quaternion.Angle(shown, want) > 5f)
                    {
                        lastTurn[equipment.Pointer] = want;
                        if (rollLogs++ < 8)
                            patchLog?.Msg($"spray sync: their nozzle turned to {want.eulerAngles}");
                    }
                }
            }

            var raycasters = equipment.m_nozzleRaycasters;
            if (raycasters is null)
                return 0;
            var active = 1;
            try { active = Math.Max(1, equipment.m_activeNozzleCount); } catch { }
            var count = Math.Min(raycasters.Length, active);
            for (var index = 0; index < count; index++)
            {
                var raycaster = raycasters[index];
                var anchor = raycaster?.NozzleAnchor;
                var spawn = anchor is null || anchor == null ? null : anchor.RaySpawnPoint;
                if (raycaster is null || spawn is null || spawn == null)
                    continue;
                spawn.localRotation = UnityEngine.Quaternion.Euler(raycaster.RaySpawnPointRotation);
                if (anchor!.WashVfx is { } vfx && vfx != null)
                {
                    // The spray effect along the spawn point, wherever it hangs.
                    var effect = vfx.transform;
                    if (UnityEngine.Vector3.Angle(effect.forward, spawn.forward) > 0.5f)
                        effect.rotation = UnityEngine.Quaternion.LookRotation(spawn.forward, spawn.up);
                }

                if (fill)
                {
                    raycaster.Origin = spawn.position;
                    raycaster.Direction = spawn.forward;
                    raycasters[index] = raycaster;
                }
            }

            return count;
        }
        catch
        {
            return 0;
        }
    }

    // The game's rays for another VR player's washer: straight out of it.
    private static void BeforeRaycastUpdate(WashEquipment __instance)
    {
        if (__instance is not null && BodySync.RemoteWashers.Contains(__instance.Pointer))
            StraightenWasher(__instance, true);
    }

    private static void AfterRaycastUpdate(WashEquipment __instance)
    {
        if (__instance is null)
            return;
        if (BodySync.RemoteWashers.Contains(__instance.Pointer))
        {
            StraightenWasher(__instance, true);
            return;
        }

        if (!VrActive || !WasherFixes.Active || __instance.Pointer != WasherFixes.EquipmentPointer)
            return;

        try
        {
            var raycasters = __instance.m_nozzleRaycasters;
            if (raycasters is null)
                return;

            var count = Math.Min(raycasters.Length, WasherFixes.JetCount);
            for (var index = 0; index < count; index++)
            {
                var raycaster = raycasters[index];
                if (raycaster is null)
                    continue;

                raycaster.Origin = WasherFixes.JetOrigin[index];
                raycaster.Direction = WasherFixes.JetDirection[index];
                raycasters[index] = raycaster;
            }
        }
        catch
        {
        }
    }

    // Another VR player's spray effect, fed a hit straight out of their
    // washer: the game hands it hit data aimed where they look (the 11-26
    // logs: 40-150 deg off the washer), so the mod casts its own ray along
    // the nozzle and draws the effect again with that.
    private static int vfxLogs;
    private static float nextVfxLog;
    private static bool redrawing;
    private static int splashLogs;
    private static float nextSplashLog;

    // The effect's contact points (both the list the game gathers and the
    // array it draws from) shifted so their middle sits on the hit; how far
    // they moved.
    private static float MoveContacts(Il2CppPWS.WasherVfxManager manager, bool hit, UnityEngine.Vector3 point)
    {
        var moved = 0f;
        try
        {
            var none = manager.m_noContact;
            var contacts = manager.m_contactPositions;
            if (contacts is not null)
                moved = Math.Max(moved, Shift(contacts.Length, i => contacts[i], (i, v) => contacts[i] = v, none, hit, point));
            var all = manager.m_allContacts;
            if (all is not null)
                moved = Math.Max(moved, Shift(all.Count, i => all[i], (i, v) => all[i] = v, none, hit, point));
        }
        catch
        {
        }

        return moved;
    }

    private static float Shift(int count, Func<int, UnityEngine.Vector3> get, Action<int, UnityEngine.Vector3> set,
        UnityEngine.Vector3 none, bool hit, UnityEngine.Vector3 point)
    {
        var sum = UnityEngine.Vector3.zero;
        var used = 0;
        for (var index = 0; index < count; index++)
        {
            var value = get(index);
            if ((value - none).sqrMagnitude < 1e-6f)
                continue;
            sum += value;
            used++;
        }

        if (used == 0)
            return 0f;
        var middle = sum / used;
        var by = point - middle;
        for (var index = 0; index < count; index++)
        {
            var value = get(index);
            if ((value - none).sqrMagnitude < 1e-6f)
                continue;
            set(index, hit ? value + by : none);
        }

        return hit ? by.magnitude : 0f;
    }

    private static bool BeforeVfxUpdate(Il2CppPWS.WasherVfxManager __instance, Il2CppPWS.WaterHitParameters hitParams)
    {
        if (redrawing)
            return true;
        try
        {
            if (__instance is null || BodySync.RemoteWashers.Count == 0)
                return true;
            var equipment = __instance.m_washEquipment;
            if (equipment is null || equipment == null)
                return true;
            if (!BodySync.RemoteWashers.Contains(equipment.Pointer))
            {
                // A flat player's own spray, which looks right: logged once or
                // twice to compare with a VR player's (evidence only).
                if (!VrActive)
                    DumpOwnSpray(__instance, equipment);
                return true;
            }

            StraightenWasher(equipment, false);
            // This effect's nozzle: the spawn point that carries it.
            UnityEngine.Transform? spawn = null;
            var raycasters = equipment.m_nozzleRaycasters;
            for (var index = 0; raycasters is not null && index < raycasters.Length; index++)
            {
                var anchor = raycasters[index]?.NozzleAnchor;
                if (anchor is not null && anchor != null && anchor.WashVfx is { } vfx && vfx != null && vfx.Pointer == __instance.Pointer)
                {
                    spawn = anchor.RaySpawnPoint;
                    break;
                }
            }

            if (spawn is null || spawn == null)
                spawn = __instance.transform;
            var origin = spawn.position;
            var want = spawn.forward;
            var up = spawn.up;
            var right = spawn.right;

            var range = hitParams.MaxDistance > 0.1f ? hitParams.MaxDistance : equipment.GetMaxRange();
            Il2CppPWS.WaterHitParameters fixedHit;
            if (UnityEngine.Physics.Raycast(origin, want, out var hit, range, equipment.RayMask, UnityEngine.QueryTriggerInteraction.Ignore))
            {
                fixedHit = new Il2CppPWS.WaterHitParameters(hit.point, UnityEngine.Vector3.Reflect(want, hit.normal), hit.normal,
                    want, up, right, hitParams.ScreenForward, hit.distance, range, hitParams.HitRate);
            }
            else
            {
                // Nothing hit: as the game sends a miss (no point, no distance).
                fixedHit = new Il2CppPWS.WaterHitParameters(UnityEngine.Vector3.zero, UnityEngine.Vector3.zero, UnityEngine.Vector3.zero,
                    want, up, right, hitParams.ScreenForward, 0f, range, hitParams.HitRate);
            }

            // The splash where the spray lands is drawn at the game's contact
            // points, from its own (look-aimed) hits: moved onto this hit,
            // keeping their spread, or cleared when the spray hits nothing.
            var moved = MoveContacts(__instance, fixedHit.HitDistance > 0f, fixedHit.HitPoint);

            redrawing = true;
            try { __instance.UpdateVfx(fixedHit); }
            finally { redrawing = false; }
            AttachSplash(__instance, spawn, equipment);

            if (moved > 0.05f && splashLogs < 4 && UnityEngine.Time.unscaledTime >= nextSplashLog)
            {
                splashLogs++;
                nextSplashLog = UnityEngine.Time.unscaledTime + 3f;
                patchLog?.Msg($"spray sync: their splash moved {moved:0.0} m to where their spray hits");
            }

            if (vfxLogs < 8 && UnityEngine.Time.unscaledTime >= nextVfxLog)
            {
                vfxLogs++;
                nextVfxLog = UnityEngine.Time.unscaledTime + 2f;
                // Their real jet, for how well the washer drawn here matches the one they hold.
                var real = "-";
                if (BodySync.RemoteJets.TryGetValue(equipment.Pointer, out var jets) && jets.Root is not null && jets.Root != null && jets.Count > 0)
                    real = $"{UnityEngine.Vector3.Angle(jets.Root.TransformDirection(jets.Direction[0]), want):0} deg";
                patchLog?.Msg($"spray sync: their spray straight out of their washer {want} (the game aimed it {UnityEngine.Vector3.Angle(hitParams.JetForward, want):0} deg off); "
                    + $"hit {(fixedHit.HitDistance > 0f ? $"{fixedHit.HitDistance:0.0} m" : "nothing")}; effect now {__instance.transform.forward}; their real jet {real} away");
            }

            // The game's own draw (aimed where they look) is skipped: only
            // the one above, from the nozzle, is drawn.
            return false;
        }
        catch (Exception exception)
        {
            if (vfxLogs++ < 8)
                patchLog?.Warning($"spray sync: redraw failed ({exception.GetType().Name}: {exception.Message})");
            return true;
        }
    }

    // ---- the splash pinned to the end of another VR player's stream ----
    //
    // Moving the game's contact points wasn't enough (11-26 fourth test: the
    // splash was still in the wrong spot), so the splash parts themselves are
    // put where the stream ends: a ray straight out of the nozzle, the same
    // one the stream is drawn to. Done after the game draws the spray and
    // again just before the frame is drawn (BodySync.BeforeRender).
    private static int attachLogs;

    // Every nozzle of their washer.
    internal static void AttachSplashes(WashEquipment equipment)
    {
        try
        {
            var raycasters = equipment.m_nozzleRaycasters;
            if (raycasters is null)
                return;
            var active = 1;
            try { active = Math.Max(1, equipment.m_activeNozzleCount); } catch { }
            for (var index = 0; index < Math.Min(raycasters.Length, active); index++)
            {
                var anchor = raycasters[index]?.NozzleAnchor;
                if (anchor is null || anchor == null || anchor.WashVfx is not { } vfx || vfx == null)
                    continue;
                AttachSplash(vfx, anchor.RaySpawnPoint, equipment);
            }
        }
        catch
        {
        }
    }

    // Every part of the spray effect that places itself somewhere (the splash,
    // the particles at the jet's end, the bounce) is forced onto the end of
    // the stream: a ray straight out of the nozzle, or the stream's full reach
    // when it hits nothing. The 11-26 fifth test showed the splash root was
    // already there (0.1 m off) while the visible end of the spray wasn't, so
    // the game places those parts itself (the jet-end particles stay at the
    // stream's maximum reach unless its own hit data says otherwise).
    private static readonly Dictionary<string, float> attachOff = new();
    private static float nextAttachLog;

    private static void AttachSplash(Il2CppPWS.WasherVfxManager manager, UnityEngine.Transform? spawn, WashEquipment equipment)
    {
        try
        {
            var spray = manager.m_sprayVfx;
            if (spray is null || spray == null || !spray.IsActive)
                return;
            var root = spray.SelectedVfx;
            if (root is null || root == null)
                return;
            if (spawn is null || spawn == null)
                spawn = manager.transform;
            var start = spawn.position;
            var forward = spawn.forward;
            var range = equipment.GetMaxRange();
            var hit = UnityEngine.Physics.Raycast(start, forward, out var hitInfo, range, equipment.RayMask, UnityEngine.QueryTriggerInteraction.Ignore);
            var end = hit ? hitInfo.point : start + forward * range;
            var normal = hit ? hitInfo.normal : -forward;

            void Put(string what, UnityEngine.Transform? mark)
            {
                if (mark is null || mark == null)
                    return;
                var off = (mark.position - end).magnitude;
                if (!attachOff.TryGetValue(what, out var most) || off > most)
                    attachOff[what] = off;
                mark.position = end;
            }

            // The splash-back effect as a whole (only where the stream lands).
            if (hit && root.m_splashbackVfxRoot is { } splash && splash != null)
                Put("splash root", splash.transform);

            // The splash particles carried with the end of the stream. They
            // were simulated in world space: each stayed where the game
            // spawned it, at its own hit part-way through the frame, before
            // the mod moved anything (the 11-26 eighth test: emitters 0.0 m
            // from the end, particles drawn 2.7-13 m away). In local space
            // they sit wherever the end is when the frame is drawn.
            AttachParticles(root, spray);

            // Parts that place themselves: the preset's own list and the
            // spray's (the 11-26 builds only went through the first).
            void PlaceParts(Il2CppPWS.BaseWaterVfx? part)
            {
                if (part is null || part == null)
                    return;
                if (part.TryCast<Il2CppPWS.VfxJetEndParticlesHitDistance>() is { } jetEnd && jetEnd != null)
                {
                    Put("jet end", jetEnd.m_transform);
                    return;
                }

                if (!hit)
                    return;
                if (part.TryCast<Il2CppPWS.VfxSplashPosition>() is { } place && place != null)
                {
                    Put("splash position", place.m_transform);
                    return;
                }

                if (part.TryCast<Il2CppPWS.VfxSplashBounceDistance>() is { } bounce && bounce != null)
                {
                    Put("bounce", bounce.m_transform);
                    bounce.m_hitPoint = end;
                    bounce.m_hitOrigin = start;
                    bounce.m_hitNormal = normal;
                }
            }

            var parts = root.Vfx;
            for (var index = 0; parts is not null && index < parts.Length; index++)
                PlaceParts(parts[index]);
            var sprayParts = spray.m_waterFx;
            for (var index = 0; sprayParts is not null && index < sprayParts.Count; index++)
                PlaceParts(sprayParts[index]);

            // The small contact splashes (the preset's and the spray's): their
            // middle onto the end, spread kept.
            void MoveGroup(string what, int count, Func<int, UnityEngine.Transform?> get)
            {
                if (!hit || count == 0)
                    return;
                var sum = UnityEngine.Vector3.zero;
                var used = 0;
                for (var index = 0; index < count; index++)
                {
                    if (get(index) is { } contact && contact != null && contact.gameObject.activeInHierarchy)
                    {
                        sum += contact.position;
                        used++;
                    }
                }

                if (used == 0)
                    return;
                // Each one exactly on the end: the game scatters them over
                // its own hits (the 11-26 eighth test: up to 147 m apart),
                // so keeping their spread kept them scattered.
                for (var index = 0; index < count; index++)
                {
                    if (get(index) is { } contact && contact != null && contact.gameObject.activeInHierarchy)
                        Put(what, contact);
                }
            }

            var contacts = root.ContactEffects;
            if (contacts is not null)
                MoveGroup("contacts", contacts.Length, index => contacts[index]);
            var sprayContacts = spray.m_contactFx;
            if (sprayContacts is not null)
                MoveGroup("spray contacts", sprayContacts.Count, index => sprayContacts[index]);

            // Evidence: the farthest each kind of part was found from the end.
            if (attachLogs < 6 && UnityEngine.Time.unscaledTime >= nextAttachLog && attachOff.Count > 0)
            {
                attachLogs++;
                nextAttachLog = UnityEngine.Time.unscaledTime + 3f;
                var found = new List<string>();
                foreach (var (what, off) in attachOff)
                    found.Add($"{what} {off:0.0} m");
                attachOff.Clear();
                patchLog?.Msg($"spray sync: their spray's end forced onto their stream ({(hit ? $"hit {hitInfo.distance:0.0} m out" : "no hit, full reach")}); parts were off by: {string.Join(", ", found)}");
            }

            if (sprayDumps < 3 && UnityEngine.Time.unscaledTime >= nextSprayDump)
            {
                sprayDumps++;
                nextSprayDump = UnityEngine.Time.unscaledTime + 4f;
                DumpSpray("their", spray, root, start, end, hit);
            }
        }
        catch
        {
        }
    }

    private static readonly HashSet<IntPtr> localParticles = new();
    private static int localLogs;

    private static void AttachParticles(Il2CppPWS.SprayVfxRoot root, Il2CppPWS.SprayVfx spray)
    {
        try
        {
            var beam = root.m_beamVfxRoot;
            var systems = spray.GetComponentsInChildren<UnityEngine.ParticleSystem>(true);
            var changed = 0;
            for (var index = 0; systems is not null && index < systems.Length; index++)
            {
                var system = systems[index];
                if (system is null || system == null || localParticles.Contains(system.Pointer))
                    continue;
                // The stream itself is left as the game made it (it looks right).
                if (beam is not null && beam != null && system.transform.IsChildOf(beam.transform))
                {
                    localParticles.Add(system.Pointer);
                    continue;
                }

                var main = system.main;
                if (main.simulationSpace != UnityEngine.ParticleSystemSimulationSpace.Local)
                {
                    main.simulationSpace = UnityEngine.ParticleSystemSimulationSpace.Local;
                    system.Clear(false);
                    changed++;
                }

                localParticles.Add(system.Pointer);
            }

            if (changed > 0 && localLogs++ < 4)
                patchLog?.Msg($"spray sync: {changed} splash particle effect(s) of their spray attached to the end of their stream");
        }
        catch
        {
        }
    }

    // ---- evidence: every particle effect of a spray against its stream's end ----
    //
    // Which part draws the visible end of the spray: each particle system's
    // place and where its particles actually draw (renderer bounds), against
    // the end of the stream. Logged for another VR player's spray (which looks
    // wrong) and for this player's own flat spray (which looks right).
    private static int sprayDumps, ownSprayDumps;
    private static float nextSprayDump, nextOwnSprayDump;

    private static void DumpSpray(string whose, Il2CppPWS.SprayVfx spray, Il2CppPWS.SprayVfxRoot root,
        UnityEngine.Vector3 start, UnityEngine.Vector3 end, bool hit)
    {
        try
        {
            var beam = root.m_beamVfxRoot;
            var splash = root.m_splashbackVfxRoot;
            var lines = new List<string>();
            var systems = spray.GetComponentsInChildren<UnityEngine.ParticleSystem>(false);
            for (var index = 0; systems is not null && index < systems.Length && lines.Count < 24; index++)
            {
                var system = systems[index];
                if (system is null || system == null)
                    continue;
                var where = beam is not null && beam != null && system.transform.IsChildOf(beam.transform) ? "beam"
                    : splash is not null && splash != null && system.transform.IsChildOf(splash.transform) ? "splash" : "other";
                var renderer = system.GetComponent<UnityEngine.ParticleSystemRenderer>();
                var drawn = renderer is not null && renderer != null && renderer.enabled ? (renderer.bounds.center - end).magnitude : -1f;
                var main = system.main;
                lines.Add($"{system.name} [{where}, {main.simulationSpace}, {system.particleCount} alive] at {(system.transform.position - end).magnitude:0.0} m, drawn {(drawn < 0f ? "-" : $"{drawn:0.0} m")}");
            }

            var contacts = spray.m_contactFx;
            var contactInfo = contacts is null ? "none" : $"{contacts.Count}";
            patchLog?.Msg($"spray check ({whose} spray, {(hit ? "hit" : "no hit")} {(end - start).magnitude:0.0} m out; distances from the stream's end; spray contacts {contactInfo}): {string.Join("; ", lines)}");
        }
        catch (Exception exception)
        {
            patchLog?.Msg($"spray check ({whose}): failed ({exception.GetType().Name})");
        }
    }

    // This player's own spray (not a VR player's), for comparison.
    internal static void DumpOwnSpray(Il2CppPWS.WasherVfxManager manager, WashEquipment equipment)
    {
        if (ownSprayDumps >= 2 || UnityEngine.Time.unscaledTime < nextOwnSprayDump)
            return;
        try
        {
            var spray = manager.m_sprayVfx;
            if (spray is null || spray == null || !spray.IsActive)
                return;
            var root = spray.SelectedVfx;
            if (root is null || root == null)
                return;
            ownSprayDumps++;
            nextOwnSprayDump = UnityEngine.Time.unscaledTime + 5f;
            var origin = manager.transform.position;
            var forward = manager.transform.forward;
            var range = equipment.GetMaxRange();
            var hit = UnityEngine.Physics.Raycast(origin, forward, out var info, range, equipment.RayMask, UnityEngine.QueryTriggerInteraction.Ignore);
            DumpSpray("own", spray, root, origin, hit ? info.point : origin + forward * range, hit);
        }
        catch
        {
        }
    }

    // The wheel's selection offset, from the mod while it runs a wheel.
    private static bool BeforeWheelOffset(float __1, ref UnityEngine.Vector3 __result)
    {
        if (!VrActive || !WheelForced)
            return true;
        __result = new UnityEngine.Vector3(WheelDirection.x, WheelDirection.y, 0f) * __1;
        return false;
    }

    // The game's own wheel input is skipped in VR: the open wheel is pointed
    // straight at the slot in the stick's direction (up on the stick is the
    // top of the wheel), the same way the second game's mod aims its wheels.
    private static bool loggedWheelDrive;

    // Opened as a controller wheel (centred), never as a mouse wheel (which
    // opens where the mouse pointer happens to be).
    private static void BeforeWheelOpen(Il2CppPWS.UI.RadialMenu __instance)
    {
        if (!VrActive || __instance is null)
            return;
        try
        {
            if (__instance.m_inputMode != Il2CppPWS.UI.RadialMenu.InputMode.ConsoleController)
                __instance.m_inputMode = Il2CppPWS.UI.RadialMenu.InputMode.ConsoleController;
        }
        catch
        {
        }
    }

    // How the game's wheel reads a selection offset: in the wheel's own flat
    // layout (as on a screen) or in the world (where, with the wheel turned
    // to face you in the headset, a push picked a slot turned by which way
    // you faced). Found once by trying a slot each way.
    private static int wheelConvention; // 0 unknown, 1 layout, 2 world
    private static int wheelDiagLines;
    private static float nextWheelDiag;

    private static UnityEngine.Vector3 Drive(UnityEngine.Vector3 stick, float magnitude, UnityEngine.Transform? root, int count,
        Func<int, UnityEngine.Transform> slot, Func<UnityEngine.Vector3, int> select)
    {
        // The game lays slot i at -360 i / count degrees round the wheel
        // (clockwise from the top) and picks the slot whose own up direction,
        // in the world, best matches the offset. The wheel faces you in the
        // headset, so a flat-screen offset picked by which way you faced.
        // So: the slot is chosen here from the stick, and the game is handed
        // that slot's own up direction as the offset.
        var offset = stick * magnitude;
        if (count > 0)
        {
            var stickAngle = UnityEngine.Mathf.Atan2(-stick.x, stick.y) * UnityEngine.Mathf.Rad2Deg;
            var best = 0;
            var bestGap = float.MaxValue;
            for (var index = 0; index < count; index++)
            {
                var gap = UnityEngine.Mathf.Abs(UnityEngine.Mathf.DeltaAngle(stickAngle, -360f * index / count));
                if (gap < bestGap)
                {
                    bestGap = gap;
                    best = index;
                }
            }

            try
            {
                var target = slot(best);
                if (target is not null && target != null)
                    offset = target.up * (magnitude * UnityEngine.Mathf.Max(stick.magnitude, 1f));
            }
            catch
            {
            }
        }

        var picked = select(offset);
        // Which slot a push picks, against where that slot sits on the wheel
        // (a few lines a second, for the first pushes of each session).
        try
        {
            var now = UnityEngine.Time.unscaledTime;
            if (wheelDiagLines < 60 && now >= nextWheelDiag && root is not null && root != null && stick.sqrMagnitude > 0.5f)
            {
                nextWheelDiag = now + 0.3f;
                wheelDiagLines++;
                var stickAngle = UnityEngine.Mathf.Atan2(stick.x, stick.y) * UnityEngine.Mathf.Rad2Deg;
                var slotAngle = float.NaN;
                if (picked >= 0 && picked < count)
                {
                    var at = root.InverseTransformPoint(slot(picked).position);
                    slotAngle = UnityEngine.Mathf.Atan2(at.x, at.y) * UnityEngine.Mathf.Rad2Deg;
                }

                var layout = new System.Text.StringBuilder();
                for (var index = 0; index < count && index < 12; index++)
                {
                    var at = root.InverseTransformPoint(slot(index).position);
                    layout.Append($"{index}:{UnityEngine.Mathf.Atan2(at.x, at.y) * UnityEngine.Mathf.Rad2Deg:0} ");
                }

                MelonLoader.MelonLogger.Msg($"[PowerWash_VR] wheel push: stick {stickAngle:0} deg -> slot {picked} at {slotAngle:0} deg; wheel turned {root.eulerAngles.y:0}/{root.eulerAngles.z:0}; slots {layout}");
            }
        }
        catch
        {
        }

        return offset;
    }

    private static bool BeforeWheelUpdate(Il2CppPWS.UI.RadialMenu __instance)
    {
        if (!VrActive || !WheelForced || __instance is null)
            return true;
        BeforeWheelOpen(__instance);
        try
        {
            if (WheelDirection.sqrMagnitude < 0.01f)
                return false;

            var type = __instance.m_currentMenu;
            float magnitude;
            UnityEngine.Vector3 offset;
            var stick = new UnityEngine.Vector3(WheelDirection.x, WheelDirection.y, 0f);
            switch (type)
            {
                case EquipmentType.Nozzle:
                {
                    var menu = __instance.m_nozzleSelectionMenu;
                    magnitude = Math.Max(menu.GetSlotOffsetMagnitude(), Math.Max(__instance.m_selectionDeadZone * 2f, 200f));
                    offset = Drive(stick, magnitude, menu.m_slotsRoot, menu.m_activeSlotCount,
                        index => menu.m_radialSlots[index].transform, value => { menu.Select(value); return menu.Selection.Index; });
                    break;
                }
                case EquipmentType.Extension:
                {
                    var menu = __instance.m_extensionSelectionMenu;
                    magnitude = Math.Max(menu.GetSlotOffsetMagnitude(), Math.Max(__instance.m_selectionDeadZone * 2f, 200f));
                    offset = Drive(stick, magnitude, menu.m_slotsRoot, menu.m_activeSlotCount,
                        index => menu.m_radialSlots[index].transform, value => { menu.Select(value); return menu.Selection.Index; });
                    break;
                }
                case EquipmentType.CleaningLiquid:
                {
                    var menu = __instance.m_cleaningLiquidSelectionMenu;
                    magnitude = Math.Max(menu.GetSlotOffsetMagnitude(), Math.Max(__instance.m_selectionDeadZone * 2f, 200f));
                    offset = Drive(stick, magnitude, menu.m_slotsRoot, menu.m_activeSlotCount,
                        index => menu.m_radialSlots[index].transform, value => { menu.Select(value); return menu.Selection.Index; });
                    break;
                }
                default:
                    return true;
            }

            var feedback = __instance.m_offsetFeedback;
            if (feedback is not null && feedback != null)
                feedback.localPosition = stick * (magnitude * 0.5f);
            if (!loggedWheelDrive)
            {
                loggedWheelDrive = true;
                MelonLoader.MelonLogger.Msg($"[PowerWash_VR] wheel: {type} wheel driven by the stick (slot radius {magnitude:0})");
            }

            return false;
        }
        catch (Exception exception)
        {
            if (!loggedWheelDrive)
            {
                loggedWheelDrive = true;
                MelonLoader.MelonLogger.Msg($"[PowerWash_VR] wheel: direct drive failed ({exception.GetType().Name}: {exception.Message}); the game's input is used");
            }

            try
            {
                if (__instance.m_inputMode != Il2CppPWS.UI.RadialMenu.InputMode.ConsoleController)
                    __instance.m_inputMode = Il2CppPWS.UI.RadialMenu.InputMode.ConsoleController;
            }
            catch
            {
            }

            return true;
        }
    }

    private static void AfterFire(BaseInput __instance, ref bool __result)
    {
        if (!VrActive || InputPointer == IntPtr.Zero || __instance.Pointer != InputPointer)
            return;

        FireReads++;
        __result = FireWanted;
    }
}
