using Il2CppPWS;
using UnityEngine;

namespace PowerWashVR.Game;

// The second game's player input object (PwsPlayerInput) had one method per
// action; the mod was written against it. PowerWash Simulator's BaseInput
// exposes the same actions as delegates and backing fields instead, so this
// wrapper gives the mod the calls it was written with.
internal sealed class PwsPlayerInput
{
    internal readonly BaseInput Game;

    internal PwsPlayerInput(BaseInput game)
    {
        Game = game;
    }

    internal IntPtr Pointer => Game.Pointer;

    internal static PwsPlayerInput? Wrap(BaseInput? game) =>
        game is null || game == null ? null : (cached is not null && cached.Game.Pointer == game.Pointer ? cached : cached = new PwsPlayerInput(game));

    private static PwsPlayerInput? cached;

    internal Vector2 MovementRaw
    {
        get => Game._MovementRaw_k__BackingField;
        set => Game._MovementRaw_k__BackingField = value;
    }

    internal bool Sprint
    {
        get => Game._Sprint_k__BackingField;
        set => Game._Sprint_k__BackingField = value;
    }

    internal bool _Fire_k__BackingField
    {
        get => Game._Fire_k__BackingField;
        set => Game._Fire_k__BackingField = value;
    }

    // Not used by this game's radial menu (Patches feeds the wheel).
    internal Vector2 RadialWheelNavigateRaw { get; set; }
    internal Vector2 RadialWheelNavigateAltRaw { get; set; }
    internal int m_amountOfRotationThroughWheel => 45;

    internal void HandleEquipmentHeld(EquipmentType type) => Game.m_openRadialMenu?.Invoke(type);

    internal void HandleEquipmentReleased(EquipmentType type) => Game.m_closeRadialMenu?.Invoke(type);

    // The scan for dirt (the game's "highlight dirt" button).
    internal void InvokeHighlightDirt()
    {
        if (WashManager.HasInstance)
            WashManager.Instance.TriggerDirtHighlight();
    }

    // The game jumps on the press; the release has nothing to do.
    internal void InvokeJump(bool pressed)
    {
        if (pressed)
            Game.Jump?.Invoke();
    }

    internal void InvokeItemInteraction(ItemInteraction interaction)
    {
        if (interaction == ItemInteraction.PickUp)
            Game.PickupItemPressed?.Invoke(PickUpInputAction.PickUp);
    }

    internal void InvokeCancelInteraction(ItemInteraction interaction)
    {
    }

    internal void ToggleGameMenu() => Game.m_pauseAction?.Invoke();

    internal void InvokeRotateNozzle() => Game.RotateNozzle?.Invoke();

    // The first game's wheels have no sub-menus to page through.
    internal void RadialNavigateSubMenu(int direction)
    {
    }

    // No task list toggle in this game: the job's tasks are always in the HUD.
    internal void InvokeToggleTaskList()
    {
    }

    internal void InvokeItemRotated(int degrees)
    {
    }
}

// The second game's interaction kinds, kept for the shared input code.
internal enum ItemInteraction
{
    PickUp,
    Use,
}
