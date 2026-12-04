using MelonLoader;
using PowerWashVR.Game;
using PowerWashVR.Input;
using PowerWashVR.OpenXR;
using UnityEngine;

[assembly: MelonInfo(typeof(PowerWashVR.Mod), "PowerWash VR", PowerWashVR.Mod.Version, "PowerWashVR")]
[assembly: MelonGame("FuturLab", "PowerWash Simulator")]
[assembly: HarmonyDontPatchAll]

namespace PowerWashVR;

// PowerWash Simulator in VR (ported from the PowerWash Simulator 2 VR mod 2.0).
//
// Frame order, and why:
//
//   Update                                  controller buttons -> the game's own
//                                           player input object; housekeeping
//                                           on timers
//   LateUpdate                              poses -> camera, washer, wash jets,
//                                           hands, belt, backpack, menus
//   onBeforeRender                          OpenXR message pump, then poses
//                                           re-read and everything that follows
//                                           a controller re-applied with the
//                                           prediction for the frame being drawn
//   camera pre-render                       washer re-asserted after the game's
//                                           own pre-render adjustments
//
// Nothing searches the scene per frame; lookups run on timers and only while
// something is missing.
public sealed class Mod : MelonMod
{
    // The release number. The auto-updater compares it with the tag of the
    // newest GitHub release, so it is raised for every release.
    public const string Version = "1.0";

    private Settings settings = null!;
    private XrSession session = null!;
    private readonly Controllers controllers = new();
    private readonly Haptics haptics = new();
    private readonly BodyFrame body = new();
    private PlayerRig rig = null!;
    private WasherFixes washer = null!;
    private UiPresenter ui = null!;
    private RenderTweaks render = null!;
    private GameState state = null!;
    private GameInput input = null!;
    private MenuPointer pointer = null!;
    private WristHud wrist = null!;
    private Hands hands = null!;
    private Belt belt = null!;
    private Backpack backpack = null!;
    private Mirror mirror = null!;
    private BodyHider bodyHider = null!;

    private bool running;
    private System.Action? beforeRender;

    // Auto start: wait until the game has settled, measured in frames.
    private int framesSeen;
    private float firstFrameTime = -1f;
    private readonly float[] recentFrames = new float[30];
    private bool autoStartDone;
    private float reportAt = -1f;

    // Auto Detect SteamVR: with SteamVR not running at startup the mod does
    // nothing at all for the session (no patches, no hooks, no settings).
    private bool inert;

    private static bool SteamVrRunning()
    {
        foreach (var name in new[] { "vrserver", "vrmonitor", "vrcompositor" })
        {
            try
            {
                var found = System.Diagnostics.Process.GetProcessesByName(name);
                var any = found.Length > 0;
                foreach (var process in found)
                    process.Dispose();
                if (any)
                    return true;
            }
            catch
            {
                // Try the next name.
            }
        }

        return false;
    }

    public override void OnInitializeMelon()
    {
        settings = new Settings();
        Diag.Log = LoggerInstance;
        // Newer release on GitHub? (Background; also for players without VR.)
        try { Updater.Start(settings, LoggerInstance); } catch (Exception e) { LoggerInstance.Warning($"update: not started ({e.GetType().Name})"); }
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            try { LoggerInstance.Error($"UNHANDLED (the game will close): {args.ExceptionObject}"); } catch { }
        };
        Diag.Tracing = true;
        flatSettings = new FlatSettings(LoggerInstance);
        bodySync = new BodySync(LoggerInstance);
        // Other players' washers, put in the right hand just before drawing
        // (VR or not).
        bodyBeforeRender = new System.Action(() =>
        {
            Diag.Trace("body before render");
            try { bodySync.BeforeRender(); } catch { }
        });
        Application.add_onBeforeRender(bodyBeforeRender);
        vrSettings = new VrSettings(LoggerInstance);
        if (settings.AutoDetectSteamVR && !SteamVrRunning())
        {
            inert = true;
            LoggerInstance.Msg($"PowerWash VR {Version}: SteamVR is not running and Auto Detect SteamVR is on - "
                + "no VR this session; only other VR players' arms, fingers and crouching are shown.");
            return;
        }

        session = new XrSession(LoggerInstance);
        rig = new PlayerRig(LoggerInstance);
        washer = new WasherFixes(LoggerInstance);
        ui = new UiPresenter(LoggerInstance);
        render = new RenderTweaks(LoggerInstance);
        state = new GameState(LoggerInstance);
        input = new GameInput(LoggerInstance);
        pointer = new MenuPointer(LoggerInstance);
        wrist = new WristHud(LoggerInstance);
        hands = new Hands(LoggerInstance);
        belt = new Belt(LoggerInstance, body);
        belt.hands = hands;
        backpack = new Backpack(LoggerInstance, body);
        physicalWasher = new PhysicalWasher(LoggerInstance, body);
        backpack.Belt = belt;
        mirror = new Mirror(LoggerInstance);
        bodyHider = new BodyHider(LoggerInstance);
        bodyHider.InstallCameraHooks();
        smoothCamera = new SmoothCamera(LoggerInstance);
        clipboard = new Clipboard(LoggerInstance, body);
        mirror.Override = () => smoothCamera.Output;
        haptics.Settings = settings;

        Native.InstallResolver(typeof(Mod).Assembly, XrSession.PluginDirectory);
        // (The game is patched only once VR really runs: UpdateRunning. A
        // player without a headset runs the game untouched.)
        Patches.HarmonyFor = HarmonyInstance;
        Patches.ItemCleaned = () =>
        {
            haptics.Pulse(true, 0.6f, 0.12f);
            haptics.Pulse(false, 0.6f, 0.12f);
        };
        Patches.CameraPreRender = OnCameraPreRender;
        Patches.HookCameras();
        Patches.CameraPostRender = () => mirror.AfterEyeCamera();

        if (!XrSession.FilesPresent(out var missing))
            LoggerInstance.Error($"OpenXR files are not installed ({missing} missing). Run Install.ps1 again.");

        if (StartMarkerPresent())
        {
            autoStartDone = true;
            LoggerInstance.Warning("The last automatic VR start did not finish, so this one is skipped. "
                + $"Press {settings.StartKey} to start VR by hand.");
        }

        LoggerInstance.Msg($"PowerWash VR {Version} loaded. "
            + (settings.AutoStart ? "VR starts automatically once the game has loaded." : $"Press {settings.StartKey} to start VR."));
        HideConsole();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    // MelonLoader's console window is hidden. The mod switches on MelonLoader's
    // own hide_console setting (UserData\Loader.cfg) once, so from the next
    // launch it doesn't even flash up, and hides the window already open now.
    // After that the setting rules: a player who sets hide_console back to
    // false gets the console again. The log still goes to
    // MelonLoader\Latest.log either way.
    private void HideConsole()
    {
        var hide = true;
        try
        {
            var path = System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "Loader.cfg");
            var marker = System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "PowerWashVR", "console-hidden.marker");
            if (System.IO.File.Exists(path))
            {
                var text = System.IO.File.ReadAllText(path);
                if (!System.IO.File.Exists(marker))
                {
                    // Once only.
                    var changed = System.Text.RegularExpressions.Regex.Replace(text, @"(?m)^(\s*hide_console\s*=\s*)false\b", "${1}true");
                    if (changed != text)
                    {
                        System.IO.File.WriteAllText(path, changed);
                        text = changed;
                        LoggerInstance.Msg("console: MelonLoader's console hidden from now on (UserData\\Loader.cfg, hide_console = true)");
                    }

                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(marker)!);
                    System.IO.File.WriteAllText(marker, "PowerWash VR set MelonLoader's hide_console to true once.");
                }

                hide = !System.Text.RegularExpressions.Regex.IsMatch(text, @"(?m)^\s*hide_console\s*=\s*false\b");
            }
        }
        catch (Exception exception)
        {
            LoggerInstance.Warning($"console: setting not saved ({exception.GetType().Name}: {exception.Message})");
        }

        if (!hide)
            return;
        try
        {
            var console = GetConsoleWindow();
            if (console != IntPtr.Zero)
                ShowWindow(console, 0); // SW_HIDE
        }
        catch (Exception exception)
        {
            LoggerInstance.Warning($"console: not hidden ({exception.GetType().Name})");
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetActiveWindow();

    private bool closeSent;

    // As Alt+F4: the window is asked to close, so the game quits its own way.
    private void CloseGame()
    {
        if (closeSent)
            return;
        closeSent = true;
        try
        {
            var window = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
            if (window == IntPtr.Zero)
                window = GetActiveWindow();
            if (window != IntPtr.Zero && PostMessage(window, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero))
            {
                LoggerInstance.Msg("VR exited: closing the game (as Alt+F4)");
                return;
            }
        }
        catch (Exception exception)
        {
            LoggerInstance.Warning($"VR exited: window close failed ({exception.GetType().Name}); quitting");
        }

        Application.Quit();
    }

    public override void OnUpdate()
    {
        Diag.WorkBegin();
        try { UpdateCore(); } finally { Diag.WorkEnd(); }
    }

    private void UpdateCore()
    {
        if (session is not null && session.RuntimeEnded && !closeSent)
            CloseGame();

        // Without VR (Auto Detect found no SteamVR, or VR did not start): the
        // game's settings get the Auto Detect SteamVR row.
        if (inert || !running)
        {
            Diag.Step("Settings");
            try { flatSettings.Update(settings); } catch (Exception e) { Report("Settings", e); }
            // After a VR session that never finished, your own settings come back.
            if ((inert || session.Current == XrSession.State.Failed) && Time.unscaledTime >= nextFlatRecovery)
            {
                nextFlatRecovery = Time.unscaledTime + 1f;
                Diag.Step("Settings");
                try { vrSettings.RecoverFlat(); } catch (Exception e) { Report("Settings", e); }
            }
        }

        if (inert)
            return;
        Diag.Heartbeat(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
        try
        {
            if (UnityEngine.Input.GetKeyDown(settings.StartKey) && session.Current is XrSession.State.Idle or XrSession.State.Failed)
                StartVr();

            if (!autoStartDone && settings.AutoStart && session.Current == XrSession.State.Idle && Settled())
            {
                autoStartDone = true;
                StartVr();
            }

            if (waitingToStart && session.Current is XrSession.State.Idle or XrSession.State.Failed)
                StartVr();

            UpdateRunning();

            if (!running)
                return;

            // The runtime's own recenter (holding the headset's system button).
            if (session.SpaceChanged)
            {
                session.SpaceChanged = false;
                rig.BodyToHead();
                rig.RequestRecenter();
            }

            Diag.Step("rig.Resolve"); rig.Resolve();
            Diag.Step("state.Update(rig"); state.Update(rig);

            // The first time the player is in the world, the view is put on
            // the body once (as the runtime's recenter does): the game spawns
            // the body before the headset pose is known.
            if (!firstRecenterDone && state.Mode == UiMode.Gameplay && rig.IsPlayer && rig.HasPose)
            {
                if (firstRecenterAt < 0f)
                    firstRecenterAt = Time.unscaledTime + 1f;
                else if (Time.unscaledTime >= firstRecenterAt)
                {
                    firstRecenterDone = true;
                    PlayerRig.FirstRecenterMark = PlayerRig.Recenters;
                    rig.BodyToHead();
                    rig.RequestRecenter();
                    LoggerInstance.Msg("rig: recentered once after the first load");
                }
            }
            vrSettings.Update(state, settings, true);
            Diag.Step("Menus");
            try { (menus ??= new VrMenus(LoggerInstance)).Update(settings, true); } catch (Exception e) { Report("Menus", e); }

            if (Time.unscaledTime >= nextRumbleMute)
            {
                nextRumbleMute = Time.unscaledTime + 3f;
                MuteGameRumble(true);
            }

            if (Time.unscaledTime >= nextDeviceCheck)
            {
                nextDeviceCheck = Time.unscaledTime + 5f;
                FlatDevices(false);
                NoOcclusionMesh();
            }

            try
            {
                Diag.Step("controllers.ReadButtons"); controllers.ReadButtons();
                input.Update(controllers, state, rig, settings, haptics, Time.unscaledDeltaTime);
                if (input.TurnDelta != 0f)
                    rig.Turn(input.TurnDelta);
            }
            catch (Exception exception)
            {
                Report("Input", exception);
            }

            Diag.Step("render.Update(settings, rig"); render.Update(settings, rig);
            Diag.Step("hands.Update(rig, settings"); hands.Update(rig, settings);
            var equipment = washer.Equipment;
            Diag.Step("haptics"); haptics.Update(settings, state.Mode == UiMode.Gameplay && equipment is not null && equipment.IsWashing);

            if (Diag.Verbose && reportAt > 0f && Time.unscaledTime >= reportAt)
            {
                reportAt = reportsLeft-- > 0 ? Time.unscaledTime + 20f : -1f;
                if (reportsLeft == 2)
                    session.LogBindings();
                LoggerInstance.Msg($"  tracking: {controllers.Describe()}");
                LoggerInstance.Msg($"  buttons: {controllers.DescribeButtons()}   state {state.StateName} ({state.Mode})"
                    + $"   fire reads {Patches.FireReads}");
            }
        }
        catch (Exception exception)
        {
            Report("Update", exception);
        }
    }

    public override void OnLateUpdate()
    {
        Diag.WorkBegin();
        try { LateUpdateCore(); } finally { Diag.WorkEnd(); }
        if (!inert && running)
            Diag.FrameDone();
    }

    private void LateUpdateCore()
    {
        Diag.Step("LateUpdate");
        // Other VR players' bodies, VR or not.
        Diag.Step("Body sync");
        try { bodySync.ApplyRemotes(); } catch (Exception e) { Report("Body sync", e); }
        if (inert || !running)
            return;

        // In VR the mouse is left free (the game locks it to the window for
        // flat play; nobody is looking at that window).
        if (Cursor.lockState != CursorLockMode.None)
            Cursor.lockState = CursorLockMode.None;
        if (!Cursor.visible)
            Cursor.visible = true;

        try
        {
            var deltaTime = Time.unscaledDeltaTime;
            Diag.Step("controllers.ReadPoses"); controllers.ReadPoses();

            {
                rig.FollowHead(state.Mode is UiMode.Gameplay or UiMode.Radial && !state.OnLadder);
                rig.ApplyHead(controllers);
                rig.DriveAnchor = hands.Settled;
                Diag.Step("Physical washer");
                try { physicalWasher.Update(rig, state, controllers, settings, haptics, deltaTime, backpack.WasherHidden); } catch (Exception e) { Report("Physical washer", e); }
                PlaceWasher();
                washer.Update(rig);
                // While spraying, the jets go to other modded players with the
                // body (their copy of this washer sprays along them).
                bool spraying;
                try { spraying = washer.Equipment is { } wash && wash != null && wash.IsWashing && WasherFixes.JetCount > 0; }
                catch { spraying = false; }
                BodySync.Spraying = spraying;
                BodySync.OwnWasher = washer.Equipment;
                rig.SyncLookAngles();
                if (Time.unscaledTime >= nextOthersAnimate)
                {
                    nextOthersAnimate = Time.unscaledTime + 2f;
                    OthersAlwaysAnimate();
                }
                body.Update(rig, deltaTime);
            }
        }
        catch (Exception exception)
        {
            Report("LateUpdate", exception);
        }

        // Each system on its own, so one failing cannot take the others down.
        var dt = Time.unscaledDeltaTime;
        Diag.Step("Hands");
        try { hands.Apply(rig, controllers, settings, dt, true); } catch (Exception e) { Report("Hands", e); }
        Belt.CaseOut = backpack.Held || backpack.Placed;
        Props.HideHints = settings.HideInteractionHints;
        Diag.Step("Belt");
        try { belt.Update(rig, state, controllers, input, hands, haptics, settings, dt); } catch (Exception e) { Report("Belt", e); }
        Diag.Step("Backpack");
        try { backpack.Update(rig, state, controllers, input, haptics, hands, settings); } catch (Exception e) { Report("Backpack", e); }
        input.FreeGripClaimed = belt.Claims || backpack.Claims || PhysicalWasher.ClaimsFree;
        input.WasherAway = PhysicalWasher.Away;
        input.PhysicalWasherOn = PhysicalWasher.Active;
        // No hand on the washer: the washer hand is a free hand too.
        if (PhysicalWasher.Away)
            hands.WasherFree = true;
        // The hand holding the hung glove shrinks away, as with anything held.
        var gloveInWasherHand = settings.LeftHanded ? backpack.GloveInLeft : backpack.GloveInRight;
        var gloveInFreeHand = settings.LeftHanded ? backpack.GloveInRight : backpack.GloveInLeft;
        hands.WasherHandHolding = belt.HeldByWasherHand || gloveInWasherHand;
        if (gloveInFreeHand)
            hands.FreeHolding = true;
        PhysicalWasher.HandBusy[0] = belt.HoldsLeft || backpack.Holds(true);
        PhysicalWasher.HandBusy[1] = belt.HoldsRight || backpack.Holds(false);
        PhysicalWasher.PlayerRoot = state.Character is { } player && player != null ? player.transform.root : null;

        // Interaction aims from the free hand (Patches): from the palm, along
        // where the controller points.
        {
            ref var free = ref settings.LeftHanded ? ref controllers.Right : ref controllers.Left;
            Patches.AimValid = rig.HasPose && free.Tracked && rig.IsPlayer;
            if (Patches.AimValid)
            {
                var toWorld = rig.TrackingToWorldRotation;
                Patches.AimRotation = toWorld * (free.AimTracked ? free.AimRotation : free.GripRotation);
                Patches.AimPosition = rig.TrackingToWorldPosition + toWorld * free.GripPosition;
            }
        }
        // No clipboard in this game: it has no task list to show on it.
        Diag.Step("Tutorial");
        try { (tutorial ??= new Tutorial(LoggerInstance, body)).Update(rig, state, settings, backpack.Held); } catch (Exception e) { Report("Tutorial", e); }
        Diag.Step("Hand aim");
        try { (handAim ??= new HandAim(LoggerInstance)).Update(state, true); } catch (Exception e) { Report("Hand aim", e); }
        Diag.Step("Palm line");
        try { palmLine.Update(state); } catch (Exception e) { Report("Palm line", e); }
        Diag.Step("Task marker");
        try { (taskMarker ??= new TaskMarker(LoggerInstance)).Update(rig, state); } catch (Exception e) { Report("Task marker", e); }
        bodySync.WasherLeft = settings.LeftHanded;
        bodySync.WasherAway = PhysicalWasher.Away;
        Patches.LocalController = rig.Controller is { } own ? own.Pointer : IntPtr.Zero;
        Patches.LocalPlayer = state.Character is { } me && me != null ? me.Pointer : IntPtr.Zero;
        bodySync.WasherHidden = backpack.WasherHidden || hands.WasherHidden
            || (rig.Assembly is { } assembly && assembly != null && !assembly.gameObject.activeInHierarchy);
        Diag.Step("Body sync");
        try { bodySync.SendOwn(rig, state, hands, backpack, belt, controllers); } catch (Exception e) { Report("Body sync", e); }
        Diag.Step("Collider");
        try { rig.UpdateHitbox(settings.CrouchHitbox && state.Mode is UiMode.Gameplay or UiMode.Radial && !state.OnLadder); } catch (Exception e) { Report("Collider", e); }
        Diag.Step("Wheel");
        try { input.LateUpdate(controllers, state, rig, settings); } catch (Exception e) { Report("Wheel", e); }
        Diag.Step("Menus");
        try { ui.Update(rig, settings, state.Mode, input, state.StateName); } catch (Exception e) { Report("Menus", e); }
        try { (faceHud ??= new FaceHud(LoggerInstance)).Update(rig, ui, state.Mode, true); } catch (Exception e) { Report("Face HUD", e); }
        Diag.Step("Pointer");
        try { pointer.Update(rig, state, ui, controllers, input, settings); } catch (Exception e) { Report("Pointer", e); }
        Diag.Step("Wrist");
        try { wrist.Update(rig, state, controllers, settings); } catch (Exception e) { Report("Wrist", e); }
        Diag.Step("Body");
        try { bodyHider.Update(rig, state); } catch (Exception e) { Report("Body", e); }
        Diag.Step("Smooth camera");
        try { smoothCamera.Update(rig, settings, true); } catch (Exception e) { Report("Smooth camera", e); }
    }

    private float nextOthersAnimate;
    private static int othersLogged;

    // Other VR players' bodies are animated every frame, whatever the
    // headset's cameras make of their visibility (switched on and off, their
    // arms jumped between poses). Flat players are left exactly as the game
    // draws them: smoothing their rigidbodies between physics steps (tried
    // 2026-11-17) made them jitter wildly, so it is gone for everyone.
    private static void OthersAlwaysAnimate()
    {
        try
        {
            foreach (var character in Compat.FindAll<Il2CppPWS.PlayerCharacter>())
            {
                if (character is null || character == null || character.IsOwner
                    || !Game.BodySync.VrCharacters.Contains(character.Pointer))
                    continue;
                if (othersLogged++ < 2)
                    MelonLogger.Msg($"[PowerWash_VR] players: {character.name} is a VR player; animated every frame (flat players left as the game draws them)");

                var visuals = character.ThirdPersonVisuals;
                if (visuals is null || visuals == null)
                    continue;
                var third = visuals.TryCast<Il2CppPWS.CharacterVisualsThirdPerson>();
                if (third is not null && third != null && third.m_cullAnimsOffScreen)
                    third.m_cullAnimsOffScreen = false;
                foreach (var animator in visuals.GetComponentsInChildren<Animator>(true))
                {
                    if (animator is not null && animator != null && animator.cullingMode != AnimatorCullingMode.AlwaysAnimate)
                        animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                }
            }
        }
        catch
        {
            // Next time.
        }
    }

    private void OnBeforeRender()
    {
        Diag.Step("BeforeRender");
        // After everything else in the frame: the mouse stays free in VR.
        if (running && Cursor.lockState != CursorLockMode.None)
            Cursor.lockState = CursorLockMode.None;
        try
        {
            Diag.Step("session.Pump"); session.Pump();
            if (running && UiPresenter.SpinWheel is not null)
                UiPresenter.KeepWheelUpright();

            if (!running || session.Current != XrSession.State.Running)
                return;

            controllers.ReadPoses();
            rig.ApplyHead(controllers);
            physicalWasher.Reapply(rig, settings);
            PlaceWasher();
            washer.Reapply();
        }
        catch (Exception exception)
        {
            Report("BeforeRender", exception);
            return;
        }

        Diag.Step("BeforeRender props");
        try
        {
            hands.Apply(rig, controllers, settings, 0f, false);
            belt.Reapply(rig, controllers, settings);
            backpack.Reapply(rig, settings, controllers);
            wrist.Reapply(rig, controllers, settings);
            taskMarker?.Reapply(rig);
            // (no clipboard in this game)
            smoothCamera.Reapply(rig);
            ui.Reapply(rig);
        }
        catch (Exception exception)
        {
            Report("BeforeRender (props)", exception);
        }
    }

    private void OnCameraPreRender()
    {
        Diag.Step("Camera pre-render");

        rig.ReapplyWasher();
        washer.Reapply();
    }

    public override void OnSceneWasLoaded(int buildIndex, string sceneName) => Diag.Trace($"scene loaded {sceneName}");

    public override void OnSceneWasUnloaded(int buildIndex, string sceneName) => Diag.Trace($"scene unloaded {sceneName}");

    public override void OnSceneWasInitialized(int buildIndex, string sceneName)
    {
        Diag.Trace($"scene initialized {sceneName}");
        if (inert || !running)
            return;

        washer.Reset();
        render.OnSceneLoaded();
    }

    public override void OnApplicationQuit()
    {
        if (inert)
            return;
        try
        {
            vrSettings?.Shutdown();
        }
        catch
        {
            // The marker recovers the flat settings next start.
        }

        haptics.Stop();
        FlatDevices(true);
    }

    // An error that repeats every frame must not flood the log or the disk.
    // Counted per place, so one noisy system cannot hide another's first error.
    private readonly Dictionary<string, int> errorCounts = new();

    private void Report(string where, Exception exception)
    {
        errorCounts.TryGetValue(where, out var count);
        errorCounts[where] = ++count;
        if (count <= 3 || count % 1000 == 0)
            LoggerInstance.Error($"{where} (error #{count}): {exception}");
    }

    private int reportsLeft;
    private float nextDeviceCheck;
    private bool loggedDevices;

    // In VR the game answers only to the controllers: the keyboard and mouse
    // are switched off in the Input System (and back on when VR stops), so
    // neither can move the view, steer a wheel or click a menu behind your back.
    private void FlatDevices(bool enable)
    {
        // This game reads the keyboard and mouse through Rewired.
        try
        {
            var controllers = Il2CppRewired.ReInput.controllers;
            var keyboard = controllers?.Keyboard;
            var mouse = controllers?.Mouse;
            if (keyboard is not null && keyboard.enabled != enable)
                keyboard.enabled = enable;
            if (mouse is not null && mouse.enabled != enable)
                mouse.enabled = enable;

            if (!enable && !loggedDevices)
            {
                loggedDevices = true;
                LoggerInstance.Msg("input: keyboard and mouse ignored while in VR");
            }
        }
        catch (Exception exception)
        {
            if (!loggedDevices)
            {
                loggedDevices = true;
                LoggerInstance.Warning($"input: keyboard/mouse not switched ({exception.GetType().Name})");
            }
        }
    }

    private VrSettings vrSettings = null!;
    private SmoothCamera smoothCamera = null!;
    private Clipboard clipboard = null!;
    private readonly PalmLine palmLine = new();
    private TaskMarker? taskMarker;
    private BodySync bodySync = null!;
    private FlatSettings flatSettings = null!;
    private System.Action? bodyBeforeRender;
    private bool occlusionLogged;

    // The runtime's hidden-area mesh (the lens edges no one sees) is drawn by
    // the render pipeline with a shader this game's build does not carry: on
    // some headsets it showed as a pink shape in the world. Not drawn at all.
    // The second game had to switch off the headset's hidden-area mesh (its
    // build lacked the shader). This game ships with VR builds' shaders; the
    // mesh is left to the render pipeline.
    private void NoOcclusionMesh()
    {
    }

    private float nextFlatRecovery;

    // The mod's crouch stages are the game's stances (standing, crouching,
    // laying), which the game networks: other players, flat or VR, see it.
    // When the game changes the stance itself (standing up to sprint or
    // jump), the view follows.
    private int sentStance = -1;
    private float sentStanceAt;

    private void SyncStance()
    {
        try
        {
            var controller = state.Character?.CharacterController;
            if (controller is null || controller == null || !rig.IsPlayer)
                return;

            var game = (int)controller.CharacterCrouchState;
            var wanted = rig.CrouchStage;
            if (wanted != sentStance)
            {
                var ok = controller.SetCrouchingState((Il2CppPWS.BaseInput.CharacterCrouchState)wanted, false);
                if (!ok)
                    ok = controller.SetCrouchingState((Il2CppPWS.BaseInput.CharacterCrouchState)wanted, true);
                sentStance = wanted;
                sentStanceAt = Time.unscaledTime;
                if (stanceLogs++ < 10)
                    LoggerInstance.Msg($"rig: stance {(Il2CppPWS.BaseInput.CharacterCrouchState)wanted} {(ok ? "set" : "refused by the game")}");
            }
            else if (game != wanted && Time.unscaledTime - sentStanceAt > 0.5f)
            {
                rig.SetCrouchStage(game);
                sentStance = game;
                sentStanceAt = Time.unscaledTime;
                if (stanceLogs++ < 10)
                    LoggerInstance.Msg($"rig: the game changed the stance to {(Il2CppPWS.BaseInput.CharacterCrouchState)game}; the view follows");
            }
        }
        catch (Exception exception)
        {
            if (stanceLogs++ < 10)
                LoggerInstance.Msg($"rig: stance not synced ({exception.GetType().Name})");
        }
    }

    private int stanceLogs;
    private bool firstRecenterDone;
    private float firstRecenterAt = -1f;

    private ref HandInput WasherHand() => ref settings.LeftHanded ? ref controllers.Left : ref controllers.Right;

    // In the washer hand, or (Physical Washer) on the belt or in the air.
    private void PlaceWasher()
    {
        if (PhysicalWasher.Away)
            rig.ApplyWasherPose(physicalWasher.Position, physicalWasher.Rotation);
        else
            rig.ApplyWasher(WasherHand(), settings);
    }

    private PhysicalWasher physicalWasher = null!;
    private Tutorial? tutorial;
    private HandAim? handAim;
    private VrMenus? menus;
    private float nextRumbleMute;
    private bool rumbleMuted;

    // The game's own rumble (VibrationController) drives both controllers -
    // washer hand and off hand - through Rewired; in VR the mod's haptics do
    // it, in the washer hand only. Told the controller cannot vibrate (the
    // game sets that again when the controller changes, so it is re-told).
    private void MuteGameRumble(bool mute)
    {
        if (!mute && !rumbleMuted)
            return;
        try
        {
            foreach (var controller in Compat.FindAll<Il2CppPWS.VibrationController>())
            {
                if (mute && controller.m_controllerSupportsVibration)
                {
                    controller.DisableVibration();
                    controller.m_controllerSupportsVibration = false;
                }
                else if (!mute)
                {
                    controller.m_controllerSupportsVibration = true;
                }
            }

            rumbleMuted = mute;
        }
        catch
        {
            // Next time round.
        }
    }
    private FaceHud? faceHud;

    private bool startPending;
    private bool waitingToStart;

    private bool startTraced, devicesTraced, prepareTraced;

    private void StartVr()
    {
        if (!startTraced)
        {
            startTraced = true;
            LoggerInstance.Msg("start: checking the OpenXR files, runtime and devices");
        }

        if (!XrSession.FilesPresent(out var missing))
        {
            LoggerInstance.Error($"Cannot start VR: {missing} is missing. Run Install.ps1 again.");
            return;
        }

        if (!RuntimeAvailable())
        {
            LoggerInstance.Warning($"No OpenXR runtime is active. Start SteamVR (or your headset's PC software), "
                + $"then press {settings.StartKey}.");
            return;
        }

        if (!devicesTraced)
        {
            devicesTraced = true;
            LoggerInstance.Msg("start: runtime found, resolving the XR input calls");
            // VR is about to start: the step trace runs (again) until VR has
            // run a while, so a crash while it starts shows where.
            Diag.KeepTracing(Time.frameCount + 3000);
        }

        if (!XrDevices.Resolve(LoggerInstance))
            return;

        if (!prepareTraced)
        {
            prepareTraced = true;
            LoggerInstance.Msg("start: XR input calls resolved, applying VR's graphics");
        }

        // VR's graphics are applied by the game while still flat, then VR starts.
        if (!startPending)
        {
            startPending = true;
            try
            {
                if (vrSettings.Prepare())
                    LoggerInstance.Msg("settings: VR's graphics applied before the headset starts");
            }
            catch (Exception exception)
            {
                Report("Settings", exception);
            }
        }

        if (!vrSettings.PrepareDone)
        {
            waitingToStart = true;
            return;
        }

        waitingToStart = false;
        startPending = false;
        HookFrame();

        WriteStartMarker();
        if (!session.Initialize(settings.RenderMode, settings.Latency))
        {
            ClearStartMarker();
            LoggerInstance.Error($"VR did not start: {session.FailureReason}");
            // Your own settings back, since VR is not coming.
            vrSettings.Update(state, settings, false);
        }
    }

    // Registered only when VR is first started, so a player who never starts
    // VR runs the game with nothing of this mod in its frame.
    private void HookFrame()
    {
        if (beforeRender is not null)
            return;

        // Held in a field so the converted delegate can never be collected.
        beforeRender = new System.Action(OnBeforeRender);
        Application.add_onBeforeRender(beforeRender);
    }

    // Tracks the session reaching and leaving the running state.
    private void UpdateRunning()
    {
        var nowRunning = session.Current == XrSession.State.Running;
        if (nowRunning == running)
            return;

        running = nowRunning;
        if (nowRunning)
        {
            Patches.Install(HarmonyInstance, LoggerInstance);
            Patches.InstallVrOnly(LoggerInstance);
        }
        Patches.VrActive = nowRunning;

        if (nowRunning)
        {
            ClearStartMarker();

            // The headset, not the window, is what the player is looking at.
            Application.runInBackground = true;
            try
            {
                // Rewired stops reading controllers when the window loses focus.
                var config = Il2CppRewired.ReInput.configuration;
                if (config is not null)
                    config.ignoreInputWhenAppNotInFocus = false;
            }
            catch (Exception exception)
            {
                LoggerInstance.Warning($"Input focus behaviour not changed ({exception.GetType().Name})");
            }

            input.Reset();
            FlatDevices(false);
            Diag.Step("render start");
            render.OnVrStarted(settings);
            Diag.Step("mirror start");
            mirror.Display = session.Display;
            mirror.Start();
            rig.RequestRecenter();
            reportAt = Time.unscaledTime + 5f;
            reportsLeft = 3;
            LoggerInstance.Msg("VR is running.");
            Diag.FullUntilFrame = Time.frameCount + 20;
            Diag.TraceUntilFrame = Time.frameCount + 600;
            NoOcclusionMesh();
        }
        else
        {
            haptics.Stop();
            input.Reset();
            FlatDevices(true);
            vrSettings.Update(state, settings, false);
            menus?.Update(settings, false);
            handAim?.Update(state, false);
            faceHud?.Restore();
            MuteGameRumble(false);
            smoothCamera.Update(rig, settings, false);
            LoggerInstance.Msg("VR stopped.");
        }
    }

    private bool Settled()
    {
        if (firstFrameTime < 0f)
            firstFrameTime = Time.unscaledTime;

        recentFrames[framesSeen % recentFrames.Length] = Time.unscaledDeltaTime;
        framesSeen++;

        if (framesSeen < 120 || Time.unscaledTime - firstFrameTime < 6f)
            return false;

        for (var index = 0; index < recentFrames.Length; index++)
        {
            if (recentFrames[index] > 0.1f)
                return false;
        }

        return true;
    }

    private static bool RuntimeAvailable()
    {
        try
        {
            var runtime = Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Khronos\OpenXR\1", "ActiveRuntime", null) as string;
            return !string.IsNullOrEmpty(runtime);
        }
        catch
        {
            // Unreadable is not the same as absent; let OpenXR decide.
            return true;
        }
    }

    // A native hang during start-up cannot be caught. The marker makes sure it
    // cannot happen twice in a row: if it is still there at load, the previous
    // automatic start never finished, and this launch stays flat.
    private static string MarkerPath =>
        Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "PowerWashVR", "starting.marker");

    private static bool StartMarkerPresent()
    {
        try
        {
            return File.Exists(MarkerPath);
        }
        catch
        {
            return false;
        }
    }

    private static void WriteStartMarker()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath)!);
            File.WriteAllText(MarkerPath, DateTime.Now.ToString("O"));
        }
        catch
        {
            // Without the marker the start still works; only the safety net is gone.
        }
    }

    private static void ClearStartMarker()
    {
        try
        {
            if (File.Exists(MarkerPath))
                File.Delete(MarkerPath);
        }
        catch
        {
            // Harmless: costs one skipped automatic start.
        }
    }
}
