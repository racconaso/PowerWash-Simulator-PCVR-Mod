using System.Linq;
using MelonLoader;
using PowerWashVR.Input;
using UnityEngine;
using UnityEngine.UI;

namespace PowerWashVR.Game;

// The task list on a clipboard. Reach the washer hand up beside its ear (or
// behind the head) and hold grip: a clipboard comes out in that hand, the
// washer is put away, and the game's own task list is shown on the board,
// trimmed to its list of tasks. The other hand points a laser at it to pick
// a task as in the flat game, and its stick scrolls the list. Letting go of
// the grip puts the clipboard away and brings the washer back.
internal sealed class Clipboard
{
    internal const float BoardWidth = 0.30f;
    internal const float BoardHeight = 0.40f;
    private const float EarReach = 0.2f;

    private readonly MelonLogger.Instance log;
    private readonly BodyFrame body;
    private GameObject? board;
    private Transform? boardTransform;

    private float heldSince;

    private float nextListSearch;

    // Grip held with the clipboard out.
    internal static bool Held { get; private set; }

    // The game's task list is open and shown on the clipboard.
    internal static bool Open { get; private set; }

    internal static Vector3 BoardPosition { get; private set; }
    internal static Quaternion BoardRotation { get; private set; } = Quaternion.identity;

    // The task list itself: the game's scroll view of tasks.
    internal static ScrollRect? List => null;

    internal Clipboard(MelonLogger.Instance log, BodyFrame body)
    {
        this.log = log;
        this.body = body;
    }

    internal void Update(PlayerRig rig, GameState state, Controllers controllers, GameInput input, Haptics haptics,
        UiPresenter ui, Settings settings)
    {
        ref var hand = ref settings.LeftHanded ? ref controllers.Left : ref controllers.Right;
        ref var other = ref settings.LeftHanded ? ref controllers.Right : ref controllers.Left;
        var washerIsRight = !settings.LeftHanded;
        var player = rig.IsPlayer && rig.HasPose && hand.Tracked;

        // With Physical Washer only a hand without the washer takes it.
        var near = player && state.Mode == UiMode.Gameplay && !Held && !(PhysicalWasher.Active && PhysicalWasher.Holding) && AtEar(rig, settings, hand);
        input.WasherGripClaimed = near || Held;

        if (awayUntilRelease && !input.WasherGrip.Down)
            awayUntilRelease = false;
        if (near && input.WasherGrip.Pressed && !awayUntilRelease)
        {
            Held = true;
            heldSince = Time.unscaledTime;
            haptics.Pulse(washerIsRight, 0.5f, 0.05f);
            log.Msg("clipboard: out");
            // The list is borrowed and shown by the board itself; the game's
            // own task-list toggle (which also changes its input and screen
            // state) is left alone.
        }

        if (Held && (!input.WasherGrip.Down || !player))
        {
            Held = false;
            haptics.Pulse(washerIsRight, 0.25f, 0.03f);
            GiveBack();

            log.Msg("clipboard: put away");
        }

        if (Held && !Alive(widget) && Time.unscaledTime >= nextListSearch && Time.unscaledTime - heldSince < 2f)
        {
            nextListSearch = Time.unscaledTime + 0.15f;
            Borrow();
        }

        Place(rig, hand, settings);
        if (Held)
        {
            Fit();
            Scroll(other.Stick.y, Time.unscaledDeltaTime);
        }
    }

    private bool listOpened;
    private bool awayUntilRelease;

    // Put away by the mod (the furniture storage opened from it): taken again
    // only after the grip has been let go.
    internal void PutAway()
    {
        if (!Held)
            return;
        Held = false;
        awayUntilRelease = true;
        GiveBack();
        log.Msg("clipboard: put away (furniture storage)");
    }

    private static bool Alive(UnityEngine.Object? value) => value is not null && value != null;

    private void Toggle(GameState state)
    {
        try
        {
            state.Input?.InvokeToggleTaskList();
        }
        catch (Exception exception)
        {
            log.Msg($"clipboard: task list not toggled ({exception.GetType().Name})");
        }
    }

    // The first game has no task list widget to borrow: the list is written
    // onto the board from the game's own remaining tasks (the to-do list the
    // HUD keeps, RemainingTasksDisplayManager), refreshed while it is out.
    private RectTransform? widget;
    private float scroll;
    private GameObject? canvasObject;
    private RectTransform? viewport;
    private RectTransform? content;
    private Il2CppTMPro.TextMeshProUGUI? text;
    private const float PixelsPerMetre = 2000f;
    private const float ViewWidth = BoardWidth * 0.9f;
    private const float ViewHeight = BoardHeight * 0.76f;
    private float nextRefresh;
    private string shown = "";

    internal static Canvas? Canvas { get; private set; }
    internal static RectTransform? Window { get; private set; }

    private void Borrow()
    {
        EnsureCanvas();
        if (!Alive(canvasObject) || !Alive(content))
            return;
        if (!Alive(text))
        {
            var node = new GameObject("Tasks");
            node.layer = Props.UiLayer;
            var rect = node.AddComponent<RectTransform>();
            rect.SetParent(content, false);
            rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.sizeDelta = new Vector2(ViewWidth * PixelsPerMetre * 0.95f, ViewHeight * PixelsPerMetre * 4f);
            text = node.AddComponent<Il2CppTMPro.TextMeshProUGUI>();
            text.fontSize = 34f;
            text.color = new Color(0.12f, 0.1f, 0.08f, 1f);
            text.alignment = Il2CppTMPro.TextAlignmentOptions.TopLeft;
            text.raycastTarget = false;
            text.enableWordWrapping = true;
            widget = rect;
        }

        canvasObject!.SetActive(true);
        Open = true;
        scroll = 0f;
        nextRefresh = 0f;
        Refresh();
    }

    private void Refresh()
    {
        if (Time.unscaledTime < nextRefresh || !Alive(text))
            return;
        nextRefresh = Time.unscaledTime + 1f;
        var lines = new List<string>();
        try
        {
            var manager = UnityEngine.Object.FindObjectOfType<Il2CppPWS.UI.RemainingTasksDisplayManager>();
            var tasks = manager is null || manager == null ? null : manager.m_incompleteSubTasks;
            if (tasks is not null)
            {
                for (var index = 0; index < tasks.Count; index++)
                {
                    var task = tasks[index];
                    if (task is null)
                        continue;
                    string name;
                    try { name = task.LocalizedName; } catch { name = task.WashableComponentName; }
                    if (!string.IsNullOrEmpty(name))
                        lines.Add("\u2022 " + name);
                }
            }
        }
        catch (Exception exception)
        {
            lines.Add($"(task list not readable: {exception.GetType().Name})");
        }

        var value = lines.Count == 0 ? "No tasks left - or no job running." : string.Join("\n", lines);
        if (value != shown)
        {
            shown = value;
            text!.text = "<b>Tasks left</b>\n\n" + value;
        }
    }

    private void GiveBack()
    {
        Open = false;
        if (Alive(canvasObject))
            canvasObject!.SetActive(false);
    }

    private void Scroll(float stick, float deltaTime)
    {
        if (!Alive(content) || Mathf.Abs(stick) < 0.2f)
            return;
        scroll = Mathf.Max(0f, scroll - stick * deltaTime * 600f);
        content!.anchoredPosition = new Vector2(0f, scroll);
    }

    private void Fit() => Refresh();

    private void EnsureCanvas()
    {
        if (Alive(canvasObject))
            return;

        canvasObject = new GameObject("PowerWashVR Clipboard List");
        canvasObject.layer = Props.UiLayer;
        UnityEngine.Object.DontDestroyOnLoad(canvasObject);
        var canvas = canvasObject.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.WorldSpace;
        canvas.sortingOrder = 20;
        Canvas = canvas;
        // The board itself is part of the canvas, drawn first: the list is
        // always on top of it, whatever the game's UI shaders do with depth.
        var root = canvasObject.GetComponent<RectTransform>();
        root.sizeDelta = new Vector2(BoardWidth * PixelsPerMetre, BoardHeight * PixelsPerMetre);
        root.pivot = new Vector2(0.5f, 0.5f);
        var scale = 1f / PixelsPerMetre;
        root.localScale = new Vector3(scale, scale, scale);

        var plate = new GameObject("Board");
        plate.layer = Props.UiLayer;
        var plateRect = plate.AddComponent<RectTransform>();
        plateRect.SetParent(root, false);
        plateRect.anchorMin = Vector2.zero;
        plateRect.anchorMax = Vector2.one;
        plateRect.sizeDelta = Vector2.zero;
        var plateImage = plate.AddComponent<Image>();
        plateImage.color = new Color(0.55f, 0.38f, 0.22f, 1f);
        plateImage.raycastTarget = false;

        var clip = new GameObject("Clip");
        clip.layer = Props.UiLayer;
        var clipRect = clip.AddComponent<RectTransform>();
        clipRect.SetParent(root, false);
        clipRect.anchorMin = clipRect.anchorMax = new Vector2(0.5f, 1f);
        clipRect.pivot = new Vector2(0.5f, 1f);
        clipRect.sizeDelta = new Vector2(BoardWidth * 0.4f * PixelsPerMetre, 0.035f * PixelsPerMetre);
        var clipImage = clip.AddComponent<Image>();
        clipImage.color = new Color(0.75f, 0.76f, 0.8f, 1f);
        clipImage.raycastTarget = false;

        var view = new GameObject("Viewport");
        view.layer = Props.UiLayer;
        viewport = view.AddComponent<RectTransform>();
        viewport.SetParent(root, false);
        viewport.anchorMin = viewport.anchorMax = new Vector2(0.5f, 0.5f);
        viewport.pivot = new Vector2(0.5f, 0.5f);
        viewport.sizeDelta = new Vector2(ViewWidth * PixelsPerMetre, ViewHeight * PixelsPerMetre);
        viewport.anchoredPosition = new Vector2(0f, -0.01f * PixelsPerMetre);
        view.AddComponent<RectMask2D>();
        Window = viewport;

        var holder = new GameObject("Content");
        holder.layer = Props.UiLayer;
        content = holder.AddComponent<RectTransform>();
        content.SetParent(viewport, false);
        content.anchorMin = content.anchorMax = new Vector2(0.5f, 1f);
        content.pivot = new Vector2(0.5f, 1f);
        content.sizeDelta = Vector2.zero;
        canvasObject.SetActive(false);
    }

    private static string Path(Transform? node)
    {
        if (node is null || node == null)
            return "none";
        var path = node.name;
        var parent = node.parent;
        for (var depth = 0; parent is not null && parent != null && depth < 6; depth++)
        {
            path = parent.name + "/" + path;
            parent = parent.parent;
        }

        return path;
    }

    internal void Reapply(PlayerRig rig, Controllers controllers, Settings settings)
    {
        ref var hand = ref settings.LeftHanded ? ref controllers.Left : ref controllers.Right;
        Place(rig, hand, settings);
    }

    // Beside the washer hand's ear, or anywhere behind the head.
    private bool AtEar(PlayerRig rig, Settings settings, in HandInput hand)
    {
        var side = settings.LeftHanded ? -1f : 1f;
        var ear = rig.HeadPosition + body.Rotation * new Vector3(0.15f * side, -0.04f, -0.05f);
        if ((hand.GripPosition - ear).magnitude < EarReach)
            return true;

        var local = Quaternion.Inverse(body.Rotation) * (hand.GripPosition - rig.HeadPosition);
        return local.z < -0.12f && local.y > -0.35f && local.y < 0.2f && Mathf.Abs(local.x) < 0.3f;
    }

    // Held in the hand like a clipboard: upright, a little in front of the
    // grip, its face turned to the eyes.
    private void Place(PlayerRig rig, in HandInput hand, Settings settings)
    {
        if (!Held || !rig.HasPose || !hand.Tracked)
        {
            Props.SetActive(board, false);
            Props.SetActive(canvasObject, false);
            return;
        }

        EnsureBoard();
        var toWorld = rig.TrackingToWorldRotation;
        var grip = toWorld * hand.GripRotation;
        var gripPosition = rig.TrackingToWorldPosition + toWorld * hand.GripPosition;
        var head = rig.TrackingToWorldPosition + toWorld * rig.HeadPosition;

        var position = gripPosition + grip * new Vector3(0f, 0.06f, 0.1f) + Vector3.up * (BoardHeight * 0.35f);
        var away = position - head;
        away.y *= 0.5f;
        if (away.sqrMagnitude < 1e-4f)
            away = grip * Vector3.forward;
        var rotation = Quaternion.LookRotation(away.normalized, Vector3.up);

        BoardPosition = position;
        BoardRotation = rotation;
        // With the list on it, the board is drawn by the list's canvas (board
        // first, list over it); the solid board only stands in until then.
        var listShown = Alive(canvasObject) && Alive(widget);
        Props.SetActive(board, !listShown);
        boardTransform!.SetPositionAndRotation(position + rotation * new Vector3(0f, 0f, 0.008f), rotation);
        if (Alive(canvasObject))
        {
            Props.SetActive(canvasObject, listShown);
            var camera = rig.Camera;
            if (Canvas is not null && camera is not null && Canvas.worldCamera != camera)
                Canvas.worldCamera = camera;
            canvasObject!.transform.SetPositionAndRotation(position, rotation);
        }
    }

    private void EnsureBoard()
    {
        if (board is not null && board != null)
            return;

        board = new GameObject("PowerWashVR Clipboard");
        UnityEngine.Object.DontDestroyOnLoad(board);
        boardTransform = board.transform;
        var plate = Props.Primitive(PrimitiveType.Cube, "Board", boardTransform, Props.Lit(new Color(0.55f, 0.38f, 0.22f, 1f)));
        plate.transform.localScale = new Vector3(BoardWidth, BoardHeight, 0.008f);
        var clip = Props.Primitive(PrimitiveType.Cube, "Clip", boardTransform, Props.Lit(new Color(0.75f, 0.76f, 0.8f, 1f)));
        clip.transform.localScale = new Vector3(BoardWidth * 0.4f, 0.035f, 0.02f);
        clip.transform.localPosition = new Vector3(0f, BoardHeight * 0.5f - 0.01f, -0.006f);
        board.SetActive(false);
    }


}
