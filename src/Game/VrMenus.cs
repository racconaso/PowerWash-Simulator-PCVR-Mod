using System.Linq;
using Il2CppInterop.Runtime;
using Il2CppPWS;
using Il2CppTMPro;
using MelonLoader;
using UnityEngine;
using UnityEngine.UI;

namespace PowerWashVR.Game;

// The game's options screen, made the VR options screen while VR runs:
//
//  - VR GRAPHICS (the Graphics tab): the game's graphics rows, which are VR's
//    own values in VR (VrSettings), minus the window-only rows.
//  - VR CONTROLS (the Controls / input remapping tab): the mod's control rows,
//    the same as in the second game's VR mod.
//  - VR SETTINGS (the General tab): the mod's other rows on top, the game's
//    rows that mean nothing in a headset hidden.
//
// The rows are copies of the game's own rows (a toggle, a slider and a
// dropdown from the General tab), with their events replaced: the mod reads
// them every frame and writes the mod's settings.
internal sealed class VrMenus
{
    private enum RowKind { Toggle, Dropdown, Slider }

    private sealed class ModRow
    {
        internal string Label = "";
        internal RowKind Kind;
        internal Func<Settings, bool>? On;
        internal Action<Settings>? Flip;
        internal string[] Options = Array.Empty<string>();
        internal Func<Settings, int>? GetIndex;
        internal Action<Settings, int>? SetIndex;
        internal float Min, Max;
        internal Func<Settings, float>? GetValue;
        internal Action<Settings, float>? SetValue;
        internal Func<float, string> Format = value => value.ToString("0");
        internal GameObject? Row;
        internal Toggle? Toggle;
        internal TMP_Dropdown? Dropdown;
        internal Slider? Slider;
        internal TMP_Text? ValueText;
        internal bool Shown;
        internal bool LastOn;
        internal int LastIndex = -1;
        internal float LastValue = float.NaN;
        internal bool Alive => Row is not null && Row != null;
    }

    private static readonly float[] SnapAngles = { 15f, 22.5f, 30f, 45f, 60f, 90f };

    private static int Nearest(float[] values, float value)
    {
        var best = 0;
        for (var index = 1; index < values.Length; index++)
        {
            if (Mathf.Abs(values[index] - value) < Mathf.Abs(values[best] - value))
                best = index;
        }

        return best;
    }

    private readonly ModRow[] controlRows =
    {
        new() { Label = "Left Handed", Kind = RowKind.Toggle, On = s => s.LeftHandedSetting, Flip = s => s.SetLeftHanded(!s.LeftHandedSetting) },
        new() { Label = "Physical Washer", Kind = RowKind.Toggle, On = s => s.PhysicalWasher, Flip = s => s.SetPhysicalWasher(!s.PhysicalWasher) },
        new() { Label = "Physical Attachments", Kind = RowKind.Toggle, On = s => s.PhysicalAttachments, Flip = s => s.SetPhysicalAttachments(!s.PhysicalAttachments) },
        new() { Label = "Physical Belt", Kind = RowKind.Toggle, On = s => s.BeltStrap, Flip = s => s.SetBeltStrap(!s.BeltStrap) },
        new() { Label = "Swap Hand Buttons", Kind = RowKind.Toggle, On = s => s.SwapHandButtons, Flip = s => s.SetSwapHandButtons(!s.SwapHandButtons) },
        new()
        {
            Label = "Control Preset", Kind = RowKind.Dropdown, Options = new[] { "Default", "Less Buttons", "R Stick Scan" },
            GetIndex = s => s.ControlPreset, SetIndex = (s, index) => s.SetControlPreset(index),
        },
        new()
        {
            Label = "Turn Mode", Kind = RowKind.Dropdown, Options = new[] { "Smooth", "Snap", "Off" },
            GetIndex = s => s.TurnOff ? 2 : s.SnapTurn ? 1 : 0, SetIndex = (s, index) => s.SetTurnMode(index),
        },
        new()
        {
            Label = "Smooth Turn Sensitivity", Kind = RowKind.Slider, Min = 30f, Max = 360f,
            GetValue = s => s.SmoothTurnSpeed, SetValue = (s, value) => s.SetSmoothTurnSpeed(value), Format = value => $"{value:0}°/s",
        },
        new()
        {
            Label = "Snap Turn Sensitivity", Kind = RowKind.Dropdown, Options = SnapAngles.Select(angle => $"{angle:0.#}°").ToArray(),
            GetIndex = s => Nearest(SnapAngles, s.SnapAngle), SetIndex = (s, index) => s.SetSnapAngle(SnapAngles[index]),
        },
    };

    private readonly ModRow[] settingRows =
    {
        new() { Label = "Nozzle Names", Kind = RowKind.Toggle, On = s => s.NozzleNames, Flip = s => s.SetNozzleNames(!s.NozzleNames) },
        new() { Label = "Disable Tutorials", Kind = RowKind.Toggle, On = s => s.DisableTutorials, Flip = s => s.SetDisableTutorials(!s.DisableTutorials) },
        new() { Label = "Hide Interaction Hints", Kind = RowKind.Toggle, On = s => s.HideInteractionHints, Flip = s => s.SetHideInteractionHints(!s.HideInteractionHints) },
        new()
        {
            Label = "Belt Height", Kind = RowKind.Dropdown, Options = new[] { "Default", "High", "Higher" },
            GetIndex = s => s.BeltHeight, SetIndex = (s, index) => s.SetBeltHeight(index),
        },
        new()
        {
            Label = "Rumble Fade Out", Kind = RowKind.Dropdown, Options = new[] { "2 Seconds", "5 Seconds", "1 Minute", "Off" },
            GetIndex = s => s.RumbleFadeOut, SetIndex = (s, index) => s.SetRumbleFadeOut(index),
        },
        new() { Label = "Sprint to Stand", Kind = RowKind.Toggle, On = s => s.SprintToStand, Flip = s => s.SetSprintToStand(!s.SprintToStand) },
        new() { Label = "Auto Detect SteamVR", Kind = RowKind.Toggle, On = s => s.AutoDetectSteamVR, Flip = s => s.SetAutoDetectSteamVR(!s.AutoDetectSteamVR) },
        new() { Label = "Mod Auto-Updates", Kind = RowKind.Toggle, On = s => s.ModAutoUpdates, Flip = s => s.SetModAutoUpdates(!s.ModAutoUpdates) },
        new() { Label = "Spectator Camera", Kind = RowKind.Toggle, On = s => s.SmoothCamera, Flip = s => s.SetSmoothCamera(!s.SmoothCamera) },
        new()
        {
            Label = "Spectator Camera FOV", Kind = RowKind.Slider, Min = 50f, Max = 120f,
            GetValue = s => s.SmoothCameraFov, SetValue = (s, value) => s.SetSmoothCameraFov(value), Format = value => $"{value:0}°",
        },
    };

    private readonly MelonLogger.Instance log;
    private OptionsScreen? screen;
    private float nextSearch;
    private GameObject? controlsPanel;
    private readonly HashSet<string> logged = new();
    private readonly List<(GameObject Node, bool Was)> hidden = new();

    internal VrMenus(MelonLogger.Instance log)
    {
        this.log = log;
    }

    private void Once(string message)
    {
        if (logged.Add(message))
            log.Msg(message);
    }

    // Every frame while VR runs.
    internal void Update(Settings settings, bool vr)
    {
        if (!vr)
        {
            Restore();
            return;
        }

        if (!PlayerRig.Alive(screen) || !screen!.gameObject.activeInHierarchy)
        {
            if (Time.unscaledTime < nextSearch)
                return;
            nextSearch = Time.unscaledTime + 0.5f;
            screen = UnityEngine.Object.FindObjectOfType<OptionsScreen>();
            if (!PlayerRig.Alive(screen) || !screen!.gameObject.activeInHierarchy)
                return;
        }

        try
        {
            Build(settings);
            Poll(settings, controlRows);
            Poll(settings, settingRows);
        }
        catch (Exception exception)
        {
            Once($"settings: VR pages not built ({exception.GetType().Name}: {exception.Message})");
        }
    }

    private void Build(Settings settings)
    {
        var general = screen!.GetComponentInChildren<TabPageGeneral>(true);
        var graphics = screen.GetComponentInChildren<TabPageGraphics>(true);
        var controls = screen.m_inputRemapperPage;

        foreach (var button in screen.GetComponentsInChildren<Il2CppFuturLab.TabButton>(true))
        {
            var page = button.m_page;
            if (page is null || page == null)
                continue;
            if (graphics is not null && page.Pointer == graphics.Pointer)
                Label(button, "VR GRAPHICS");
            else if (controls is not null && controls != null && page.Pointer == controls.Pointer)
                Label(button, "VR CONTROLS");
            else if (general is not null && page.Pointer == general.Pointer)
                Label(button, "VR SETTINGS");
        }

        if (general is null)
            return;

        // VR GRAPHICS: the window's own rows mean nothing in the headset.
        if (graphics is not null)
        {
            Hide(RowOf(graphics.m_screenResolutionsDropdown));
            Hide(RowOf(graphics.m_screenModeDropdown));
            Hide(RowOf(graphics.m_displayScreenDropdown));
            Hide(RowOf(graphics.m_maxFramerateDropdown));
            Hide(RowOf(graphics.m_vsyncDropdown));
            // HDR is always off in VR (VrSettings).
            Hide(RowOf(graphics.m_hdrDropdown));
        }

        // VR SETTINGS: mouse, camera and gyro rows are for flat play.
        Hide(RowOf(general.m_mouseSensitivitySlider));
        Hide(RowOf(general.m_invertMouseYAxisToggle));
        Hide(RowOf(general.m_lockCursorToScreen));
        Hide(RowOf(general.m_runInBackgroundToggle));
        Hide(RowOf(general.m_cameraFieldOfView));
        Hide(RowOf(general.m_fixedCameraMode));
        Hide(RowOf(general.m_gyroEnabled));
        Hide(RowOf(general.m_gyroMode));
        Hide(RowOf(general.m_gyroDeadZone));
        Hide(RowOf(general.m_gyroSmoothingFactor));
        Hide(RowOf(general.m_gyroStabilizationLevel));
        Hide(RowOf(general.m_gyroSensitivity));
        Hide(RowOf(general.m_handednessDropdown));
        Hide(RowOf(general.m_locomotionDropdown));
        Hide(RowOf(general.m_hudOptionsDropdown));
        Hide(RowOf(general.m_recalibrateHeightButton));
        // Gamepad rows (sticks, sensitivity, the DualSense's triggers and
        // speaker) mean nothing for motion controllers; vibration stays, it
        // scales the controllers' haptics.
        Hide(RowOf(general.m_hdrDropdown));
        // Stance and crosshair: the mod crouches with your head, and you aim
        // with the washer.
        Hide(RowOf(general.m_changeStanceMode));
        Hide(RowOf(general.m_showCrosshairMode));
        Hide(RowOf(general.m_showCrosshairDirtLayerInformation));
        Hide(RowOf(general.m_controllerSensitivitySlider));
        Hide(RowOf(general.m_controllerUiSensitivitySlider));
        Hide(RowOf(general.m_invertControllerRightYAxisToggle));
        Hide(RowOf(general.m_invertControllerLeftYAxisToggle));
        Hide(RowOf(general.m_enableAdaptiveTriggers));
        Hide(RowOf(general.m_enableControllerSpeaker));
        Hide(RowOf(general.m_controllerSpeakerVolumeSlider));

        var toggleTemplate = RowOf(general.m_invertMouseYAxisToggle) ?? RowOf(general.m_enableVibration);
        var sliderTemplate = RowOf(general.m_controllerVibrationStrengthSlider) ?? RowOf(general.m_mouseSensitivitySlider);
        var dropdownTemplate = RowOf(general.m_changeStanceMode) ?? RowOf(general.m_showCrosshairMode);
        if (toggleTemplate is null || sliderTemplate is null || dropdownTemplate is null)
        {
            Once("settings: VR rows not added (no row of the General tab to copy)");
            return;
        }

        var generalList = RowOf(general.m_enableVibration)?.parent ?? toggleTemplate.parent;
        Place(settingRows, generalList, 0, toggleTemplate, sliderTemplate, dropdownTemplate);
        HideHeaders(generalList);
        HideHeaderTexts(general.transform);

        if (controls is not null && controls != null)
        {
            var list = ControlsList(controls, generalList);
            if (list is not null)
                Place(controlRows, list, 0, toggleTemplate, sliderTemplate, dropdownTemplate);
        }
    }

    // The controls tab's own content (key rebinding) is switched off and a
    // plain vertical list takes the page.
    private Transform? ControlsList(Il2CppFuturLab.TabPage page, Transform template)
    {
        if (PlayerRig.Alive(controlsPanel))
            return controlsPanel!.transform;

        var root = page.transform;
        for (var index = 0; index < root.childCount; index++)
            Hide(root.GetChild(index));

        controlsPanel = new GameObject("PowerWashVR Controls");
        controlsPanel.layer = template.gameObject.layer;
        var rect = controlsPanel.AddComponent<RectTransform>();
        rect.SetParent(root, false);
        var source = template.TryCast<RectTransform>();
        if (source is not null)
        {
            rect.anchorMin = source.anchorMin;
            rect.anchorMax = source.anchorMax;
            rect.pivot = source.pivot;
            rect.anchoredPosition = source.anchoredPosition;
            rect.sizeDelta = source.sizeDelta;
        }
        else
        {
            rect.anchorMin = new Vector2(0f, 0f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.sizeDelta = Vector2.zero;
        }

        var layout = controlsPanel.AddComponent<VerticalLayoutGroup>();
        var original = template.GetComponent<VerticalLayoutGroup>();
        layout.spacing = original is not null && original != null ? original.spacing : 8f;
        layout.childControlWidth = true;
        layout.childControlHeight = false;
        layout.childForceExpandWidth = true;
        layout.childForceExpandHeight = false;
        layout.childAlignment = TextAnchor.UpperCenter;
        Once("settings: VR CONTROLS page built");
        return rect;
    }

    private void Place(ModRow[] rows, Transform container, int start, Transform toggle, Transform slider, Transform dropdown)
    {
        var wanted = start;
        foreach (var row in rows)
        {
            if (!row.Alive)
                Make(row, container, row.Kind switch { RowKind.Slider => slider, RowKind.Dropdown => dropdown, _ => toggle });
            if (!row.Alive)
                continue;
            var node = row.Row!.transform;
            if (node.parent is null || node.parent.Pointer != container.Pointer)
                node.SetParent(container, false);
            if (node.GetSiblingIndex() != wanted)
                node.SetSiblingIndex(wanted);
            if (!row.Row.activeSelf)
                row.Row.SetActive(true);
            wanted++;
        }
    }

    private void Make(ModRow row, Transform container, Transform template)
    {
        var copy = UnityEngine.Object.Instantiate(template.gameObject, container, false);
        copy.name = "PowerWashVR " + row.Label;
        NoLocalize(copy);

        // Labels: the first text that is not part of the control.
        row.Toggle = copy.GetComponentInChildren<Toggle>(true);
        row.Slider = copy.GetComponentInChildren<Slider>(true);
        row.Dropdown = copy.GetComponentInChildren<TMP_Dropdown>(true);
        Transform? control = row.Kind switch
        {
            RowKind.Toggle => row.Toggle?.transform,
            RowKind.Slider => row.Slider?.transform,
            _ => row.Dropdown?.transform,
        };
        if (control is null)
        {
            UnityEngine.Object.Destroy(copy);
            Once($"settings: no control in the row copied for \"{row.Label}\"");
            return;
        }

        // In this game a toggle row's Toggle can sit on the row itself, with
        // the label under it: then the label is the first text that is not
        // part of the toggle's box (its graphics).
        var texts = copy.GetComponentsInChildren<TMP_Text>(true);
        var parts = new List<Transform>();
        if (row.Kind == RowKind.Toggle && row.Toggle is not null)
        {
            if (row.Toggle.graphic is not null && row.Toggle.graphic != null)
                parts.Add(row.Toggle.graphic.transform.parent ?? row.Toggle.graphic.transform);
            if (row.Toggle.targetGraphic is not null && row.Toggle.targetGraphic != null && row.Toggle.targetGraphic.transform != copy.transform)
                parts.Add(row.Toggle.targetGraphic.transform);
        }
        else if (row.Kind == RowKind.Dropdown && row.Dropdown is not null)
        {
            if (row.Dropdown.captionText is not null && row.Dropdown.captionText != null)
                parts.Add(row.Dropdown.captionText.transform);
            if (row.Dropdown.template is not null && row.Dropdown.template != null)
                parts.Add(row.Dropdown.template);
        }

        bool InControl(TMP_Text text)
        {
            if (control == copy.transform || copy.transform.IsChildOf(control))
            {
                foreach (var part in parts)
                {
                    if (part is not null && part != null && text.transform.IsChildOf(part))
                        return true;
                }

                return false;
            }

            return text.transform.IsChildOf(control) && !(row.Kind == RowKind.Toggle && parts.Count > 0 && !parts.Any(part => text.transform.IsChildOf(part)));
        }

        TMP_Text? label = null;
        for (var index = 0; index < texts.Length; index++)
        {
            var text = texts[index];
            if (InControl(text))
                continue;
            if (label is null)
                label = text;
            else if (row.Kind == RowKind.Slider && row.ValueText is null)
                row.ValueText = text;
        }

        if (label is not null)
            label.text = row.Label;
        else
            Once($"settings: no label found in the row copied for \"{row.Label}\"");

        switch (row.Kind)
        {
            case RowKind.Toggle:
                row.Toggle!.onValueChanged = new Toggle.ToggleEvent();
                break;
            case RowKind.Slider:
                row.Slider!.onValueChanged = new Slider.SliderEvent();
                row.Slider.minValue = row.Min;
                row.Slider.maxValue = row.Max;
                row.Slider.wholeNumbers = true;
                break;
            case RowKind.Dropdown:
                row.Dropdown!.onValueChanged = new TMP_Dropdown.DropdownEvent();
                row.Dropdown.ClearOptions();
                var options = new Il2CppSystem.Collections.Generic.List<string>();
                foreach (var option in row.Options)
                    options.Add(option);
                row.Dropdown.AddOptions(options);
                break;
        }

        row.Row = copy;
        row.LastIndex = -1;
        row.LastValue = float.NaN;
        row.Shown = false;
    }

    // The controls answer to the pointer; the mod's settings follow them, and
    // a value changed elsewhere shows in them.
    private static void Poll(Settings settings, ModRow[] rows)
    {
        foreach (var row in rows)
        {
            if (!row.Alive)
                continue;
            switch (row.Kind)
            {
                case RowKind.Toggle:
                {
                    var want = row.On!(settings);
                    var shown = row.Toggle!.isOn;
                    if (row.Shown && shown != row.LastOn)
                    {
                        if (shown != want)
                            row.Flip!(settings);
                        row.LastOn = shown;
                    }
                    else if (shown != want || !row.Shown)
                    {
                        row.Toggle.SetIsOnWithoutNotify(want);
                        row.LastOn = want;
                    }
                    break;
                }
                case RowKind.Dropdown:
                {
                    var want = row.GetIndex!(settings);
                    var shown = row.Dropdown!.value;
                    if (row.Shown && shown != row.LastIndex)
                    {
                        if (shown >= 0 && shown < row.Options.Length && shown != want)
                            row.SetIndex!(settings, shown);
                        row.LastIndex = shown;
                    }
                    else if (shown != want || !row.Shown)
                    {
                        row.Dropdown.SetValueWithoutNotify(want);
                        row.LastIndex = want;
                    }
                    break;
                }
                case RowKind.Slider:
                {
                    var want = row.GetValue!(settings);
                    var shown = row.Slider!.value;
                    if (row.Shown && Mathf.Abs(shown - row.LastValue) > 0.01f)
                    {
                        row.SetValue!(settings, shown);
                        row.LastValue = shown;
                    }
                    else if (!row.Shown || Mathf.Abs(shown - want) > 0.5f)
                    {
                        row.Slider.SetValueWithoutNotify(want);
                        row.LastValue = want;
                    }
                    if (row.ValueText is not null && row.ValueText != null)
                        row.ValueText.text = row.Format(row.Slider.value);
                    break;
                }
            }

            row.Shown = true;
        }
    }

    // Section headers (a row with text and no control): the flat-only ones
    // (mouse, camera, gamepad, gyro) go, and any whose rows are all hidden.
    private static readonly string[] FlatHeaders = { "mouse", "camera", "controller", "gamepad", "gyro" };

    private void HideHeaders(Transform list)
    {
        Transform? header = null;
        var anyShown = false;
        void Close()
        {
            if (header is not null && !anyShown)
                Hide(header);
        }

        for (var index = 0; index < list.childCount; index++)
        {
            var child = list.GetChild(index);
            if (child is null || child == null || child.name.StartsWith("PowerWashVR", StringComparison.Ordinal))
                continue;
            var isHeader = child.GetComponentInChildren<Selectable>(true) is null
                && child.GetComponentInChildren<TMP_Text>(true) is not null;
            if (isHeader)
            {
                Close();
                header = child;
                anyShown = false;
                var text = child.GetComponentInChildren<TMP_Text>(true)?.text ?? "";
                if (FlatHeaders.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase)))
                {
                    Hide(child);
                    header = null;
                }

                continue;
            }

            if (child.gameObject.activeSelf)
                anyShown = true;
        }

        Close();
    }

    // Header texts anywhere on the page (sections can be groups holding their
    // own header): a short text outside any control naming a flat-only
    // section is hidden with whatever holds only it.
    private static readonly HashSet<string> HeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Mouse", "Camera", "Controller", "Controllers", "Gamepad", "Gyro", "Gyro Controls", "Gyroscope",
        "Mouse & Keyboard", "Mouse and Keyboard", "Keyboard & Mouse", "Camera Settings", "Mouse Settings", "Controller Settings",
    };

    private void HideHeaderTexts(Transform page)
    {
        foreach (var text in page.GetComponentsInChildren<TMP_Text>(true))
        {
            if (text is null || text == null || !text.gameObject.activeInHierarchy)
                continue;
            if (text.GetComponentInParent<Selectable>() is not null)
                continue;
            var value = (text.text ?? "").Trim();
            if (!HeaderNames.Contains(value))
                continue;
            var node = text.transform;
            while (node.parent is { } parent && parent != null && parent.Pointer != page.Pointer
                   && parent.GetComponentInChildren<Selectable>(true) is null
                   && !parent.name.StartsWith("PowerWashVR", StringComparison.Ordinal))
                node = parent;
            if (node.name.StartsWith("PowerWashVR", StringComparison.Ordinal) || IsOurs(node))
                continue;
            Once($"settings: header \"{value}\" hidden");
            Hide(node);
        }
    }

    private static bool IsOurs(Transform node)
    {
        for (var at = node; at is not null && at != null; at = at.parent)
        {
            if (at.name.StartsWith("PowerWashVR", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    // The row a control sits in: the ancestor that is a child of a layout list.
    private static Transform? RowOf(Component? control)
    {
        if (control is null || control == null)
            return null;
        var at = control.transform;
        for (var depth = 0; at is not null && at != null && depth < 6; depth++)
        {
            var parent = at.parent;
            if (parent is null)
                break;
            if (parent.GetComponent<VerticalLayoutGroup>() is not null || parent.GetComponent<GridLayoutGroup>() is not null)
                return at;
            if (parent.GetComponent<Il2CppFuturLab.TabPage>() is not null)
                return at;
            at = parent;
        }

        return control.transform.parent ?? control.transform;
    }

    private void Hide(Transform? node)
    {
        if (node is null || node == null || node.name.StartsWith("PowerWashVR", StringComparison.Ordinal))
            return;
        if (!node.gameObject.activeSelf)
            return;
        hidden.Add((node.gameObject, true));
        node.gameObject.SetActive(false);
    }

    private static void Label(Il2CppFuturLab.TabButton button, string text)
    {
        var label = button.GetComponentInChildren<TMP_Text>(true);
        if (label is null || label == null || label.text == text)
            return;
        NoLocalize(button.gameObject);
        label.text = text;
    }

    // I2 Localization would put the game's text back.
    private static void NoLocalize(GameObject node)
    {
        foreach (var localize in node.GetComponentsInChildren<Il2CppI2.Loc.Localize>(true))
            localize.enabled = false;
    }

    // VR stopped: the game's rows come back; the mod's are removed.
    private void Restore()
    {
        if (hidden.Count == 0 && !PlayerRig.Alive(controlsPanel))
            return;
        foreach (var (node, was) in hidden)
        {
            if (node is not null && node != null)
                node.SetActive(was);
        }

        hidden.Clear();
        foreach (var row in controlRows.Concat(settingRows))
        {
            if (row.Alive)
                UnityEngine.Object.Destroy(row.Row);
            row.Row = null;
        }

        if (PlayerRig.Alive(controlsPanel))
            UnityEngine.Object.Destroy(controlsPanel);
        controlsPanel = null;
    }
}
