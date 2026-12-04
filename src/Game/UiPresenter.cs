using System.Linq;
using MelonLoader;
using UnityEngine;
using UnityEngine.UI;

namespace PowerWashVR.Game;

// Gets the game's UI into the headset.
//
// Screen-space overlay canvases are never drawn into an XR eye buffer. The
// game's root canvas ("UIRoot") becomes ONE world-space panel, permanently -
// it is never switched between render modes, which is what made the HUD
// flicker before. It is shown in front of you whenever a menu, the equipment
// wheel or a loading screen is up, and collapsed (scale 0) while you play: the
// only HUD you see then is the wrist display (WristHud), which takes its two
// widgets out of this canvas.
//
// Other overlay canvases (fades, popups that are not under UIRoot) are drawn
// a fixed distance in front of the eyes.
internal sealed class UiPresenter
{
    private const float ReferenceWidth = 1920f, ReferenceHeight = 1080f;
    private const int ZTestAlways = 8;

    private readonly MelonLogger.Instance log;

    private Canvas? root;
    private IntPtr convertedRoot;
    private IntPtr appliedCamera;
    private bool shown;
    private float nextSearch;
    private float nextCheck;
    private float nextDepthWalk;
    private float turnedAwaySince = -1f;

    private Vector3 menuPosition;
    private Quaternion menuRotation = Quaternion.identity;

    private readonly HashSet<IntPtr> depthTouched = new();
    private readonly List<Canvas> others = new();
    private readonly List<GraphicRaycaster?> otherRaycasters = new();
    private GraphicRaycaster? rootRaycaster;

    private static readonly string[] ZTestProperties = { "unity_GUIZTestMode", "_ZTestMode", "_ZTest" };

    internal UiPresenter(MelonLogger.Instance log)
    {
        this.log = log;
    }

    internal Canvas? Root => PlayerRig.Alive(root) ? root : null;
    internal GraphicRaycaster? RootRaycaster => PlayerRig.Alive(rootRaycaster) ? rootRaycaster : null;
    internal bool Shown => shown && Root is not null;
    internal IReadOnlyList<Canvas> Others => others;
    internal IReadOnlyList<GraphicRaycaster?> OtherRaycasters => otherRaycasters;

    // What the state's name says, worked out once per state (not per frame).
    private string? classifiedState;
    private bool stSplash, stLoading, stVoid, stJobComplete, stPackSelection;

    private void ClassifyState(string stateName)
    {
        if (ReferenceEquals(stateName, classifiedState))
            return;
        classifiedState = stateName;
        stSplash = stateName.Contains("Splash", StringComparison.Ordinal);
        stLoading = stateName.Contains("Loading", StringComparison.Ordinal);
        stVoid = stLoading || stSplash || stateName.Contains("Quitting", StringComparison.Ordinal)
            || stateName.Contains("Connecting", StringComparison.Ordinal) || stateName.Contains("StartPlaying", StringComparison.Ordinal);
        stJobComplete = stateName.Contains("JobComplete", StringComparison.Ordinal);
        stPackSelection = stateName.Contains("JobPackSelection", StringComparison.Ordinal);
    }

    internal void Update(PlayerRig rig, Settings settings, UiMode mode, GameInput input, string stateName)
    {
        ClassifyState(stateName);
        this.input = input;
        atHand = mode == UiMode.Radial && input.WheelAtHand != GameInput.Side.None;
        // A wheel is held still in the world while it is up: turning or the
        // body following the head never carries it round.
        if (mode != UiMode.Radial)
        {
            wheelPinned = false;
            SpinWheel = null;
        }
        radialNow = mode == UiMode.Radial;
        // Every menu screen is half size; the wheels in front, the splash and
        // the first loading screens keep full size.
        var starting = stateName.Length == 0 || stSplash || (stLoading && !seenGameplay);
        if (mode == UiMode.Gameplay)
            seenGameplay = true;
        // The panel is laid out at the game's own reference size (as on a
        // monitor), so menus, splash and loading screens all take the full
        // width (before, menus were halved to make up for a 1920-wide layout).
        menuWidth = settings.MenuWidth;
        taskList = Clipboard.Open;
        var camera = rig.Camera;
        if (camera is null)
            return;

        var now = Time.unscaledTime;
        // The blue void: loading screens, quitting, and the first arrival in
        // the world until the view has been recentered on the body.
        // The main menu (no level, nothing behind it but black) is on the same
        // blue, from when its buttons (career and the rest) first come up.
        if (!seenMainMenu && stateName.Contains("MainMenu", StringComparison.Ordinal))
            seenMainMenu = true;
        // (Whatever the state: the loading screen also comes up while joining
        // a lobby and between other states.)
        HideControllerMaps();
        var mainMenu = seenMainMenu && mode == UiMode.Menu && !rig.IsPlayer && !stVoid
            && !stateName.Contains("Booting", StringComparison.Ordinal);
        LoadingVoid(camera, stVoid || (mainMenu && !MenuGarage.Showing)
            || (mode == UiMode.Gameplay && !PlayerRig.FirstRecenterApplied && FirstArrival(now)));
        // (After the void, so the garage's camera settings are the last word.)
        try { (garage ??= new MenuGarage(log)).Update(camera, mainMenu); } catch { }
        if (now >= nextTutorialHide)
        {
            nextTutorialHide = now + 2f;
            HideTutorials();
        }
        // The boot scene's ring, switched off: looked for from launch through
        // the first three loading screens only.
        if ((loadingScreens == 0 || loadingNow) && loadingScreens <= 3)
        {
            if (now >= nextSpinnerScan)
            {
                nextSpinnerScan = now + 0.1f;
                HidePrebootSpinner();
            }
        }
        else if (spinner is not null && loadingScreens >= 3 && !loadingNow)
        {
            // After the first three loading screens it is switched back on.
            if (spinner != null)
                spinner.SetActive(true);
            spinner = null;
            log.Msg("ui: the boot loading ring (Preboot/Spinner) switched back on");
        }

        if (Root is null && now >= nextSearch)
        {
            nextSearch = now + 2f;
            FindCanvases();
        }

        var canvas = Root;
        if (canvas is null)
        {
            // Before the game's main canvas exists (splash, first loading
            // screen) its other overlay canvases still need to reach the eyes.
            if (now >= nextCheck)
            {
                nextCheck = now + 0.5f;
                ConvertOthers(camera, settings);
            }

            return;
        }

        // Screens that bring their own root canvas (the job-complete screen
        // and others made on demand) appear after the first search.
        if (now >= nextOthersScan)
        {
            nextOthersScan = now + (mode == UiMode.Menu ? 1f : 3f);
            RescanOthers();
        }

        // The game may reset canvases on scene changes; check twice a second.
        if (now >= nextCheck)
        {
            nextCheck = now + 0.5f;
            if (canvas.renderMode != RenderMode.WorldSpace)
                convertedRoot = IntPtr.Zero;
            ConvertOthers(camera, settings);
            MuteRaycasters();
        }

        if (convertedRoot != canvas.Pointer || appliedCamera != camera.Pointer)
        {
            ConvertRoot(canvas, camera, settings);
            convertedRoot = canvas.Pointer;
            appliedCamera = camera.Pointer;
            shown = false;
            canvas.transform.localScale = Vector3.zero;
        }

        if (now >= nextReticleCheck)
        {
            nextReticleCheck = now + 10f;
            HideReticles(canvas);
        }

        // The job-complete banner comes up while you still play: shown where
        // the pause menu goes, with only the banner (and its prompt) visible.
        if (stLoading || stVoid || !rig.IsPlayer)
        {
            levelSince = -1f;
            lastPercent = -1f;
            percentText = null;
        }
        else if (mode == UiMode.Gameplay && levelSince < 0f)
            levelSince = now;
        // Back from a menu: the HUD pieces hidden behind it come back (this
        // runs before anything returns early while the panel is put away).
        if ((mode != UiMode.Menu || !rig.IsPlayer) && clutter.Count > 0)
            RestoreClutter();

        // The job-complete banner is shown with the job-complete screen
        // itself (below), not while playing on after it.
        Transform[]? banner = null;
        var wantShown = mode != UiMode.Gameplay || banner is not null;
        if (banner is not null)
            menuWidth = settings.MenuWidth;
        if (wantShown != shown)
        {
            shown = wantShown;
            if (shown)
            {
                PlaceInFront(rig, settings);
                needsPlacing = !HeadReal(rig);
                var scale = menuWidth / panelWidth;
                canvas.transform.localScale = new Vector3(scale, scale, scale);
                nextDepthWalk = 0f;
            }
            else
            {
                canvas.transform.localScale = Vector3.zero;
            }
        }

        if (!shown)
        {
            nextWheelPromptHide = 0f;
            Isolate((Transform?)null);
            return;
        }

        // (This game's HUD has no screen of its own around the banner: the
        // whole panel is collapsed but the banner.)
        if (banner is not null)
            Isolate(banner, true);
        else if (stJobComplete && JobNodes(now) is { Length: > 0 } jobNodes)
            Isolate(jobNodes, true);
        else if (taskList && Clipboard.List is { } list && list != null)
            Isolate(list.transform, true);
        else
            // (This game has no HUD screen of its own around the wheel: the
            // whole panel is collapsed but the wheel.)
            Isolate(mode == UiMode.Radial ? input.WheelRoot : null, true);

        if (mode == UiMode.Radial && now >= nextWheelPromptHide)
        {
            nextWheelPromptHide = now + 1f;
            HideWheelPrompts();
        }

        if (mode != UiMode.Menu)
            HideTooltips(mode == UiMode.Radial ? input.WheelRoot : null, now);

        // Menus opened in a level: the HUD behind them and their full-screen
        // shade (a big blue box in the headset) are collapsed.
        if (mode == UiMode.Menu && rig.IsPlayer && !stLoading && !stVoid && !stJobComplete && now >= nextClutter)
        {
            nextClutter = now + 0.5f;
            HideMenuClutter(canvas);
        }

        if (mode == UiMode.Menu && now >= nextPromptHide)
        {
            nextPromptHide = now + 1f;
            // The job-complete screen's Continue lives in its prompt bar:
            // that one stays.
            if (stJobComplete)
                ShowPromptBars();
            else
                HidePromptBars();
        }

        // Placed again once the headset's pose is real (at the very start it
        // is still at the floor, which left the first loading screen there),
        // and for each loading screen, so it comes up where you look.
        var loading = stLoading || stSplash;
        if (loading && !wasLoading)
        {
            needsPlacing = true;
            loadingScreens++;
        }

        loadingNow = loading;
        wasLoading = loading;
        if (needsPlacing && !atHand && !taskList && HeadReal(rig))
        {
            needsPlacing = false;
            PlaceInFront(rig, settings);
            if (placeLogs++ < 6)
                log.Msg($"ui: panel placed in front ({stateName}, head {rig.HeadPosition.y:0.00} m up)");
        }



        if (loading && layoutLogs < 3 && now >= nextLayoutLog)
        {
            nextLayoutLog = now + 2f;
            layoutLogs++;
            LogLayout(canvas, stateName);
        }

        // Diagnostics: the pack select screen's packs (reported invisible).
        if (stPackSelection)
        {
            if (packLogAt < 0f)
                packLogAt = now + 1.5f;
            else if (packLogAt > 0f && now >= packLogAt && packLogs < 3)
            {
                packLogAt = 0f;
                packLogs++;
                LogPacks(canvas);
            }
        }
        else
        {
            packLogAt = -1f;
        }

        // A wheel stays where it opened while it is up.
        if (!atHand && !taskList && mode != UiMode.Radial)
            FollowIfTurnedAway(rig, settings, now);
        Place(rig);

        // Spread over frames: a whole-UI walk in one frame would be a visible
        // hitch in the headset.
        if (pending is null && now >= nextDepthWalk)
        {
            nextDepthWalk = now + 6f;
            pending = canvas.GetComponentsInChildren<Graphic>(false);
            pendingIndex = 0;
        }

        if (pending is not null)
            ForceDepthStep();
    }

    // Re-applies the panel pose with the newest head data (onBeforeRender).
    internal void Reapply(PlayerRig rig)
    {
        if (shown)
            Place(rig);
    }

    private void FindCanvases()
    {
        root = null;
        rootRaycaster = null;
        depthTouched.Clear();
        others.Clear();
        otherRaycasters.Clear();
        pending = null;
        convertedRoot = IntPtr.Zero;

        var all = Compat.FindAll<Canvas>();
        if (all is null)
            return;

        for (var index = 0; index < all.Length; index++)
        {
            var canvas = all[index];
            if (canvas is null || canvas == null || !canvas.isRootCanvas)
                continue;

            var name = canvas.name;
            if (name.StartsWith("PowerWashVR", StringComparison.Ordinal))
                continue;

            if (root is null && name.StartsWith("UIRoot", StringComparison.Ordinal))
            {
                root = canvas;
                rootRaycaster = canvas.GetComponent<GraphicRaycaster>();
                Props.UiLayer = canvas.gameObject.layer;
                log.Msg($"ui: root canvas \"{name}\" ({canvas.renderMode}), raycaster "
                    + $"{(rootRaycaster is null ? "none" : "found")}");
                continue;
            }

            if (canvas.renderMode == RenderMode.ScreenSpaceOverlay)
            {
                others.Add(canvas);
                otherRaycasters.Add(canvas.GetComponent<GraphicRaycaster>());
            }
        }
    }

    // The size the game's UI is laid out for (its canvas scaler's reference
    // resolution); the panel is that many units across so everything sits
    // in it as it does on a monitor.
    private float panelWidth = ReferenceWidth, panelHeight = ReferenceHeight;

    private void ConvertRoot(Canvas canvas, Camera camera, Settings settings)
    {
        try
        {
            var scaler = canvas.GetComponent<CanvasScaler>();
            if (scaler is not null && scaler != null)
            {
                var reference = scaler.referenceResolution;
                if (scaler.uiScaleMode == CanvasScaler.ScaleMode.ScaleWithScreenSize && reference.x > 100f && reference.y > 100f)
                {
                    // At 16:9, whatever the scaler matches.
                    // The canvas height a 16:9 screen gets: the scaler mixes
                    // the width and height ratios in log space.
                    var match = Mathf.Clamp01(scaler.matchWidthOrHeight);
                    var aspect = ReferenceWidth / ReferenceHeight;
                    var height = Mathf.Pow(reference.x / aspect, 1f - match) * Mathf.Pow(reference.y, match);
                    if (scaler.screenMatchMode != CanvasScaler.ScreenMatchMode.MatchWidthOrHeight)
                        height = scaler.screenMatchMode == CanvasScaler.ScreenMatchMode.Expand
                            ? Mathf.Max(reference.y, reference.x / aspect) : Mathf.Min(reference.y, reference.x / aspect);
                    panelHeight = height;
                    panelWidth = height * ReferenceWidth / ReferenceHeight;
                }

                log.Msg($"ui: root canvas scaler {scaler.uiScaleMode}, reference {reference.x:0}x{reference.y:0}, match {scaler.matchWidthOrHeight:0.##}, "
                    + $"screen match {scaler.screenMatchMode}; panel laid out at {panelWidth:0}x{panelHeight:0}");
            }
        }
        catch (Exception exception)
        {
            log.Msg($"ui: canvas scaler not read ({exception.GetType().Name})");
        }

        ShowLayer(camera, canvas.gameObject.layer);
        canvas.renderMode = RenderMode.WorldSpace;
        canvas.worldCamera = camera;

        var rect = canvas.transform.TryCast<RectTransform>();
        if (rect is not null)
        {
            rect.sizeDelta = new Vector2(panelWidth, panelHeight);
            rect.pivot = new Vector2(0.5f, 0.5f);
        }

        // The root rect is driven by the canvas; children keep their own scale.
        for (var index = 0; index < canvas.transform.childCount; index++)
        {
            var child = canvas.transform.GetChild(index);
            if (child is not null && child != null)
                child.localScale = Vector3.one;
        }
    }

    // In front of the eyes, level, a little below eye height. Stored in
    // tracking space, so the panel stays put while you look around but
    // travels with you if the game moves the camera.
    private void PlaceInFront(PlayerRig rig, Settings settings)
    {
        var facing = Quaternion.Euler(0f, PlayerRig.Yaw(rig.HeadRotation), 0f);
        menuPosition = rig.HeadPosition + facing * new Vector3(0f, -0.12f, settings.MenuDistance);
        pinnedDistance = settings.MenuDistance;
        menuRotation = facing;
        turnedAwaySince = -1f;
    }

    // A panel left behind you comes back after you have looked away for a second.
    private void FollowIfTurnedAway(PlayerRig rig, Settings settings, float now)
    {
        var headYaw = PlayerRig.Yaw(rig.HeadRotation);
        var panelYaw = PlayerRig.Yaw(menuRotation);
        if (Mathf.Abs(Mathf.DeltaAngle(headYaw, panelYaw)) < 70f)
        {
            turnedAwaySince = -1f;
            return;
        }

        if (turnedAwaySince < 0f)
            turnedAwaySince = now;
        else if (now - turnedAwaySince > 1f)
            PlaceInFront(rig, settings);
    }

    private float nextSpinnerScan;

    // ---- Loading: a blue void ----
    // While any loading screen is up only the UI is drawn, on the game's own
    // dark blue, so a level still loading behind the panel is never seen.
    // Held at most 5 s into the first time in the world (should the
    // recenter never come).
    private float firstArrivalAt = -1f;

    private bool FirstArrival(float now)
    {
        if (firstArrivalAt < 0f)
            firstArrivalAt = now;
        return now - firstArrivalAt < 5f;
    }

    internal static readonly Color VoidBlue = new(13f / 255f, 26f / 255f, 49f / 255f, 1f);

    // The colour of this game's own loading screen (its background, averaged).
    internal static readonly Color VoidColour = new(0.04822306f, 0.19142161f, 0.31917885f, 1f);
    private Camera? voidCamera;

    // The eye camera is held on the UI alone (others must not copy it now).
    internal static bool VoidActive { get; private set; }
    private int voidMask;
    private CameraClearFlags voidClear;
    private Color voidColor;
    private bool voidLogged;

    private void LoadingVoid(Camera camera, bool loading)
    {
        if (voidCamera is not null && (!loading || voidCamera == null || voidCamera.Pointer != camera.Pointer))
        {
            // Loading over, or the game changed cameras: the old one back.
            if (voidCamera != null)
            {
                // Its own layers back, plus the UI's: a camera the game
                // switched to during loading had the UI added while it was
                // held on the UI alone, so its saved mask lacks it.
                var restored = voidMask | (1 << Props.UiLayer);
                foreach (var other in others)
                {
                    if (other is not null && other != null)
                        restored |= 1 << other.gameObject.layer;
                }

                voidCamera.cullingMask = restored;
                voidCamera.clearFlags = voidClear;
                voidCamera.backgroundColor = voidColor;
            }

            voidCamera = null;
        }

        VoidActive = loading;
        if (!loading)
            return;
        var mask = 1 << Props.UiLayer;
        if (voidCamera is null)
        {
            voidCamera = camera;
            voidMask = camera.cullingMask;
            voidClear = camera.clearFlags;
            voidColor = camera.backgroundColor;
            if (!voidLogged)
            {
                voidLogged = true;
                log.Msg("ui: loading - only the loading screen is drawn, on blue");
            }
        }

        if (camera.cullingMask != mask)
            camera.cullingMask = mask;
        if (camera.clearFlags != CameraClearFlags.SolidColor)
            camera.clearFlags = CameraClearFlags.SolidColor;
        var blue = VoidColour;
        if (camera.backgroundColor != blue)
            camera.backgroundColor = blue;
    }

    // ---- The base game's tutorials and hints: never shown in VR ----
    private float nextTutorialHide;
    private Transform? tutorialToast;
    private float nextTutorialSearch;
    private readonly List<Transform> tutorialWidgets = new();

    private void HideTutorials()
    {
        try
        {
            // Looked up again every 10 s at most (the HUD is rebuilt per level).
            var search = Time.unscaledTime >= nextTutorialSearch;
            if (search)
            {
                nextTutorialSearch = Time.unscaledTime + 10f;
                tutorialWidgets.Clear();
                var widgets = UnityEngine.Object.FindObjectsOfType(
                    Il2CppInterop.Runtime.Il2CppType.Of<Il2CppPWS.HUDTutorialView>());
                for (var index = 0; widgets is not null && index < widgets.Length; index++)
                {
                    var widget = widgets[index]?.TryCast<Il2CppPWS.HUDTutorialView>();
                    if (widget is not null && widget != null)
                        tutorialWidgets.Add(widget.transform);
                }

                if ((tutorialToast is null || tutorialToast == null) && Root is { } canvas)
                    tutorialToast = Deep(canvas.transform, "NotificationBox_Tutorial");
            }

            foreach (var widget in tutorialWidgets)
            {
                if (widget is not null && widget != null && widget.localScale != Vector3.zero)
                    widget.localScale = Vector3.zero;
            }

            if (tutorialToast is not null && tutorialToast != null && tutorialToast.localScale != Vector3.zero)
                tutorialToast.localScale = Vector3.zero;
        }
        catch
        {
        }
    }

    private static Transform? Deep(Transform node, string name)
    {
        if (node.name == name)
            return node;
        for (var index = 0; index < node.childCount; index++)
        {
            var found = Deep(node.GetChild(index), name);
            if (found is not null)
                return found;
        }

        return null;
    }
    private bool prebootHidden, loadingNow;
    private int loadingScreens;
    private GameObject? spinner;

    // The ring: the boot scene's "Preboot/Spinner" (a mesh on the UI layer,
    // drawn below the loading panel in VR). Switched off while it exists.
    private void HidePrebootSpinner()
    {
        try
        {
            var found = GameObject.Find("Preboot/Spinner");
            if (found is null || found == null || !found.activeSelf)
                return;
            found.SetActive(false);
            spinner = found;
            if (!prebootHidden)
            {
                prebootHidden = true;
                log.Msg("ui: the boot loading ring (Preboot/Spinner) switched off");
            }
        }
        catch
        {
        }
    }

    private int layoutLogs;
    private float nextLayoutLog;

    // Diagnostics: what a splash / loading screen is made of (sizes in the
    // panel's units), to see what does not fit.
    private void LogLayout(Canvas canvas, string stateName)
    {
        try
        {
            var parts = new List<string>();
            var rects = canvas.GetComponentsInChildren<RectTransform>(false);
            for (var index = 0; rects is not null && index < rects.Length && parts.Count < 40; index++)
            {
                var rect = rects[index];
                if (rect is null || rect == null || rect.Pointer == canvas.transform.Pointer)
                    continue;
                var size = rect.rect.size;
                var scale = rect.lossyScale.x / Mathf.Max(1e-9f, canvas.transform.lossyScale.x);
                if (size.x * scale < 300f && size.y * scale < 300f)
                    continue;
                parts.Add($"{rect.name} {size.x * scale:0}x{size.y * scale:0}");
            }

            log.Msg($"ui: {stateName} layout (panel {panelWidth:0}x{panelHeight:0}): {string.Join(", ", parts)}");
        }
        catch
        {
        }
    }

    private float packLogAt = -1f;
    private int packLogs;

    private void LogPacks(Canvas canvas)
    {
        try
        {
            var parts = new List<string>();
            var scale = Mathf.Max(1e-9f, canvas.transform.lossyScale.x);
            foreach (var button in canvas.GetComponentsInChildren<Il2CppFuturLab.FuturButton>(true))
            {
                if (button is null || button == null || !button.name.Contains("Pack", StringComparison.OrdinalIgnoreCase))
                    continue;
                var rect = button.transform.TryCast<RectTransform>();
                var alpha = 1f;
                for (var node = button.transform; node is not null && node != null; node = node.parent)
                {
                    var group = node.GetComponent<CanvasGroup>();
                    if (group is not null && group != null)
                        alpha *= group.alpha;
                }

                var at = canvas.transform.InverseTransformPoint(button.transform.position);
                var size = rect is null ? Vector2.zero : rect.rect.size * (rect.lossyScale.x / scale);
                var graphics = button.GetComponentsInChildren<Graphic>(false);
                var visible = 0;
                for (var index = 0; graphics is not null && index < graphics.Length; index++)
                {
                    var graphic = graphics[index];
                    if (graphic is not null && graphic != null && graphic.enabled && graphic.color.a > 0.01f && !graphic.canvasRenderer.cull)
                        visible++;
                }

                parts.Add($"{button.name}[{(button.gameObject.activeInHierarchy ? "on" : "off")} at {at.x:0},{at.y:0},{at.z:0} {size.x:0}x{size.y:0} alpha {alpha:0.00} {visible} graphic(s)]");
            }

            log.Msg($"ui: pack select: {(parts.Count == 0 ? "no pack buttons" : string.Join(", ", parts.Take(12)))}");
        }
        catch (Exception exception)
        {
            log.Msg($"ui: pack select not read ({exception.GetType().Name})");
        }
    }

    private bool needsPlacing = true, wasLoading;
    private int placeLogs;

    // A tracked head well off the floor (before tracking starts the pose is
    // the play-space origin).
    private static bool HeadReal(PlayerRig rig) => rig.HasPose && rig.HeadPosition.y > 0.4f;

    private GameInput? input;
    private bool atHand;
    private bool seenGameplay;
    private bool taskList;
    private float menuWidth = 1.7f;
    private const float WheelPanelWidth = 0.475f;

    private void Place(PlayerRig rig)
    {
        var canvas = Root;
        if (canvas is null)
            return;

        if (!rig.HasPose)
            return;

        // The nozzle and extension wheels float in front of their hand: the
        // whole panel is moved and shrunk so the wheel's centre lands there.
        var transform = canvas.transform;
        var wheel = input?.WheelTransform;
        if (atHand && input!.WheelTargetValid && wheel is not null)
        {
            var scale = WheelPanelWidth / ReferenceWidth;
            transform.localScale = new Vector3(scale, scale, scale);
            var local = transform.InverseTransformPoint(wheel.position);
            var rotation = input.WheelTargetRotation;
            transform.SetPositionAndRotation(input.WheelTargetPosition - rotation * (local * scale), rotation);
            LogWheel(rig, "at the hand", rotation);
            return;
        }

        // The task list on the clipboard: the list's own view is fitted to
        // the board and everything else of the screen is collapsed.
        if (taskList && Clipboard.List is { } list && list != null)
        {
            var view = list.viewport is not null && list.viewport != null ? list.viewport : list.transform.TryCast<RectTransform>();
            if (view is not null)
            {
                var rect = view.rect;
                var centre = transform.InverseTransformPoint(view.TransformPoint(rect.center));
                var width = transform.InverseTransformVector(view.TransformVector(new Vector3(rect.width, 0f, 0f))).magnitude;
                var height = transform.InverseTransformVector(view.TransformVector(new Vector3(0f, rect.height, 0f))).magnitude;
                if (width > 1f && height > 1f)
                {
                    var scale = Mathf.Min(Clipboard.BoardWidth * 0.9f / width, Clipboard.BoardHeight * 0.82f / height);
                    transform.localScale = new Vector3(scale, scale, scale);
                    var rotation = Clipboard.BoardRotation;
                    // A little below the clip.
                    var target = Clipboard.BoardPosition - rotation * new Vector3(0f, 0.02f, 0f);
                    transform.SetPositionAndRotation(target - rotation * (centre * scale), rotation);
                    return;
                }
            }
        }

        var menuScale = menuWidth / panelWidth;
        if (Mathf.Abs(transform.localScale.x - menuScale) > 1e-6f)
            transform.localScale = new Vector3(menuScale, menuScale, menuScale);

        if (radialNow)
        {
            if (!wheelPinned)
            {
                var facing = Quaternion.Euler(0f, PlayerRig.Yaw(rig.CameraTransform is { } eye ? eye.rotation : rig.TrackingToWorldRotation * rig.HeadRotation), 0f);
                var head = rig.CameraTransform is { } eyeAt ? eyeAt.position : rig.TrackingToWorldPosition + rig.TrackingToWorldRotation * rig.HeadPosition;
                wheelWorldPosition = head + facing * new Vector3(0f, -0.12f, pinnedDistance);
                wheelWorldRotation = facing;
                wheelPinned = true;
            }

            canvas.transform.SetPositionAndRotation(wheelWorldPosition, wheelWorldRotation);
            LogWheel(rig, "in front", wheelWorldRotation);
            return;
        }

        var toWorld = rig.TrackingToWorldRotation;
        canvas.transform.SetPositionAndRotation(rig.TrackingToWorldPosition + toWorld * menuPosition,
            toWorld * menuRotation);
    }

    // The wheel's slot ring is kept upright: something in the game turns it
    // round its centre from the camera's facing, which on a flat screen never
    // shows but in the headset spun the slots by wherever you faced last.
    internal static Transform? SpinWheel;
    private static readonly List<Transform> spinNodes = new();
    private static IntPtr spinFor;
    private static int spinLogged;
    private static int spinCount;

    internal static void KeepWheelUpright()
    {
        var wheel = SpinWheel;
        if (wheel is null || wheel == null)
            return;
        try
        {
            // The canvas the wheel is drawn on (turned to face you), and the
            // wheel itself under it.
            var canvas = wheel.GetComponentInParent<Canvas>()?.rootCanvas?.transform ?? wheel;
            var menu = wheel.GetComponentInChildren<Il2CppPWS.UI.RadialMenu>(true)?.transform ?? wheel;
            if (menu.Pointer != spinFor || menu.hierarchyCount != spinCount)
            {
                spinFor = menu.Pointer;
                spinCount = menu.hierarchyCount;
                spinNodes.Clear();
                foreach (var node in menu.GetComponentsInChildren<Transform>(true))
                {
                    if (node is not null && node != null && node.GetComponent<Canvas>() is null)
                        spinNodes.Add(node);
                }
            }

            // Every part of the wheel lies flat on the canvas: something in
            // the game turned parts of it round to face a camera that is not
            // where your eyes are (so it showed edge-on). A turn within the
            // canvas plane (a pointer spinning round) is kept.
            var face = canvas.rotation;
            var inverse = Quaternion.Inverse(face);
            foreach (var node in spinNodes)
            {
                if (node is null || node == null)
                    continue;
                var relative = (inverse * node.rotation).eulerAngles;
                if (Mathf.Abs(Mathf.DeltaAngle(relative.x, 0f)) < 0.5f && Mathf.Abs(Mathf.DeltaAngle(relative.y, 0f)) < 0.5f)
                    continue;
                if (spinLogged < 8)
                {
                    spinLogged++;
                    MelonLoader.MelonLogger.Msg($"[PowerWash_VR] wheel: \"{node.name}\" was turned off the wheel's face ({relative.x:0}, {relative.y:0}, {relative.z:0}) - laid flat");
                }

                node.rotation = face * Quaternion.Euler(0f, 0f, relative.z);
            }
        }
        catch
        {
            spinFor = IntPtr.Zero;
        }
    }

    // The loading screen's picture of your controller or keyboard and its
    // bindings (it changes with the input in use): hidden in the headset.
    // It sits deeper than a direct child of the loading screen (the first
    // version looked only there and never found it), so the whole screen is
    // searched, and checked again often: the game switches it back on.
    private readonly List<GameObject> controllerMaps = new();
    private IntPtr mapsScreen;
    private float nextMapsLook;
    private bool mapsLogged;
    private GameObject? loadingScreen;

    private void HideControllerMaps()
    {
        try
        {
            var now = Time.unscaledTime;
            if (now < nextMapsLook)
                return;
            nextMapsLook = now + 0.1f;
            // While the kept screen is showing, no search. Otherwise it is
            // looked for ten times a second (once a second, tried 2026-11-30,
            // let the picture show for a moment).
            var loading = loadingScreen;
            if (loading is null || loading == null || !loading.activeInHierarchy)
            {
                var found = GameObject.Find("Loading(Clone)");
                if (found is not null && found != null)
                    loadingScreen = found;
                loading = loadingScreen;
            }

            if (loading is null || loading == null || !loading.activeInHierarchy)
            {
                if (loading is null || loading == null)
                {
                    controllerMaps.Clear();
                    mapsScreen = IntPtr.Zero;
                }

                return;
            }

            if (loading.Pointer != mapsScreen)
            {
                mapsScreen = loading.Pointer;
                controllerMaps.Clear();
                foreach (var node in loading.GetComponentsInChildren<Transform>(true))
                {
                    if (node is null || node == null)
                        continue;
                    var name = node.name;
                    if (name == "ControllerMaps" || (name.StartsWith("ControllerMap", StringComparison.Ordinal)
                        && (node.parent is null || node.parent.name != "ControllerMaps")))
                        controllerMaps.Add(node.gameObject);
                }
            }

            foreach (var maps in controllerMaps)
            {
                if (maps is null || maps == null || !maps.activeSelf)
                    continue;
                maps.SetActive(false);
                if (!mapsLogged)
                {
                    mapsLogged = true;
                    var path = maps.name;
                    for (var node = maps.transform.parent; node is not null && node != null && node.Pointer != loading.transform.Pointer; node = node.parent)
                        path = node.name + "/" + path;
                    log.Msg($"ui: the loading screen's controls picture hidden (Loading(Clone)/{path})");
                }
            }
        }
        catch
        {
            controllerMaps.Clear();
            mapsScreen = IntPtr.Zero;
        }
    }

    private int wheelLogs;
    private int wheelLogFrame = -100;

    // A few lines on the first frames of each wheel: which way it was put
    // against which way the head faces.
    private void LogWheel(PlayerRig rig, string how, Quaternion rotation)
    {
        SpinWheel = input?.WheelTransform;
        KeepWheelUpright();
        var frame = Time.frameCount;
        if (wheelLogs >= 40)
            return;
        if (frame - wheelLogFrame > 30)
            wheelLogFrame = frame;
        if (frame - wheelLogFrame > 2)
            return;
        wheelLogs++;
        var head = rig.CameraTransform is { } eye ? eye.rotation.eulerAngles : Vector3.zero;
        var wheelRoot = input?.WheelTransform;
        var inner = wheelRoot is not null && wheelRoot != null ? wheelRoot.rotation.eulerAngles : Vector3.zero;
        log.Msg($"wheel placed {how}: wheel {rotation.eulerAngles}, head {head}, wheel graphic {inner}, valid {input?.WheelTargetValid}");
    }

    private bool wheelPinned, radialNow, seenMainMenu;
    private MenuGarage? garage;
    private float pinnedDistance = 1f;
    private Vector3 wheelWorldPosition;
    private Quaternion wheelWorldRotation = Quaternion.identity;

    private readonly Dictionary<IntPtr, List<(Transform Node, Vector3 Scale)>> otherScales = new();

    private void ConvertOthers(Camera camera, Settings settings)
    {
        for (var index = others.Count - 1; index >= 0; index--)
        {
            var canvas = others[index];
            if (canvas is null || canvas == null)
                continue;

            // A canvas caught as a root while it was being made (the gameplay
            // HUD, before it is put under UIRoot) is not one: give it back.
            if (!canvas.isRootCanvas || UnderRoot(canvas))
            {
                Release(canvas);
                others.RemoveAt(index);
                otherRaycasters.RemoveAt(index);
                continue;
            }

            if (canvas.renderMode == RenderMode.ScreenSpaceCamera && canvas.worldCamera is not null
                && canvas.worldCamera.Pointer == camera.Pointer)
                continue;

            ShowLayer(camera, canvas.gameObject.layer);
            canvas.renderMode = RenderMode.ScreenSpaceCamera;
            canvas.worldCamera = camera;
            canvas.planeDistance = settings.MenuDistance * 0.9f;

            // Shrunk so the edges of a full-screen canvas sit inside the view.
            if (!otherScales.TryGetValue(canvas.Pointer, out var saved))
            {
                saved = new List<(Transform, Vector3)>();
                otherScales[canvas.Pointer] = saved;
                for (var child = 0; child < canvas.transform.childCount; child++)
                {
                    var node = canvas.transform.GetChild(child);
                    if (node is not null && node != null)
                        saved.Add((node, node.localScale));
                }
            }

            foreach (var (node, _) in saved)
            {
                if (node is not null && node != null)
                    node.localScale = new Vector3(0.6f, 0.6f, 1f);
            }
        }
    }

    private bool UnderRoot(Canvas canvas)
    {
        var main = Root;
        if (main is null)
            return false;
        var top = canvas.transform.root;
        return top is not null && top != null && top.Pointer == main.transform.Pointer;
    }

    private void Release(Canvas canvas)
    {
        if (!otherScales.Remove(canvas.Pointer, out var saved))
            return;
        foreach (var (node, scale) in saved)
        {
            if (node is not null && node != null)
                node.localScale = scale;
        }

        log.Msg($"ui: \"{canvas.name}\" is part of the main UI again; left as it was");
    }


    private readonly List<(Transform Node, CanvasGroup? Group)> bannerWidgets = new();
    private float nextBannerPoll;
    private Transform[]? bannerShown;

    // The job-complete banner and its prompt are HUD widgets that fade in
    // (their canvas group) while you still play. Polled four times a second
    // during gameplay; the widgets are looked up again every few seconds
    // until found.
    // The job-complete banner's widgets (searched for if not known yet).
    private Transform[]? JobNodes(float now)
    {
        bannerWidgets.RemoveAll(entry => entry.Node is null || entry.Node == null);
        if (bannerWidgets.Count == 0 && now >= nextBannerSearch)
        {
            nextBannerSearch = now + 1f;
            try
            {
                var banners = UnityEngine.Object.FindObjectsOfType(
                    Il2CppInterop.Runtime.Il2CppType.Of<Il2CppPWS.HUDGameJobCompleteAnimationView>());
                for (var index = 0; banners is not null && index < banners.Length; index++)
                {
                    var widget = banners[index]?.TryCast<Il2CppPWS.HUDGameJobCompleteAnimationView>();
                    if (widget is not null && widget != null)
                        bannerWidgets.Add((widget.transform, widget.GetComponent<CanvasGroup>()));
                }
            }
            catch
            {
            }
        }

        return bannerWidgets.Count == 0 ? null : bannerWidgets.Select(entry => entry.Node!).ToArray();
    }

    private bool bannerArmed;
    private float finishedUntil = -1f;
    private float lastPercent = -1f;
    private Il2CppTMPro.TMP_Text? percentText;
    private float nextPercentSearch;

    // The job's percentage (the game's own clean percentage widget) going to
    // 100: the banner is shown for the next 8 s.
    private bool JobJustFinished(float now)
    {
        try
        {
            if ((percentText is null || percentText == null) && now >= nextPercentSearch)
            {
                nextPercentSearch = now + 2f;
                var views = UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<Il2CppPWS.HUDGameJobCleanPercentageView>());
                for (var index = 0; views is not null && index < views.Length && (percentText is null || percentText == null); index++)
                {
                    var view = views[index]?.TryCast<Component>();
                    if (view is null || view == null)
                        continue;
                    foreach (var text in view.GetComponentsInChildren<Il2CppTMPro.TMP_Text>(true))
                    {
                        if (text is not null && text != null && (text.text ?? "").Contains('%'))
                        {
                            percentText = text;
                            break;
                        }
                    }
                }
            }

            if (percentText is not null && percentText != null)
            {
                var digits = new string((percentText.text ?? "").Where(c => char.IsDigit(c) || c == '.').ToArray());
                if (float.TryParse(digits, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var percent))
                {
                    if (percent >= 99.95f && lastPercent >= 0f && lastPercent < 99.95f)
                    {
                        finishedUntil = now + 8f;
                        log.Msg("ui: the job reached 100 %, banner shown in front");
                    }

                    lastPercent = percent;
                }
            }
        }
        catch
        {
            // No banner from this then.
        }

        return now < finishedUntil;
    }
    private float levelSince = -1f;

    private Transform[]? JobBanner(float now)
    {
        // The first game's job-complete widget is also up for a while when a
        // level starts (it showed the whole HUD in front during the tutorial
        // hints): only a banner that comes up after the first 20 s of play
        // counts.
        if (levelSince < 0f || now - levelSince < 20f)
        {
            bannerArmed = false;
            return null;
        }
        if (now < nextBannerPoll)
            return bannerShown;
        nextBannerPoll = now + 0.25f;

        bannerWidgets.RemoveAll(entry => entry.Node is null || entry.Node == null);
        if (bannerWidgets.Count == 0 && now >= nextBannerSearch)
        {
            nextBannerSearch = now + 3f;
            try
            {
                var banners = UnityEngine.Object.FindObjectsOfType(
                    Il2CppInterop.Runtime.Il2CppType.Of<Il2CppPWS.HUDGameJobCompleteAnimationView>());
                for (var index = 0; banners is not null && index < banners.Length; index++)
                {
                    var widget = banners[index]?.TryCast<Il2CppPWS.HUDGameJobCompleteAnimationView>();
                    if (widget is not null && widget != null)
                        bannerWidgets.Add((widget.transform, widget.GetComponent<CanvasGroup>()));
                }

                // The "Job finished - press to continue" prompt is left out:
                // only the banner is shown.
            }
            catch
            {
                // Next search.
            }
        }

        List<Transform>? up = null;
        foreach (var (node, group) in bannerWidgets)
        {
            if (!node.gameObject.activeInHierarchy)
                continue;
            var alpha = group is not null && group != null ? group.alpha : 1f;
            if (alpha > 0.02f)
                (up ??= new List<Transform>()).Add(node);
        }

        // It must come up while playing (not be up from before), or the job
        // has just reached 100 %.
        var finished = JobJustFinished(now);
        if (up is null)
            bannerArmed = true;
        else if (!bannerArmed && bannerShown is null && !finished)
            up = null;
        if (finished && up is null && bannerWidgets.Count > 0)
            up = bannerWidgets.Select(entry => entry.Node!).Where(node => node is not null && node != null).ToList();

        var was = bannerShown is not null;
        // A banner that never fades is not the job-complete moment (left
        // visible by the HUD): after 15 s it is no longer brought in front.
        if (up is null)
        {
            bannerSince = -1f;
        }
        else
        {
            if (bannerSince < 0f)
                bannerSince = now;
            if (now - bannerSince > 15f && !finished)
                up = null;
        }

        bannerShown = up?.ToArray();
        if (bannerShown is not null && !was && bannerLogs++ < 5)
            log.Msg($"ui: job complete banner up, shown in front ({string.Join(", ", bannerShown.Select(part => part.name))})");
        return bannerShown;
    }

    private float nextBannerSearch;
    private int bannerLogs;
    private float bannerSince = -1f;

    private float nextReticleCheck;
    private float nextOthersScan;

    private void RescanOthers()
    {
        try
        {
            var all = Compat.FindAll<Canvas>();
            for (var index = 0; all is not null && index < all.Length; index++)
            {
                var canvas = all[index];
                if (canvas is null || canvas == null || !canvas.isRootCanvas || canvas.renderMode != RenderMode.ScreenSpaceOverlay)
                    continue;
                if (canvas.name.StartsWith("PowerWashVR", StringComparison.Ordinal) || (root is not null && canvas.Pointer == root.Pointer)
                    || UnderRoot(canvas) || canvas.transform.parent is not null)
                    continue;
                if (others.Any(known => known is not null && known != null && known.Pointer == canvas.Pointer))
                    continue;
                others.Add(canvas);
                otherRaycasters.Add(canvas.GetComponent<GraphicRaycaster>());
                log.Msg($"ui: new screen canvas \"{canvas.name}\" brought into view");
            }
        }
        catch
        {
            // Next scan.
        }
    }
    private float nextPromptHide;
    private float nextWheelPromptHide;
    private bool wheelPromptsLogged;

    // The wheels' "Release to select" and "/ Change ..." prompts name flat
    // controls: collapsed while a wheel is up (looked for once a second).
    private void HideWheelPrompts()
    {
        var count = 0;
        try
        {
            foreach (var type in new[]
            {
                Il2CppInterop.Runtime.Il2CppType.Of<Il2CppPWS.UI.RadialMenuInfo>(),
                Il2CppInterop.Runtime.Il2CppType.Of<Il2CppPWS.UI.RadialMenuInfo>(),
            })
            {
                var all = UnityEngine.Object.FindObjectsOfType(type);
                for (var index = 0; all is not null && index < all.Length; index++)
                {
                    var component = all[index]?.TryCast<Component>();
                    if (component is null || component == null || component.transform.localScale == Vector3.zero)
                        continue;
                    component.transform.localScale = Vector3.zero;
                    count++;
                }
            }
        }
        catch
        {
            // Next second.
        }

        if (count > 0 && !wheelPromptsLogged)
        {
            wheelPromptsLogged = true;
            log.Msg($"ui: {count} wheel prompt(s) hidden");
        }
    }
    // Tooltips (the wheels' info boxes and the like) describe flat controls
    // and float in the wrong place in VR: kept collapsed. The wheel is looked
    // over when its hierarchy changes; info box widgets anywhere once a
    // second; the found ones are held at zero scale every frame.
    private readonly List<Transform> tooltips = new();
    private readonly HashSet<IntPtr> tooltipKnown = new();
    private int tooltipHierarchy = -1;
    private IntPtr tooltipRoot;
    private float nextTooltipScan;
    private int tooltipLogs;
    private bool wheelTreeLogged;

    private static bool TooltipName(string name) =>
        name.Contains("tooltip", StringComparison.OrdinalIgnoreCase) || name.Contains("tool_tip", StringComparison.OrdinalIgnoreCase)
        || name.Contains("infobox", StringComparison.OrdinalIgnoreCase) || name.Contains("info_box", StringComparison.OrdinalIgnoreCase)
        || name.Contains("infopanel", StringComparison.OrdinalIgnoreCase) || name.Contains("info panel", StringComparison.OrdinalIgnoreCase)
        || name.Contains("hintbox", StringComparison.OrdinalIgnoreCase);

    private void AddTooltip(Transform node, string why)
    {
        if (!tooltipKnown.Add(node.Pointer))
            return;
        tooltips.Add(node);
        if (tooltipLogs++ < 20)
            log.Msg($"ui: tooltip \"{node.name}\" hidden ({why})");
    }

    private void HideTooltips(Transform? wheel, float now)
    {
        try
        {
            if (wheel is not null && wheel != null)
            {
                var size = wheel.hierarchyCount;
                if (size != tooltipHierarchy || wheel.Pointer != tooltipRoot)
                {
                    tooltipHierarchy = size;
                    tooltipRoot = wheel.Pointer;
                    var nodes = wheel.GetComponentsInChildren<Transform>(true);
                    if (!wheelTreeLogged && nodes is not null)
                    {
                        wheelTreeLogged = true;
                        var names = new List<string>();
                        for (var index = 0; index < nodes.Length && names.Count < 150; index++)
                        {
                            if (nodes[index] is { } n && n != null)
                                names.Add(n.name);
                        }

                        log.Msg($"ui: wheel parts: {string.Join(", ", names.Distinct())}");
                    }

                    for (var index = 0; nodes is not null && index < nodes.Length; index++)
                    {
                        var node = nodes[index];
                        if (node is not null && node != null && TooltipName(node.name))
                            AddTooltip(node, "wheel");
                    }
                }
            }

            if (now >= nextTooltipScan)
            {
                nextTooltipScan = now + 3f;
                var boxes = UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<Il2CppPWS.HUDMessagesPanelView>());
                for (var index = 0; boxes is not null && index < boxes.Length; index++)
                {
                    var box = boxes[index]?.TryCast<Component>();
                    if (box is not null && box != null)
                        AddTooltip(box.transform, "info box");
                }

                tooltips.RemoveAll(node => node is null || node == null);
            }

            for (var index = 0; index < tooltips.Count; index++)
            {
                var node = tooltips[index];
                if (node is not null && node != null && node.localScale != Vector3.zero)
                    node.localScale = Vector3.zero;
            }
        }
        catch
        {
            // Next frame.
        }
    }

    private int raycastersMuted;

    // The game's own UI raycasting follows a pointer that, with the mouse
    // gone, sits at the middle of the view: the head would hover and select
    // menu items. The laser does its own hit testing, so the game's
    // raycasters are switched off.
    private float nextMute;

    private void MuteRaycasters()
    {
        if (Time.unscaledTime < nextMute)
            return;
        nextMute = Time.unscaledTime + 2f;
        try
        {
            var all = UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<GraphicRaycaster>());
            var muted = 0;
            for (var index = 0; all is not null && index < all.Length; index++)
            {
                var raycaster = all[index]?.TryCast<GraphicRaycaster>();
                if (raycaster is null || raycaster == null || !raycaster.enabled)
                    continue;
                raycaster.enabled = false;
                muted++;
            }

            if (muted > 0 && raycastersMuted++ < 5)
                log.Msg($"ui: {muted} game UI raycaster(s) switched off (the head no longer hovers menus)");
        }
        catch
        {
            // Next check.
        }
    }
    private bool promptsLogged;

    // The menus' prompt bar (Close, Select, Reset Pack Progress, View
    // Messages...) names keys and pad buttons; in VR the laser does all of
    // it, so the bar is gone.
    private readonly List<Transform> hiddenBars = new();

    private void ShowPromptBars()
    {
        foreach (var bar in hiddenBars)
        {
            if (bar is not null && bar != null && bar.localScale == Vector3.zero)
                bar.localScale = Vector3.one;
        }

        hiddenBars.Clear();
    }

    private void HidePromptBars()
    {
        try
        {
            var bars = UnityEngine.Object.FindObjectsOfType(
                Il2CppInterop.Runtime.Il2CppType.Of<Il2CppPWS.UsableEquipmentPrompt>());
            var count = 0;
            for (var index = 0; bars is not null && index < bars.Length; index++)
            {
                var bar = bars[index]?.TryCast<Component>();
                if (bar is null || bar == null || bar.transform.localScale == Vector3.zero)
                    continue;
                bar.transform.localScale = Vector3.zero;
                hiddenBars.Add(bar.transform);
                count++;
            }

            if (count > 0 && !promptsLogged)
            {
                promptsLogged = true;
                log.Msg($"ui: {count} menu prompt bar(s) hidden");
            }
        }
        catch
        {
            // Try again next second.
        }
    }

    private float nextClutter;
    private readonly List<(Transform? Node, Vector3 Scale, Graphic? Graphic)> clutter = new();
    private readonly HashSet<IntPtr> clutterKnown = new();
    private readonly HashSet<string> clutterLogged = new();
    private static readonly string[] ShadeWords = { "shadow", "blur", "dim", "fade", "shade", "overlay", "vignette", "darken" };

    private void HideMenuClutter(Canvas canvas)
    {
        try
        {
            var root = canvas.transform;
            var panel = canvas.GetComponent<RectTransform>()?.rect.size ?? new Vector2(ReferenceWidth, ReferenceHeight);

            // The HUD screen's own pieces that are not menus (the progress
            // circle's backing and the like): collapsed, except the inventory
            // (and on the job-complete screen, its banner and prompts).
            var gameplay = FindNamed(root, "Gameplay(Clone)", 4);
            if (gameplay is not null)
            {
                for (var index = 0; index < gameplay.childCount; index++)
                {
                    var child = gameplay.GetChild(index);
                    if (child is null || child == null || clutterKnown.Contains(child.Pointer))
                        continue;
                    var name = child.name;
                    var keep = stJobComplete
                        ? Contains(name, "Job", "Star", "Money", "Prompt", "Button", "Tint", "Complete", "Reward", "Popup")
                        : Contains(name, "Inventory", "Popup");
                    Note($"ui: HUD screen part \"{name}\" {(keep ? "kept" : "collapsed")} ({classifiedState})");
                    if (keep)
                        continue;
                    clutterKnown.Add(child.Pointer);
                    clutter.Add((child, child.localScale, null));
                    child.localScale = Vector3.zero;
                }
            }
            foreach (var graphic in canvas.GetComponentsInChildren<Graphic>(false))
            {
                if (graphic is null || graphic == null || !graphic.enabled || clutterKnown.Contains(graphic.Pointer))
                    continue;
                var node = graphic.transform;
                // The gameplay HUD's own widgets behind the menu (the screen
                // holds menus of its own too, like the inventory: only its HUD
                // parts are collapsed).
                var hud = Ancestor(node, "Gameplay(Clone)", root);
                if (hud is not null)
                {
                    clutterKnown.Add(graphic.Pointer);
                    var widget = HudWidget(node, hud, stJobComplete);
                    // The inventory's own full-screen backdrop (a big blue box
                    // in the headset).
                    if (widget is null && !stJobComplete && FullScreen(canvas, graphic, panel) && graphic.TryCast<Il2CppTMPro.TMP_Text>() is null)
                    {
                        clutter.Add((null, Vector3.one, graphic));
                        graphic.enabled = false;
                        Note($"ui: menu backdrop \"{Path(graphic.transform)}\" hidden");
                        continue;
                    }

                    if (widget is not null && clutterKnown.Add(widget.Pointer))
                    {
                        clutter.Add((widget, widget.localScale, null));
                        widget.localScale = Vector3.zero;
                        Note($"ui: HUD part \"{widget.name}\" collapsed behind the menu");
                    }

                    continue;
                }

                // A full-screen shade: as big as the panel, see-through, or
                // named like one; no text on it.
                if (graphic.TryCast<Il2CppTMPro.TMP_Text>() is not null)
                    continue;
                var rect = graphic.rectTransform.rect.size;
                var lossy = graphic.rectTransform.lossyScale;
                var canvasScale = canvas.transform.lossyScale;
                var size = new Vector2(rect.x * Mathf.Abs(lossy.x / Mathf.Max(1e-6f, canvasScale.x)),
                    rect.y * Mathf.Abs(lossy.y / Mathf.Max(1e-6f, canvasScale.y)));
                var full = size.x >= panel.x * 0.85f && size.y >= panel.y * 0.85f;
                if (size.x >= panel.x * 0.5f && size.y >= panel.y * 0.5f)
                    Note($"ui: large menu graphic \"{Path(graphic.transform)}\" {size.x:0}x{size.y:0} colour {graphic.color}");
                var named = ShadeWords.Any(word => graphic.name.Contains(word, StringComparison.OrdinalIgnoreCase));
                if (!(full && (graphic.color.a < 0.99f || named)) && !(named && size.x >= panel.x * 0.5f))
                    continue;
                clutterKnown.Add(graphic.Pointer);
                clutter.Add((null, Vector3.one, graphic));
                graphic.enabled = false;
                Note($"ui: menu shade \"{Path(graphic.transform)}\" ({size.x:0}x{size.y:0}, alpha {graphic.color.a:0.00}) hidden");
            }
        }
        catch
        {
            // Next pass.
        }
    }

    // The nearest ancestor (up to the HUD screen) carrying one of the game's
    // HUD views (HUD..., the wheel, the equipment prompt).
    private static bool FullScreen(Canvas canvas, Graphic graphic, Vector2 panel)
    {
        var rect = graphic.rectTransform.rect.size;
        var lossy = graphic.rectTransform.lossyScale;
        var canvasScale = canvas.transform.lossyScale;
        var width = rect.x * Mathf.Abs(lossy.x / Mathf.Max(1e-6f, canvasScale.x));
        var height = rect.y * Mathf.Abs(lossy.y / Mathf.Max(1e-6f, canvasScale.y));
        return width >= panel.x * 0.85f && height >= panel.y * 0.85f;
    }

    // jobComplete: the job-complete banner and its continue prompt stay.
    private static Transform? HudWidget(Transform node, Transform hud, bool jobComplete)
    {
        for (var at = node; at is not null && at != null && at.Pointer != hud.Pointer; at = at.parent)
        {
            foreach (var component in at.GetComponents<MonoBehaviour>())
            {
                if (component is null || component == null)
                    continue;
                string name;
                try
                {
                    name = component.GetIl2CppType().Name;
                }
                catch
                {
                    continue;
                }

                if (jobComplete && (name == "HUDGameJobCompleteAnimationView" || name == "UsableEquipmentPrompt"
                        || name == "HUDStarsAndMoneyView" || name == "HUDStarsAndMoney" || name == "HUDStarRating"))
                    return null;
                if (name.StartsWith("HUD", StringComparison.Ordinal) || name == "RadialMenu" || name == "UsableEquipmentPrompt")
                    return at;
            }
        }

        return null;
    }

    private static bool Contains(string name, params string[] words) =>
        words.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static Transform? FindNamed(Transform node, string name, int depth)
    {
        if (node.name == name)
            return node;
        if (depth <= 0)
            return null;
        for (var index = 0; index < node.childCount; index++)
        {
            var found = FindNamed(node.GetChild(index), name, depth - 1);
            if (found is not null)
                return found;
        }

        return null;
    }

    private string noteState = "";

    private void Note(string message)
    {
        if (!ReferenceEquals(noteState, classifiedState))
        {
            noteState = classifiedState ?? "";
            clutterLogged.Clear();
        }

        if (clutterLogged.Count < 120 && clutterLogged.Add(message))
            log.Msg(message);
    }

    private static Transform? Ancestor(Transform node, string name, Transform stop)
    {
        for (var at = node; at is not null && at != null && at.Pointer != stop.Pointer; at = at.parent)
        {
            if (at.name == name)
                return at;
        }

        return null;
    }

    private static string Path(Transform node)
    {
        var path = node.name;
        var depth = 0;
        for (var at = node.parent; at is not null && at != null && depth < 4; at = at.parent, depth++)
            path = at.name + "/" + path;
        return path;
    }

    private void RestoreClutter()
    {
        foreach (var (node, scale, graphic) in clutter)
        {
            try
            {
                if (node is not null && node != null)
                    node.localScale = scale;
                if (graphic is not null && graphic != null)
                    graphic.enabled = true;
            }
            catch
            {
            }
        }

        clutter.Clear();
        clutterKnown.Clear();
    }

    // While a wheel is up, the rest of the gameplay HUD (stance indicator,
    // prompts, equipment readouts) is collapsed so only the wheel shows.
    private readonly List<(Transform Node, Vector3 Scale)> isolated = new();
    private IntPtr isolatedFor;

    private void Isolate(Transform? wheel, bool toRoot = false) =>
        Isolate(wheel is null || wheel == null ? Array.Empty<Transform>() : new[] { wheel }, toRoot);

    private void Isolate(Transform[] keep, bool toRoot = false)
    {
        var pointer = IntPtr.Zero;
        foreach (var node in keep)
            pointer = (IntPtr)((long)pointer * 31 + (long)node.Pointer);
        if (pointer == isolatedFor)
            return;

        foreach (var (node, scale) in isolated)
        {
            if (node is not null && node != null)
                node.localScale = scale;
        }

        isolated.Clear();
        isolatedFor = pointer;
        if (pointer == IntPtr.Zero)
            return;

        // Walk up from each kept item to the gameplay HUD screen (or the root),
        // collapsing every sibling along the way.
        var path = new HashSet<IntPtr>();
        var tops = new List<(Transform Start, Transform Top)>();
        foreach (var start in keep)
        {
            for (var node = start; node is not null && node != null; node = node.parent)
            {
                path.Add(node.Pointer);
                if (toRoot ? node.parent is null || node.parent == null || (Root is { } canvasRoot && node.Pointer == canvasRoot.transform.Pointer)
                        : node.name.StartsWith("Screen_GameplayHUD", StringComparison.Ordinal))
                {
                    tops.Add((start, node));
                    break;
                }
            }
        }

        var done = new HashSet<IntPtr>();
        foreach (var (start, top) in tops)
        {
            for (var node = start.parent; node is not null && node != null; node = node.parent)
            {
                if (done.Add(node.Pointer))
                {
                    for (var index = 0; index < node.childCount; index++)
                    {
                        var child = node.GetChild(index);
                        if (child is null || child == null || path.Contains(child.Pointer)
                            || child.name.Contains("Radial", StringComparison.OrdinalIgnoreCase))
                            continue;
                        isolated.Add((child, child.localScale));
                        child.localScale = Vector3.zero;
                    }
                }

                if (node.Pointer == top.Pointer)
                    break;
            }
        }
    }

    // The flat game's crosshair (and its interaction reticle) are gone for
    // good in VR: you aim with the washer itself.
    private void HideReticles(Canvas canvas)
    {
        try
        {
            var widgets = UnityEngine.Object.FindObjectsOfType(
                Il2CppInterop.Runtime.Il2CppType.Of<Il2CppPWS.HUDCrosshairView>());
            if (widgets is not null)
            {
                for (var index = 0; index < widgets.Length; index++)
                {
                    var widget = widgets[index]?.TryCast<Component>();
                    if (widget is not null && widget != null && widget.transform.localScale != Vector3.zero)
                        widget.transform.localScale = Vector3.zero;
                }
            }
        }
        catch
        {
            // Name search below still applies.
        }

        HideNamed(canvas.transform, 0);
        foreach (var other in others)
        {
            if (other is not null && other != null)
                HideNamed(other.transform, 0);
        }
    }

    private static void HideNamed(Transform node, int depth)
    {
        if (depth > 10)
            return;

        for (var index = 0; index < node.childCount; index++)
        {
            var child = node.GetChild(index);
            if (child is null || child == null)
                continue;

            var name = child.name;
            if (name.Contains("Reticle", StringComparison.OrdinalIgnoreCase) || name.Contains("Crosshair", StringComparison.OrdinalIgnoreCase))
            {
                if (child.localScale != Vector3.zero)
                    child.localScale = Vector3.zero;
                continue;
            }

            HideNamed(child, depth + 1);
        }
    }

    private static void ShowLayer(Camera camera, int layer)
    {
        var bit = 1 << layer;
        var mask = camera.cullingMask;
        if ((mask & bit) == 0)
            camera.cullingMask = mask | bit;
    }

    private Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase<Graphic>? pending;
    private int pendingIndex;

    // Menus are drawn over the world, so a wall close to the face cannot cut
    // through the panel.
    private void ForceDepthStep()
    {
        var graphics = pending!;
        var end = Math.Min(pendingIndex + 40, graphics.Length);

        for (var index = pendingIndex; index < end; index++)
        {
            var graphic = graphics[index];
            if (graphic is null || graphic == null)
                continue;

            Material? material;
            try
            {
                material = graphic.materialForRendering;
            }
            catch
            {
                continue;
            }

            if (material is null || material == null || !depthTouched.Add(material.Pointer))
                continue;

            for (var property = 0; property < ZTestProperties.Length; property++)
            {
                try
                {
                    if (material.HasProperty(ZTestProperties[property]))
                        material.SetInt(ZTestProperties[property], ZTestAlways);
                }
                catch
                {
                    // Not every UI shader has every name.
                }
            }
        }

        pendingIndex = end;
        if (pendingIndex >= graphics.Length)
            pending = null;
    }
}
