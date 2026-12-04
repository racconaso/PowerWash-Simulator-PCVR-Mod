using Il2CppPWS;
using Il2CppPWS.States;
using Il2CppInterop.Runtime;
using MelonLoader;
using UnityEngine;

namespace PowerWashVR.Game;

internal enum UiMode
{
    // Walking around with the washer: HUD on the wrist, no menu panel.
    Gameplay,

    // The game's equipment wheel, opened by the mod during gameplay.
    Radial,

    // Anything else: pause menu, shop, job selection, title screen, loading.
    Menu,
}

// What the game is doing, read from its own state machine
// (GameStateManager.StateMachine), and the handful of game objects the mod
// talks to.
//
// The current state is compared by pointer every frame and classified only
// when it changes, so this costs nothing while nothing happens.
internal sealed class GameState
{
    private readonly MelonLogger.Instance log;

    private IntPtr lastState = new(-1);
    private bool lastRadial;
    private readonly Dictionary<IntPtr, UiMode> classModes = new();

    private BaseInput? input;
    private IntPtr inputFor;
    private PlayerCharacter? character;
    private Il2CppPWS.UI.RadialMenu? radial;
    private float nextRadialSearch;

    internal UiMode Mode { get; private set; } = UiMode.Menu;
    internal string StateName { get; private set; } = "none";

    // The current game state object (for patches that act on it).
    internal static IntPtr StatePointer { get; private set; }
    internal PwsGameStateBase? Current { get; private set; }

    // PowerWash Simulator has no hub, furniture or settings screen state of
    // the second game's kind; these stay for the code shared with it.
    internal bool InHub => false;
    internal bool InFurnitureStorage => false;
    internal bool InPlacement => false;
    internal bool InSettings { get; private set; }
    internal bool OnLadder { get; private set; }

    internal PwsPlayerInput? Input => PlayerRig.Alive(input) ? PwsPlayerInput.Wrap(input) : null;
    internal PlayerCharacter? Character => PlayerRig.Alive(character) ? character : null;
    internal Il2CppPWS.UI.RadialMenu? Radial => PlayerRig.Alive(radial) ? radial : null;

    internal GameState(MelonLogger.Instance log)
    {
        this.log = log;
    }

    internal void Update(PlayerRig rig)
    {
        ResolvePlayer(rig);
        ResolveRadial();
        Classify(rig);
        UpdateLadder();
    }

    private void ResolveRadial()
    {
        if (PlayerRig.Alive(radial) || Time.unscaledTime < nextRadialSearch)
            return;
        nextRadialSearch = Time.unscaledTime + 1f;
        try
        {
            radial = UnityEngine.Object.FindObjectOfType<Il2CppPWS.UI.RadialMenu>();
        }
        catch
        {
            radial = null;
        }
    }

    private void ResolvePlayer(PlayerRig rig)
    {
        var controller = rig.Controller;
        if (controller is null)
        {
            input = null;
            character = null;
            inputFor = IntPtr.Zero;
            return;
        }

        if (controller.Pointer == inputFor && PlayerRig.Alive(input))
            return;

        inputFor = controller.Pointer;
        try
        {
            character = controller.m_character;
            input = PlayerRig.Alive(character) ? character!.Input : null;
            if (!PlayerRig.Alive(input))
            {
                var own = controller.m_playerInput;
                input = own is null || own == null ? null : own;
            }

            Transform? attach = null;
            try
            {
                var equipment = PlayerRig.Alive(character) ? character!.EquipmentManager : null;
                attach = equipment is null || equipment == null ? null : equipment.m_anchorPoint;
            }
            catch
            {
                attach = null;
            }

            rig.AttachPoint = PlayerRig.Alive(attach) ? attach : null;
            Patches.InputPointer = PlayerRig.Alive(input) ? input!.Pointer : IntPtr.Zero;
            log.Msg($"game: player input {(PlayerRig.Alive(input) ? "found" : "NOT found")}, "
                + $"character {(PlayerRig.Alive(character) ? "found" : "NOT found")}");
        }
        catch (Exception exception)
        {
            input = null;
            log.Warning($"game: player input not reachable ({exception.GetType().Name})");
        }
    }

    private void Classify(PlayerRig rig)
    {
        PwsGameStateBase? current = null;
        try
        {
            var manager = GameStateManager.HasInstance ? GameStateManager.Instance : null;
            var machine = manager is null || manager == null ? null : manager.StateMachine;
            current = machine?.Current;
        }
        catch
        {
            current = null;
        }

        var state = current is null ? IntPtr.Zero : current.Pointer;
        var radialOpen = false;
        try
        {
            var menu = Radial;
            radialOpen = menu is not null && menu.IsOn;
        }
        catch
        {
            radialOpen = false;
        }

        if (state == lastState && radialOpen == lastRadial)
            return;

        lastState = state;
        lastRadial = radialOpen;
        StatePointer = state;
        Current = current;
        var mode = UiMode.Menu;
        var name = "none";

        if (state != IntPtr.Zero)
        {
            var klass = IL2CPP.il2cpp_object_get_class(state);
            if (!classModes.TryGetValue(klass, out mode))
            {
                mode = UiMode.Menu;
                // The hologram list state is the Quest version's in-world menu;
                // it is a gameplay state, but the player is in a list.
                if (IsA(klass, Il2CppClassPointerStore<GameplayStateBase>.NativeClassPtr)
                    && !IsA(klass, Il2CppClassPointerStore<JobCompleteGameState>.NativeClassPtr))
                    mode = UiMode.Gameplay;
                classModes[klass] = mode;
            }

            name = ClassName(klass);
        }
        else if (rig.IsPlayer)
        {
            mode = UiMode.Gameplay;
        }

        if (mode == UiMode.Gameplay && radialOpen)
            mode = UiMode.Radial;

        if (mode != Mode || !string.Equals(name, StateName, StringComparison.Ordinal))
            log.Msg($"game: state {name} -> {mode}");

        Mode = mode;
        StateName = name;
        InSettings = name.Contains("Options", StringComparison.Ordinal);
    }

    // The ladder is not a state in this game: the character controller says so.
    internal void UpdateLadder()
    {
        try
        {
            var controller = Character?.CharacterController?.TryCast<PhysicalCharacterController>();
            OnLadder = controller is not null && controller.ClimbIsActive;
        }
        catch
        {
            OnLadder = false;
        }
    }

    private static bool IsA(IntPtr klass, IntPtr baseClass) =>
        baseClass != IntPtr.Zero && (klass == baseClass || IL2CPP.il2cpp_class_is_subclass_of(klass, baseClass, false));

    private static string ClassName(IntPtr klass)
    {
        try
        {
            return System.Runtime.InteropServices.Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(klass)) ?? "?";
        }
        catch
        {
            return "?";
        }
    }

    internal ConfigurationManager? Configuration
    {
        get
        {
            try
            {
                var player = Character;
                var config = player?.ConfigurationManager;
                return config is null || config == null ? null : config;
            }
            catch
            {
                return null;
            }
        }
    }
}
