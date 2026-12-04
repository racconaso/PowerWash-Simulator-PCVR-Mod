using Il2CppPWS;
using MelonLoader;
using UnityEngine;

namespace PowerWashVR.Game;

// Picking things up aims from the free hand, not the head.
//
// The first game's item interaction (ItemInteractionManager) finds what you
// look at with InteractableItemRaycastSelector, and the pick-up and move
// handlers carry the item in front of a "camera" transform. Each of them is
// given a transform the mod moves with the free hand (from the palm, along
// where the controller points) while VR runs, and the camera back after.
internal sealed class HandAim
{
    private readonly MelonLogger.Instance log;
    private GameObject? proxy;
    private IntPtr boundTo;
    private int missingLogs;
    private float nextMissingLog;
    private readonly List<(Il2CppSystem.Object Owner, string Field, Transform Original)> swapped = new();

    internal HandAim(MelonLogger.Instance log)
    {
        this.log = log;
    }

    private static ItemInteractionManager? cachedManager;
    private static IntPtr cachedFor;
    private static float nextManagerSearch;
    private static int managerMisses;
    private static string lastSearch = "";

    // The player's item interaction: under the character, or elsewhere on the
    // player object (matched by the player's own input).
    internal static ItemInteractionManager? Manager(PlayerCharacter? character)
    {
        if (character is null || character == null)
            return null;
        if (cachedFor == character.Pointer && cachedManager is not null && cachedManager != null)
            return cachedManager;
        if (cachedFor == character.Pointer && Time.unscaledTime < nextManagerSearch)
            return null;
        cachedFor = character.Pointer;
        // (Levels of this game have none: after a few looks, every 5 s.)
        nextManagerSearch = Time.unscaledTime + (managerMisses++ < 5 ? 1f : 5f);
        cachedManager = null;
        try
        {
            var manager = character.GetComponentInChildren<ItemInteractionManager>(true);
            if (manager is null || manager == null)
                manager = character.transform.root.GetComponentInChildren<ItemInteractionManager>(true);
            if (manager is null || manager == null)
            {
                // Matched by the player's input, else the one owned here, else
                // the nearest (inactive ones included: it may switch itself
                // on only while playing).
                var input = character.Input;
                var all = Resources.FindObjectsOfTypeAll<ItemInteractionManager>();
                ItemInteractionManager? nearest = null;
                var nearestDistance = float.MaxValue;
                var found = 0;
                for (var index = 0; all is not null && index < all.Length; index++)
                {
                    var candidate = all[index];
                    if (candidate is null || candidate == null || !candidate.gameObject.scene.IsValid())
                        continue;
                    found++;
                    var handler = candidate.m_inputHandler;
                    if (input is not null && input != null && handler is not null && handler != null && handler.Pointer == input.Pointer)
                    {
                        manager = candidate;
                        break;
                    }

                    try
                    {
                        var network = candidate.NetworkObject;
                        if (network is not null && network != null && network.IsOwner)
                        {
                            manager = candidate;
                            break;
                        }
                    }
                    catch
                    {
                        // Not networked.
                    }

                    var distance = (candidate.transform.position - character.transform.position).sqrMagnitude;
                    if (distance < nearestDistance)
                    {
                        nearestDistance = distance;
                        nearest = candidate;
                    }
                }

                if ((manager is null || manager == null) && nearest is not null && (found == 1 || nearestDistance < 25f))
                    manager = nearest;
                if (manager is null || manager == null)
                    lastSearch = $"{found} in the scene, none matched";
            }

            cachedManager = manager is null || manager == null ? null : manager;
        }
        catch
        {
            cachedManager = null;
        }

        return cachedManager;
    }

    // What this player carries (for other players to see it in their hand).
    internal static BaseMovableItem? HeldItem(PlayerCharacter character)
    {
        var manager = Manager(character);
        var current = manager?.m_currentItem;
        if (current is null)
            return null;
        var item = new Il2CppSystem.Object(current.Pointer).TryCast<BaseMovableItem>();
        return item is null || item == null ? null : item;
    }

    internal void Update(GameState state, bool vr)
    {
        if (!vr || !Patches.AimValid || state.Mode != UiMode.Gameplay)
        {
            if (!vr)
                Release();
            ClearDirect();
            if (Carrying)
                ReleaseCarried(log);
            return;
        }

        var character = state.Character;
        if (character is null)
            return;

        if (!PlayerRig.Alive(proxy))
        {
            proxy = new GameObject("PowerWashVR Hand Aim");
            UnityEngine.Object.DontDestroyOnLoad(proxy);
            boundTo = IntPtr.Zero;
        }

        proxy!.transform.SetPositionAndRotation(Patches.AimPosition, Patches.AimRotation);

        var manager = Manager(character);
        Census();
        // The game's own pick-up (its pick-up and move handlers on the
        // player) aims from the hand too, whether or not the level has an item
        // interaction manager. It carried things in front of the head: any
        // grip the mod's own carrying didn't take reached the game, which
        // picked up whatever the head looked at - in single player too.
        AimHandlers(character, proxy.transform);
        if (manager is null)
        {
            Direct(proxy.transform);
            Carry(proxy.transform);
        }
        else
        {
            ClearDirect();
        }

        if (manager is null)
        {
            if (missingLogs < 4 && Time.unscaledTime >= nextMissingLog)
            {
                missingLogs++;
                nextMissingLog = Time.unscaledTime + 10f;
                log.Msg($"pick up: the player's item interaction was not found yet ({lastSearch})");
            }

            return;
        }

        if (manager.Pointer == boundTo)
            return;

        Release();
        boundTo = manager.Pointer;
        var aim = proxy.transform;
        var count = 0;
        try
        {
            var selector = manager.m_itemSelector?.TryCast<InteractableItemRaycastSelector>();
            if (selector is not null && selector != null && selector.m_cameraTransform is { } camera && camera != null)
            {
                swapped.Add((selector, "selector", camera));
                selector.m_cameraTransform = aim;
                count++;
            }

            var owner = character.transform.root;
            foreach (var pick in owner.GetComponentsInChildren<PickableItemHandler>(true))
            {
                if (pick.m_cameraTransform is { } original && original != null)
                {
                    swapped.Add((pick, "pick", original));
                    pick.m_cameraTransform = aim;
                    count++;
                }
            }

            foreach (var move in owner.GetComponentsInChildren<MovableItemHandler>(true))
            {
                if (move.m_cameraTransform is { } original && original != null)
                {
                    swapped.Add((move, "move", original));
                    move.m_cameraTransform = aim;
                    count++;
                }
            }

            string selectorType;
            try
            {
                selectorType = manager.m_itemSelector is { } any && any != null ? any.GetIl2CppType().Name : "none";
            }
            catch
            {
                selectorType = "?";
            }

            log.Msg($"pick up: aimed from the free hand ({count} part(s) of the game's item interaction, selector {selectorType})");
        }
        catch (Exception exception)
        {
            log.Warning($"pick up: hand aim not set ({exception.GetType().Name}: {exception.Message})");
        }
    }

    private float nextHandlerScan;
    private int handlerLogs;

    // Every pick-up/move handler under the player aims from the hand (looked
    // for again every 2 s: they can come with the level). Put back by Release.
    private void AimHandlers(PlayerCharacter character, Transform aim)
    {
        if (Time.unscaledTime < nextHandlerScan)
            return;
        nextHandlerScan = Time.unscaledTime + 2f;
        try
        {
            var owner = character.transform.root;
            var count = 0;
            foreach (var pick in owner.GetComponentsInChildren<PickableItemHandler>(true))
            {
                if (pick is null || pick == null || pick.m_cameraTransform is not { } original || original == null
                    || original.Pointer == aim.Pointer)
                    continue;
                swapped.Add((pick, "pick", original));
                pick.m_cameraTransform = aim;
                count++;
            }

            foreach (var move in owner.GetComponentsInChildren<MovableItemHandler>(true))
            {
                if (move is null || move == null || move.m_cameraTransform is not { } original || original == null
                    || original.Pointer == aim.Pointer)
                    continue;
                swapped.Add((move, "move", original));
                move.m_cameraTransform = aim;
                count++;
            }

            if (count > 0 && handlerLogs++ < 4)
                log.Msg($"pick up: the game's own pick-up aims from the free hand now ({count} handler(s))");
        }
        catch (Exception exception)
        {
            if (handlerLogs++ < 4)
                log.Warning($"pick up: the game's pick-up not aimed from the hand ({exception.GetType().Name}: {exception.Message})");
        }
    }

    // What the game's own move handler is carrying, if anything.
    internal static bool GameCarrying(PlayerCharacter? character)
    {
        try
        {
            if (character is null || character == null)
                return false;
            foreach (var move in character.transform.root.GetComponentsInChildren<MovableItemHandler>(true))
            {
                if (move is not null && move != null && move.m_movedItem is not null)
                    return true;
            }
        }
        catch
        {
        }

        return false;
    }

    // ---- Levels without the game's item interaction ----
    // The game's interactables (doors, wheels, switches) are found with the
    // hand's own ray and used with the free grip.
    internal static InteractableItem? DirectTarget { get; private set; }
    private static IntPtr lookedAt;
    private int directLogs;

    private void Direct(Transform aim)
    {
        InteractableItem? best = null;
        try
        {
            var hits = Physics.RaycastAll(aim.position, aim.forward, 3.5f, ~0, QueryTriggerInteraction.Collide);
            var bestDistance = float.MaxValue;
            for (var index = 0; hits is not null && index < hits.Length; index++)
            {
                var hit = hits[index];
                var collider = hit.collider;
                if (collider is null || collider == null || hit.distance >= bestDistance)
                    continue;
                var item = collider.GetComponentInParent<InteractableItem>();
                if (item is null || item == null || !item.enabled)
                    continue;
                bool can;
                try
                {
                    can = item.CanInteract();
                }
                catch
                {
                    can = true;
                }

                if (!can)
                    continue;
                best = item;
                bestDistance = hit.distance;
            }
        }
        catch
        {
            best = null;
        }

        var pointer = best is null ? IntPtr.Zero : best.Pointer;
        if (pointer != lookedAt)
        {
            Look(DirectTarget, false);
            Look(best, true);
            lookedAt = pointer;
            if (best is not null && directLogs++ < 10)
                log.Msg($"pick up: pointing at \"{best.name}\" ({best.GetIl2CppType().Name})");
        }

        DirectTarget = best;
    }

    private static void Look(InteractableItem? item, bool state)
    {
        try
        {
            if (item is not null && item != null)
                item.LookingAtItem(state);
        }
        catch
        {
            // Highlight only.
        }
    }

    private static void ClearDirect()
    {
        if (DirectTarget is null)
            return;
        Look(DirectTarget, false);
        DirectTarget = null;
        lookedAt = IntPtr.Zero;
    }

    // ---- Carrying the level's movable items by hand ----
    // Without the game's item interaction, a movable item (BaseMovableItem)
    // the free hand touches or points at is held in that hand while the grip
    // is held, and let go (thrown, if it has a body) on release.
    private readonly List<BaseMovableItem> movables = new();
    private readonly List<(BaseMovableItem Item, Collider Collider, bool Concave)> movableColliders = new();
    private float nextMovableScan;
    private IntPtr censusFor;
    internal static BaseMovableItem? MovableTarget { get; private set; }
    private static BaseMovableItem? carried;
    private static Rigidbody? carriedBody;
    private static bool carriedWasKinematic;
    private static Vector3 lastAim, aimVelocity;
    private static bool lastAimKnown;

    private void Census()
    {
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
        if (censusFor == (IntPtr)scene)
            return;
        censusFor = (IntPtr)scene;
        try
        {
            log.Msg($"pick up: this level has {Compat.FindAll<InteractableItem>().Length} interactable(s), "
                + $"{Compat.FindAll<BaseMovableItem>().Length} movable item(s), "
                + $"{Compat.FindAll<ItemInteractionManager>().Length} item interaction manager(s)");
        }
        catch
        {
            // Diagnostics only.
        }
    }

    private void Carry(Transform aim)
    {
        CheckReleased(log);
        var now = Time.unscaledTime;
        var position = aim.position;
        if (lastAimKnown && Time.unscaledDeltaTime > 1e-4f)
            aimVelocity = Vector3.Lerp(aimVelocity, (position - lastAim) / Time.unscaledDeltaTime, 0.5f);
        lastAim = position;
        lastAimKnown = true;

        RestoreCollisions();
        if (carried is not null)
        {
            if (carried == null)
            {
                carried = null;
                return;
            }

            if (gameLadder is not null && gameLadder != null && carried.Pointer == gameLadder.Pointer)
            {
                // The game carries it; where it would go is found by the
                // game's own placement, aimed from the hand (user,
                // 2026-11-30: "it should be tied to the hand").
                try
                {
                    carried.MoveItem(aim);
                }
                catch (Exception exception)
                {
                    if (ladderLogs++ < 10)
                        log.Warning($"pick up: the game's ladder placement from the hand failed ({exception.GetType().Name}: {exception.Message})");
                }

                CheckLadder(log);
                MovableTarget = null;
                return;
            }

            if (gamePlaced && !gamePlaceFailed)
            {
                try
                {
                    carried.MoveItem(aim);
                }
                catch (Exception exception)
                {
                    // Carried along the floor instead.
                    gamePlaceFailed = true;
                    log.Warning($"pick up: the game's placement for \"{carried.name}\" failed ({exception.GetType().Name}: {exception.Message}); carried by hand instead");
                }
            }
            else
            {
                MoveCarried(position, aim.rotation);
                // Checked a few times a second, not every frame.
                if (Time.unscaledTime >= nextPlacementCheck)
                {
                    nextPlacementCheck = Time.unscaledTime + 0.1f;
                    var allowed = PlacementAllowed(carried, out var why);
                    if (allowed == tinted)
                    {
                        Tint(carried, !allowed);
                        tinted = !allowed;
                    }

                    if (allowed != lastAllowed && checkLogs++ < 10)
                        MelonLogger.Msg($"[PowerWash_VR] pick up: \"{carried.name}\" {(allowed ? "can be put down here" : $"can't be put down here ({why})")}");
                    lastAllowed = allowed;
                }
            }

            MovableTarget = null;
            return;
        }

        if (now >= nextMovableScan)
        {
            nextMovableScan = now + 3f;
            movables.Clear();
            movableColliders.Clear();
            try
            {
                movables.AddRange(Compat.FindAll<BaseMovableItem>());
                // Their solid parts, gathered with the scan rather than every
                // frame (that was a fresh list per item per frame).
                foreach (var item in movables)
                {
                    if (item is null || item == null)
                        continue;
                    foreach (var collider in item.GetComponentsInChildren<Collider>(false))
                    {
                        // Solid parts only: its trigger volume is far bigger than it.
                        if (collider is null || collider == null || collider.isTrigger)
                            continue;
                        // (A non-convex mesh collider has no closest point: Unity
                        // hands back the point itself, which made everything "touched".)
                        var mesh = collider.TryCast<MeshCollider>();
                        movableColliders.Add((item, collider, mesh is not null && !mesh.convex));
                    }
                }
            }
            catch
            {
                // Next scan.
            }
        }

        if (DirectTarget is not null || movables.Count == 0)
        {
            MovableTarget = null;
            return;
        }

        // Touching it, else pointing at it.
        BaseMovableItem? best = null;
        var bestDistance = 0.15f;
        foreach (var (item, collider, concave) in movableColliders)
        {
            try
            {
                if (item is null || item == null || collider is null || collider == null
                    || !collider.enabled || !collider.gameObject.activeInHierarchy)
                    continue;
                var closest = concave ? collider.bounds.ClosestPoint(position) : collider.ClosestPoint(position);
                var distance = (closest - position).magnitude;
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = item;
                }
            }
            catch
            {
                // Gone since the scan.
            }
        }

        if (best is null)
        {
            try
            {
                // Pointed at, close by, and the first solid thing the ray meets
                // (never through a wall).
                if (Physics.Raycast(position, aim.forward, out var hit, 15f, ~0, QueryTriggerInteraction.Ignore)
                    && hit.collider is { } collider && collider != null)
                {
                    var item = collider.GetComponentInParent<BaseMovableItem>();
                    if (item is not null && item != null)
                        best = item;
                }
            }
            catch
            {
                best = null;
            }
        }

        MovableTarget = best;
    }

    // Carried along the floor, the way the second game's mod moves things:
    // the item keeps its distance and side from the hand and turns with the
    // hand's heading, and stays standing on whatever is below it. It does not
    // collide with you while you move it (no being pushed around).
    private static Vector3 carryFlatOffset;
    private static float carryYawOffset;
    private static Quaternion carryTilt = Quaternion.identity;
    private static float carryBottom;
    private static readonly List<(Collider A, Collider B)> ignoredPairs = new();
    private static readonly List<(Collider A, Collider B, float At)> restorePairs = new();

    private static float Heading(Quaternion rotation)
    {
        var forward = rotation * Vector3.forward;
        forward.y = 0f;
        return forward.sqrMagnitude < 1e-6f ? 0f : Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;
    }

    private static void Grab(BaseMovableItem item, MelonLogger.Instance log)
    {
        var ladder = item.TryCast<Ladder>();
        if (ladder is not null && ladder != null)
        {
            GrabLadder(ladder, log);
            return;
        }

        var handPosition = Patches.AimValid ? Patches.AimPosition : item.transform.position;
        var handRotation = Patches.AimValid ? Patches.AimRotation : Quaternion.identity;
        var itemTransform = item.transform;
        var offset = itemTransform.position - handPosition;
        offset.y = 0f;
        carryFlatOffset = Quaternion.Euler(0f, -Heading(handRotation), 0f) * offset;
        var itemYaw = itemTransform.eulerAngles.y;
        carryYawOffset = itemYaw - Heading(handRotation);
        carryTilt = Quaternion.Inverse(Quaternion.Euler(0f, itemYaw, 0f)) * itemTransform.rotation;

        var bottom = itemTransform.position.y;
        foreach (var renderer in item.GetComponentsInChildren<Renderer>(false))
        {
            if (renderer is not null && renderer != null)
                bottom = Mathf.Min(bottom, renderer.bounds.min.y);
        }

        carryBottom = itemTransform.position.y - bottom;
        carried = item;
        // Things that go in set spots (a ladder against a wall): the game's
        // own placement does the snapping, driven from the hand each frame
        // (its MoveItem, with the hand's aim in place of the camera). This
        // game's levels have no pick-up handler on the player to do it.
        bool slots;
        try { slots = item.Mode == MoveMode.PlacementSlots || item.TryCast<Ladder>() is not null; } catch { slots = false; }
        gamePlaced = slots;
        gamePlaceFailed = false;
        if (slots)
        {
            try
            {
                item.SetCarried();
            }
            catch (Exception exception)
            {
                log.Warning($"pick up: \"{item.name}\" not set to carried ({exception.GetType().Name}: {exception.Message})");
            }

            log.Msg($"pick up: \"{item.name}\" goes in set spots; placed by the game, aimed from the hand");
        }
        carriedBody = item.GetComponentInChildren<Rigidbody>();
        if (carriedBody is not null && carriedBody != null)
        {
            carriedWasKinematic = carriedBody.isKinematic;
            carriedBody.isKinematic = true;
        }

        // No collisions with the player while it is moved.
        ignoredPairs.Clear();
        try
        {
            var player = PhysicalWasher.PlayerRoot;
            if (player is not null && player != null)
            {
                var mine = item.GetComponentsInChildren<Collider>(true);
                var theirs = player.GetComponentsInChildren<Collider>(true);
                foreach (var a in mine)
                {
                    foreach (var b in theirs)
                    {
                        if (a is null || a == null || b is null || b == null)
                            continue;
                        Physics.IgnoreCollision(a, b, true);
                        ignoredPairs.Add((a, b));
                    }
                }
            }
        }
        catch
        {
            // Collides then.
        }

        // In multiplayer the host owns every movable: moved only here, a
        // client's move was undone and nothing could be placed (it worked
        // for the host only). The game's own carry request is sent, as its
        // own pick-up does; the host then hands the item over and the game
        // keeps everyone's copy where this player puts it.
        carriedRequested = RequestCarry(item, MoveState.Carried, log);
        ownershipCheckAt = carriedRequested ? Time.unscaledTime + 1f : -1f;

        log.Msg($"pick up: moving \"{item.name}\" along the floor");
    }

    private static bool carriedRequested;

    // ---- Ladders: the game's own ladder system ----
    // A ladder is carried and placed by the game itself, as in the flat game:
    // the ladder's own state message picks it up, the game's own placement
    // (aimed from the hand) shows where it would go, and its own PlaceLadder
    // and Placed message put it in that spot. The mod's own carrying of ladders, and the fixes
    // around it, were dropped (user, 2026-11-30: "you should be using the
    // game's own system for placing ladders"; only ladders may follow the face).
    private static Ladder? gameLadder;
    private static float ladderCheckAt = -1f;
    private static bool ladderDropped;
    private static int ladderLogs, ladderRefuseLogs, dropLogs;

    private static void LadderMessage(Ladder ladder, MoveState state, MelonLogger.Instance log)
    {
        try
        {
            var manager = Il2CppMLAPI.NetworkManager.Singleton;
            var id = manager is not null && manager != null ? manager.LocalClientId : 0UL;
            ladder.ChangeStateServerRPC(id, state);
        }
        catch (Exception exception)
        {
            log.Warning($"pick up: \"{ladder.name}\" {state} message not sent ({exception.GetType().Name}: {exception.Message})");
        }
    }

    private static void GrabLadder(Ladder ladder, MelonLogger.Instance log)
    {
        carried = ladder;
        gameLadder = ladder;
        gamePlaced = false;
        gamePlaceFailed = false;
        carriedBody = null;
        carriedRequested = false;
        ownershipCheckAt = -1f;
        ignoredPairs.Clear();
        tinted = false;
        LadderMessage(ladder, MoveState.Carried, log);
        ladderDropped = false;
        ladderCheckAt = Time.unscaledTime + 1f;
        log.Msg($"pick up: \"{ladder.name}\" picked up with the game's own ladder carrying, aimed from the hand (state {ladder.State})");
    }

    // Evidence a second after picking up or putting down: what the game made of it.
    private static void CheckLadder(MelonLogger.Instance log)
    {
        var ladder = gameLadder;
        if (ladder is null || ladder == null || ladderCheckAt < 0f || Time.unscaledTime < ladderCheckAt)
            return;
        ladderCheckAt = -1f;
        try
        {
            if (dropLogs++ < 10)
                log.Msg($"pick up: \"{ladder.name}\" a second after being picked up: state {ladder.State}, owner {ladder.IsOwner}, valid spot {ladder.ValidPlacement}");
        }
        catch
        {
        }
    }

    private static Ladder? droppedLadder;
    private static float droppedCheckAt = -1f;
    private static bool droppedValid;

    private static bool ReleaseLadder(Ladder ladder, MelonLogger.Instance log, bool force)
    {
        bool valid;
        try { valid = ladder.ValidPlacement; } catch { valid = false; }
        // As in the game: put down only where it shows a spot.
        if (!force && !valid)
        {
            if (ladderRefuseLogs++ < 6)
                log.Msg($"pick up: \"{ladder.name}\" has no spot here; still carried");
            return false;
        }

        carried = null;
        gameLadder = null;
        tinted = false;
        // The game's own placing: into the spot it shows (PlaceLadder), or
        // back where it came from when forced without one; then its own
        // Placed message ends the carry for everyone. (Its HandleDrop, tried
        // first, put the ladder back where it came from: "placing seemed
        // impossible".)
        string how;
        try
        {
            if (valid)
                ladder.PlaceLadder();
            else
                ladder.CancelPlacement();
            how = valid ? "placed in the spot it showed" : "no spot; put back where it came from";
        }
        catch (Exception exception)
        {
            how = $"not placed ({exception.GetType().Name}: {exception.Message})";
        }

        LadderMessage(ladder, MoveState.Placed, log);

        droppedLadder = ladder;
        droppedValid = valid;
        droppedCheckAt = Time.unscaledTime + 1f;
        log.Msg($"pick up: \"{ladder.name}\" put down: {how} (state {ladder.State})");
        return true;
    }

    // A second after the drop: still carried means the game's drop didn't
    // place it; then it is placed directly with the game's own calls.
    private static void CheckDropped(MelonLogger.Instance log)
    {
        var ladder = droppedLadder;
        if (ladder is null || droppedCheckAt < 0f || Time.unscaledTime < droppedCheckAt)
            return;
        droppedCheckAt = -1f;
        droppedLadder = null;
        try
        {
            if (ladder == null || (gameLadder is not null && gameLadder != null && gameLadder.Pointer == ladder.Pointer))
                return;
            var state = ladder.State;
            if (state == MoveState.Carried)
            {
                if (droppedValid)
                    ladder.PlaceLadder();
                else
                    ladder.CancelPlacement();
                LadderMessage(ladder, MoveState.Placed, log);
            }

            if (dropLogs++ < 10)
                log.Msg($"pick up: \"{ladder.name}\" a second after being put down: state {state}{(state == MoveState.Carried ? "; placed directly with the game's own calls" : "")}");
        }
        catch
        {
        }
    }
    private static bool tinted;
    private static int refuseLogs, checkLogs;
    private static float nextPlacementCheck;
    private static bool lastAllowed = true;

    // The game's own placement checks for a carried item: obstructed (its
    // trigger touching something it mustn't), or intersecting (a pickable
    // overlapping something). Evidence of what each says is logged when the
    // answer changes.
    private static bool PlacementAllowed(BaseMovableItem item, out string why)
    {
        why = "";
        try
        {
            var obstructed = item.IsObstructed();
            var pickable = item.TryCast<PickableItem>();
            var intersecting = pickable is not null && pickable != null && pickable.IsIntersecting();
            if (obstructed)
                why = "obstructed";
            if (intersecting)
                why = why.Length > 0 ? why + ", intersecting" : "intersecting";
            return !obstructed && !intersecting;
        }
        catch
        {
            // The game's checks unavailable: allowed, as before.
            return true;
        }
    }

    // Red while it can't be put down, as the game shows it. The game's own
    // SetColors applies the tint directly (ChangeColors, used first, showed
    // nothing: it goes through the game's own carrying or its network
    // message). SetBaseColors first records the item's own colours, so the
    // tint comes off cleanly.
    private static IntPtr baseColoursFor;
    private static int tintLogs;

    private static void Tint(BaseMovableItem item, bool red)
    {
        try
        {
            var pickable = item.TryCast<PickableItem>();
            if (pickable is null || pickable == null)
                return;
            if (baseColoursFor != item.Pointer)
            {
                baseColoursFor = item.Pointer;
                try { pickable.SetBaseColors(); } catch { }
            }

            pickable.SetColors(red);

            // Evidence: what the item's first renderer looks like now.
            if (red && tintLogs++ < 3)
            {
                var renderers = pickable.m_meshRenderers;
                var first = renderers is not null && renderers.Count > 0 ? renderers[0] : null;
                var material = first is null || first == null ? null : first.material;
                var colour = material is null || material == null ? "?"
                    : material.HasProperty("_BaseColor") ? material.GetColor("_BaseColor").ToString()
                    : material.HasProperty("_Color") ? material.GetColor("_Color").ToString() : "no colour property";
                var emission = material is not null && material != null && material.HasProperty("_EmissionColor") ? material.GetColor("_EmissionColor").ToString() : "-";
                MelonLogger.Msg($"[PowerWash_VR] pick up: \"{item.name}\" tinted red (colour {colour}, emission {emission}, {renderers?.Count ?? 0} renderer(s))");
            }
        }
        catch (Exception exception)
        {
            if (tintLogs++ < 3)
                MelonLogger.Warning($"[PowerWash_VR] pick up: \"{item.name}\" not tinted ({exception.GetType().Name}: {exception.Message})");
        }
    }
    private static bool gamePlaced, gamePlaceFailed;
    private static BaseMovableItem? released;
    private static float releaseCheckAt = -1f;

    // An item let go but still marked carried (the host's late answer to the
    // carry request), which the game would move in front of the head: placed
    // again at once, every frame for a few seconds after letting go. (Done
    // here rather than by patching the game's carrying, which crashed.)
    private static float releaseWatchUntil;
    private static int replacedLogs;

    private static void CheckReleased(MelonLogger.Instance log)
    {
        CheckDropped(log);
        if (released is null || releaseCheckAt < 0f)
            return;
        var item = released;
        try
        {
            if (item == null || Time.unscaledTime > releaseWatchUntil || carried is not null && carried.Pointer == item.Pointer)
            {
                released = null;
                releaseCheckAt = -1f;
                return;
            }

            if (item.State == MoveState.Carried)
            {
                item.SetPlaced();
                RequestCarry(item, MoveState.Placed, log);
                if (replacedLogs++ < 6)
                    log.Msg($"pick up: \"{item.name}\" was still marked carried after being let go; placed again");
            }
        }
        catch
        {
            released = null;
            releaseCheckAt = -1f;
        }
    }
    private static float ownershipCheckAt = -1f;

    // The game's carry messages: Carried when picked up, Placed when put down.
    private static bool RequestCarry(BaseMovableItem item, MoveState state, MelonLogger.Instance log)
    {
        try
        {
            var manager = Il2CppMLAPI.NetworkManager.Singleton;
            // Clients only: the host owns the items already, and moving them
            // there always worked (the game's own carry mode would fight it).
            if (manager is null || manager == null || manager.IsServer || !manager.IsConnectedClient)
                return false;
            var id = manager.LocalClientId;
            if (state == MoveState.Carried)
                item.RequestCarryServerRPC(id, state);
            else
                item.UpdateMoveStateServerRPC(state, id);
            return true;
        }
        catch (Exception exception)
        {
            log.Warning($"pick up: the game's carry message ({state}) not sent ({exception.GetType().Name}: {exception.Message})");
            return false;
        }
    }

    private static void MoveCarried(Vector3 handPosition, Quaternion handRotation)
    {
        var item = carried!;
        // Evidence: whether the host handed the item over (a client's moves
        // only reach everyone once it owns the item).
        if (ownershipCheckAt > 0f && Time.unscaledTime >= ownershipCheckAt)
        {
            ownershipCheckAt = -1f;
            try
            {
                MelonLogger.Msg($"[PowerWash_VR] pick up: \"{item.name}\" {(item.IsOwner ? "is now this player's to move" : "still belongs to another player (the host did not hand it over)")}, state {item.State}");
            }
            catch
            {
            }
        }

        var heading = Heading(handRotation);
        var target = handPosition + Quaternion.Euler(0f, heading, 0f) * carryFlatOffset;
        var y = item.transform.position.y;
        try
        {
            var hits = Physics.RaycastAll(target + Vector3.up * 1.2f, Vector3.down, 4f, ~0, QueryTriggerInteraction.Ignore);
            var best = float.MaxValue;
            var player = PhysicalWasher.PlayerRoot;
            for (var index = 0; hits is not null && index < hits.Length; index++)
            {
                var hit = hits[index];
                var collider = hit.collider;
                if (collider is null || collider == null || collider.transform.IsChildOf(item.transform)
                    || (player is not null && player != null && collider.transform.IsChildOf(player)))
                    continue;
                if (hit.distance < best)
                {
                    best = hit.distance;
                    y = hit.point.y + carryBottom;
                }
            }
        }
        catch
        {
            // Keeps its height.
        }

        target.y = y;
        item.transform.SetPositionAndRotation(target, Quaternion.Euler(0f, heading + carryYawOffset, 0f) * carryTilt);
    }

    // The free grip let go: it stays where it was put.
    // Let go of what the hand carries. With force false (the grip pressed to
    // put it down) it stays in the hand where the game wouldn't let it be
    // placed - obstructed, intersecting something - as the game's own
    // placing refuses; false is returned then. Forced (leaving play, a
    // menu) it is always let go.
    internal static bool ReleaseCarried(MelonLogger.Instance log, bool force = true)
    {
        var item = carried;
        if (item is null || item == null)
        {
            carried = null;
            gameLadder = null;
            return true;
        }

        if (gameLadder is not null && gameLadder != null && item.Pointer == gameLadder.Pointer)
            return ReleaseLadder(gameLadder, log, force);

        if (!force && !gamePlaced && !PlacementAllowed(item, out var why))
        {
            if (refuseLogs++ < 6)
                log.Msg($"pick up: \"{item.name}\" can't be put down here ({why}); still in the hand");
            return false;
        }

        Tint(item, false);
        tinted = false;
        carried = null;
        if (gamePlaced && !gamePlaceFailed)
        {
            gamePlaced = false;
            try
            {
                var valid = item.ValidPlacement;
                var ladder = item.TryCast<Ladder>();
                if (ladder is not null && valid)
                    ladder.PlaceLadder();
                else if (valid)
                    item.SetPlaced();
                else if (ladder is not null)
                    ladder.CancelPlacement();
                else
                    item.SetPlaced();

                // A carried ladder isn't drawn where it stands (a preview is):
                // it only shows again once its state is Placed, which the
                // game sets with its own state message after placing. Without
                // it the ladder stayed "Carried" and looked despawned.
                if (ladder is not null)
                {
                    try
                    {
                        var manager = Il2CppMLAPI.NetworkManager.Singleton;
                        var id = manager is not null && manager != null ? manager.LocalClientId : 0UL;
                        ladder.ChangeStateServerRPC(id, MoveState.Placed);
                    }
                    catch (Exception exception)
                    {
                        log.Warning($"pick up: \"{item.name}\" state message not sent ({exception.GetType().Name}: {exception.Message})");
                    }

                    if (item.State == MoveState.Carried)
                        item.SetPlaced();
                }

                log.Msg($"pick up: \"{item.name}\" {(valid ? "placed in its spot" : "had no valid spot there; put back")} (state {item.State})");
            }
            catch (Exception exception)
            {
                log.Warning($"pick up: \"{item.name}\" not placed ({exception.GetType().Name}: {exception.Message})");
            }

            // Watched for a few seconds like a client's release: placed again
            // if the game still has it carried (single player too).
            released = item;
            releaseCheckAt = Time.unscaledTime;
            releaseWatchUntil = Time.unscaledTime + 4f;

            // (The rest as for anything let go: its body and collisions back.)
        }

        gamePlaced = false;
        if (carriedBody is not null && carriedBody != null)
        {
            carriedBody.isKinematic = carriedWasKinematic;
            carriedBody.velocity = Vector3.zero;
            carriedBody.angularVelocity = Vector3.zero;
        }

        carriedBody = null;
        if (carriedRequested)
        {
            RequestCarry(item, MoveState.Placed, log);
            // Looked at again shortly: the host's answer to the carry request
            // can come after the item was let go and mark it carried again.
            released = item;
            releaseCheckAt = Time.unscaledTime;
            releaseWatchUntil = Time.unscaledTime + 4f;
        }

        carriedRequested = false;
        ownershipCheckAt = -1f;
        // Collisions with you come back a moment later (once you have stepped
        // away, it does not shove you).
        var at = Time.unscaledTime + 1.5f;
        foreach (var (a, b) in ignoredPairs)
            restorePairs.Add((a, b, at));
        ignoredPairs.Clear();
        log.Msg($"pick up: put \"{item.name}\" down");
        return true;
    }

    private static void RestoreCollisions()
    {
        var now = Time.unscaledTime;
        for (var index = restorePairs.Count - 1; index >= 0; index--)
        {
            var (a, b, at) = restorePairs[index];
            if (now < at)
                continue;
            try
            {
                if (a is not null && a != null && b is not null && b != null)
                    Physics.IgnoreCollision(a, b, false);
            }
            catch
            {
            }

            restorePairs.RemoveAt(index);
        }
    }

    // The turn stick (or the Frame's D-pad) turns a carried item in steps.
    internal static void RotateCarried(float degrees) => carryYawOffset += degrees;

    internal static bool Carrying => carried is not null && carried != null;

    // The free grip on a pointed-at interactable: used (as the game's own
    // interact button would).
    internal static bool TryActivateDirect(MelonLogger.Instance log)
    {
        var movable = MovableTarget;
        if ((DirectTarget is null || DirectTarget == null) && movable is not null && movable != null)
        {
            Grab(movable, log);
            return true;
        }

        var item = DirectTarget;
        if (item is null || item == null)
            return false;
        try
        {
            item.ClientInteractWithItemServerRPC();
        }
        catch
        {
            try
            {
                item.Activate();
            }
            catch (Exception exception)
            {
                log.Msg($"pick up: \"{item.name}\" could not be used ({exception.GetType().Name})");
                return false;
            }
        }

        log.Msg($"pick up: used \"{item.name}\"");
        return true;
    }

    private void Release()
    {
        nextHandlerScan = 0f;
        foreach (var (owner, field, original) in swapped)
        {
            try
            {
                switch (field)
                {
                    case "selector":
                        owner.Cast<InteractableItemRaycastSelector>().m_cameraTransform = original;
                        break;
                    case "pick":
                        owner.Cast<PickableItemHandler>().m_cameraTransform = original;
                        break;
                    case "move":
                        owner.Cast<MovableItemHandler>().m_cameraTransform = original;
                        break;
                }
            }
            catch
            {
                // Gone with its scene.
            }
        }

        swapped.Clear();
        boundTo = IntPtr.Zero;
    }
}
