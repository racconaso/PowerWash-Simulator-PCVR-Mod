using System.Linq;
using Il2CppPWS;
using MelonLoader;
using PowerWashVR.Input;
using UnityEngine;

namespace PowerWashVR.Game;

// The washer case, carried over the shoulder on the free-hand side.
//
// Reach up beside your ear with the free hand and squeeze the grip: the case
// comes off the shoulder into that hand (which fades out while it holds the
// case) and the game's washer wheel opens, aimed with that hand's stick. While
// you hold the case the washer is put away, so the washer hand is a free hand
// with finger tracking. The case carries two props:
//
//   right side   the short extension - take it with the washer hand and the
//                extension wheel opens in front of that hand
//   left side    the soap nozzle - take it and the nozzle wheel opens there
//
// A prop's wheel replaces the washer wheel while you hold the prop (there is
// only ever one wheel); letting go of it takes the highlighted item and brings
// the washer wheel back. Letting go of the case takes the highlighted washer.
// The case is only drawn while you hold it.
internal sealed class Backpack
{
    private const float ShoulderReach = 0.2f;
    private const float PropReach = 0.12f;
    internal const float CaseScale = 0.55f;

    private readonly MelonLogger.Instance log;
    private readonly BodyFrame body;
    private readonly NozzleModels models;
    private GameObject? root;
    private Transform? rootTransform;
    private GameObject? model;
    private IntPtr modelMesh;
    private float nextRefresh;
    private bool atShoulder;
    private bool held;
    private GameInput.Prop prop;

    private readonly PropSlot extension = new() { Kind = GameInput.Prop.Extension, Local = new Vector3(0.24f, 0f, 0f) };
    private readonly PropSlot soap = new() { Kind = GameInput.Prop.Soap, Local = new Vector3(-0.24f, 0f, 0f) };
    // Both slots, for the per-frame loops (no array made each frame).
    private PropSlot[]? bothSlots;
    private PropSlot[] BothSlots => bothSlots ??= new[] { extension, soap };

    private readonly List<(Renderer? Renderer, bool Third)> washerRenderers = new();
    private bool washerHidden;

    private sealed class PropSlot
    {
        internal GameInput.Prop Kind;
        internal Vector3 Local;
        internal BaseEquipmentData? Data;
        internal int ShownId = -1;
        internal bool HasModel;
        internal Transform? Holder;
        internal float GrowAt;
    }

    internal Backpack(MelonLogger.Instance log, BodyFrame body)
    {
        this.log = log;
        this.body = body;
        models = new NozzleModels(log, 1.5f);
    }

    // The free grip belongs to the case at the shoulder and while holding it.
    internal bool Holds(bool left) => inHand[left ? 0 : 1] is not null;

    internal bool Claims => atShoulder || held || (placed && nearPlaced) || inHand[freeIndex] is not null || gloveClaimsFree;

    // The glove in a hand (that hand shrinks away, as with anything held).
    internal bool GloveInLeft => gloveHeldBy == 1;
    internal bool GloveInRight => gloveHeldBy == 2;
    private bool gloveClaimsFree;
    internal bool Held => held;
    // The washer is put away (the case or the clipboard is out).
    internal bool WasherHidden => washerHidden;

    // The case in the hand (for the multiplayer body), and the renderer of the
    // character's backpack it is made from.
    // What the case carries (equipment ids, -1 none) and what of it is in the
    // hand: 0 nothing, 1 the extension, 2 the soap nozzle.
    // What the case shows (an item in a hand is not on it).
    // (A prop taken in the washer hand without Physical Attachments is sent
    // as an item in that hand instead.)
    internal int ExtensionId => extension.Data is null || HeldKind == 1 ? -1 : extension.Data.UniqueId;
    internal int SoapId => soap.Data is null || HeldKind == 2 ? -1 : soap.Data.UniqueId;
    internal int HeldKind => prop == GameInput.Prop.Extension ? 1 : prop == GameInput.Prop.Soap ? 2 : 0;
    internal Transform? HeldProp => HeldKind == 0 ? null : (HeldKind == 1 ? extension : soap).Holder;
    internal static readonly Vector3 ExtensionLocal = new(0.24f, 0f, 0f), SoapLocal = new(-0.24f, 0f, 0f);
    internal static readonly Quaternion PropLocalRotation = Quaternion.Euler(-90f, 0f, 0f);

    internal Transform? HeldCase => (held || placed) && rootTransform is not null && rootTransform != null && root is not null && root.activeSelf ? rootTransform : null;

    internal void Update(PlayerRig rig, GameState state, Controllers controllers, GameInput input,
        Haptics haptics, Hands hands, Settings settings)
    {
        current = this;
        lastRig = rig;
        GloveHousekeeping(state);
        SendSkinLater(state);
        // The case's parts and washers load as soon as a level is in.
        if (rig.IsPlayer)
            models.PreloadOwned(state);
        WasherGrace(rig);
        var playing = state.Mode is UiMode.Gameplay or UiMode.Radial;
        // The clipboard is out: the washer is put away and that hand is a hand.
        var active = settings.Backpack && playing && rig.IsPlayer && rig.HasPose && !Clipboard.Held;
        if (!active)
        {
            // The washer is put away while the task list hangs from the wrist
            // too, and that hand is a hand.
            var listOpen = Clipboard.Held && rig.IsPlayer;
            // Pausing (or anything that leaves play) ends the put-down mode.
            if (placed && !Clipboard.Held)
                Pick(input, hands, rig, false);
            Release(input, hands, rig, listOpen);
            hands.WasherFree = listOpen;
            // The hand holding the clipboard is not drawn (it would go
            // through the board).
            hands.WasherHidden = listOpen;
            atShoulder = false;
            Props.SetActive(root, false);
            return;
        }

        EnsureRoot();
        if (Time.unscaledTime >= nextRefresh)
        {
            nextRefresh = Time.unscaledTime + 2f;
            RefreshModel(state);
            RefreshProps(state, settings.PhysicalAttachments);
            ShowWasherOnCase(state);
        }

        ref var free = ref settings.LeftHanded ? ref controllers.Right : ref controllers.Left;
        ref var washer = ref settings.LeftHanded ? ref controllers.Left : ref controllers.Right;
        var freeIsRight = settings.LeftHanded;
        var toWorld = rig.TrackingToWorldRotation;

        var wasAtShoulder = atShoulder;
        var shoulder = Shoulder(rig, settings);
        // Also while the case is put down: reaching back takes it into the hand.
        atShoulder = !held && state.Mode == UiMode.Gameplay && free.Tracked
            && !PhysicalWasher.HandBusy[settings.LeftHanded ? 1 : 0]
            && (free.GripPosition - shoulder).magnitude < (wasAtShoulder ? ShoulderReach * 1.3f : ShoulderReach);
        if (atShoulder && !wasAtShoulder)
            haptics.Pulse(freeIsRight, 0.3f, 0.03f);

        nearPlaced = false;
        if (atShoulder && input.FreeGrip.Pressed)
        {
            if (placed)
                Pick(input, hands, rig, true);
            held = true;
            atShoulder = false;
            haptics.Pulse(freeIsRight, 0.6f, 0.05f);
        }
        else if (held && !input.FreeGrip.Down)
        {
            // Physical Attachments: let go away from the shoulder and the case
            // stays there, in the room (moving with your play space).
            var atBack = (free.GripPosition - shoulder).magnitude < ShoulderReach * 1.5f;
            if (settings.PhysicalAttachments && !atBack && free.Tracked)
            {
                Release(input, hands, rig);
                Put(rig);
                haptics.Pulse(freeIsRight, 0.4f, 0.04f);
            }
            else
            {
                Release(input, hands, rig);
                haptics.Pulse(freeIsRight, 0.25f, 0.03f);
            }
        }

        if (placed && !settings.PhysicalAttachments)
            Pick(input, hands, rig, false);

        Props.SetActive(root, held || placed);
        if (held || placed)
            Wobble();
        models.Tick();
        Grow();
        UpdateDiscards();
        if (held)
        {
            // With Physical Washer the washer stays out (and in its hand).
            // With Physical Attachments the washer stays in its hand too.
            // The washer stays in its hand while the case is out (it is
            // tapped against the case to change it); it is put away only while
            // that hand holds one of the case's props.
            if (!PhysicalWasher.Active && !settings.PhysicalAttachments && prop != GameInput.Prop.None)
                HideWasher(rig, true);
            else if (washerHidden)
                HideWasher(rig, false);
            Place(rig, settings, controllers);

            if (!settings.PhysicalAttachments)
            {
                // The washer hand takes a prop off the case.
                var hand = rig.TrackingToWorldPosition + toWorld * washer.GripPosition;
                if (prop == GameInput.Prop.None && input.WasherGrip.Pressed)
                {
                    foreach (var slot in BothSlots)
                    {
                        if (slot.Data is null || slot.Holder is null)
                            continue;
                        if ((slot.Holder.position - hand).magnitude < PropReach)
                        {
                            prop = slot.Kind;
                            haptics.Pulse(!freeIsRight, 0.5f, 0.04f);
                            break;
                        }
                    }
                }
                else if (prop != GameInput.Prop.None && !input.WasherGrip.Down)
                {
                    Return(prop);
                    prop = GameInput.Prop.None;
                    haptics.Pulse(!freeIsRight, 0.25f, 0.03f);
                }

                if (prop != GameInput.Prop.None)
                    HoldProp(rig, controllers, settings);
            }
        }
        else if (placed)
        {
            if (washerHidden)
                HideWasher(rig, false);
            PlacePut(rig);
        }
        else if (washerHidden)
        {
            // Back from the clipboard (or anything else that put the washer
            // away while the case was not out): the washer comes back.
            HideWasher(rig, false);
        }

        if (settings.PhysicalAttachments || inHand[0] is not null || inHand[1] is not null || discarded.Count > 0)
            Items(rig, state, input, haptics, settings, controllers, settings.PhysicalAttachments && (held || placed), held);

        var freeItem = inHand[freeIndex] is not null;
        var washerItem = inHand[1 - freeIndex] is not null;
        input.CaseHeld = held;
        // With Physical Attachments an item never opens a wheel.
        input.PropHeld = held && !settings.PhysicalAttachments ? prop : GameInput.Prop.None;
        // The washer sprays with the case out; only a prop in that hand stops it.
        input.WasherHandBusy = held && prop != GameInput.Prop.None && !settings.PhysicalAttachments;
        if (freeItem)
            input.FreeHandBusy = true;
        hands.FreeHidden = held || freeItem;
        hands.WasherFree = held && prop != GameInput.Prop.None && !PhysicalWasher.Active && !settings.PhysicalAttachments;

        if (held || placed)
            SwitchWasher(rig, state, controllers, input, haptics, settings);
        else
            input.WasherGripClaimed = false;
        hands.WasherHidden = (held && prop != GameInput.Prop.None && !settings.PhysicalAttachments) || washerItem;
    }

    // ---- Physical Attachments: the case put down in the room ----
    // It keeps its place in your play space, so walking with the stick takes
    // it along and walking in the room does not. The free hand takes the
    // extension or the soap nozzle off it and fits it to the washer (the blue
    // guide shows where); letting one go anywhere else drops it, and the next
    // one grows in its place a moment later - that is how you go through
    // them. Taking the case and putting it back over the shoulder (or
    // pausing) ends it.
    private bool placed;
    private bool nearPlaced;
    private Vector3 placedPosition;
    private Quaternion placedRotation = Quaternion.identity;
    private const float CaseReach = 0.175f;
    // The placed case's grab point sits a little above its middle.
    private const float CaseGripRaise = 0.06f;
    private const float AttachReach = 0.1f;

    // The two long extensions are taken from a little further away (25 %).
    private static float Reach(PropSlot slot)
    {
        var name = slot.Data?.name ?? "";
        var long_ = slot.Kind == GameInput.Prop.Extension
            && (name.Contains("Long", StringComparison.OrdinalIgnoreCase) || name.Contains("Extra", StringComparison.OrdinalIgnoreCase));
        return long_ ? PropReach * 1.25f : PropReach;
    }
    private const float GrowDelay = 0.12f, GrowTime = 0.25f;
    private const float DiscardLife = 1.5f;
    private GameObject? line;
    private Transform? lineTransform;
    internal Belt? Belt;

    internal bool Placed => placed;

    // The copied backpack's turn inside the case as this player sees it, sent
    // so other players draw their copy the same way round (each machine bakes
    // the bone's turn from however the body happened to be posed and facing
    // when it copied it, so their copies didn't agree).
    internal bool PackTurn(out Quaternion turn)
    {
        turn = Quaternion.identity;
        var holder = HeldCase;
        if (holder is null || bodyPackBone is null || bodyPackBone == null || bodyPack is null || bodyPack == null)
            return false;
        turn = Quaternion.Inverse(holder.rotation) * bodyPackBone.rotation;
        return true;
    }

    private void Put(PlayerRig rig)
    {
        if (rootTransform is null)
            return;
        var inverse = Quaternion.Inverse(rig.TrackingToWorldRotation);
        placedPosition = inverse * (rootTransform.position - rig.TrackingToWorldPosition);
        placedRotation = inverse * rootTransform.rotation;
        placed = true;
        if (putLogs++ < 10)
            log.Msg("backpack: put down");
    }

    private int putLogs;

    // Ends the put-down mode: back over the shoulder (or carried again).
    private void Pick(GameInput input, Hands? hands, PlayerRig rig, bool carry)
    {
        if (prop != GameInput.Prop.None)
            Return(prop);
        prop = GameInput.Prop.None;
        if (placed && !carry && !washerHidden)
            thirdGraceUntil = Time.unscaledTime + ThirdPersonGrace;
        placed = false;
        Props.SetActive(line, false);
        if (hands is not null)
            hands.FreeHidden = false;
        if (carry)
            held = true;
        if (putLogs++ < 10)
            log.Msg(carry ? "backpack: picked up" : "backpack: back on the shoulder");
    }

    private void PlacePut(PlayerRig rig)
    {
        if (rootTransform is null)
            return;
        var toWorld = rig.TrackingToWorldRotation;
        rootTransform.SetPositionAndRotation(rig.TrackingToWorldPosition + toWorld * placedPosition, toWorld * placedRotation);
    }

    // Physical Attachments: items off the case, one per hand, both hands at
    // once. An item is taken with a hand that is empty: not the hand
    // carrying the case, and the washer hand only while it holds no washer
    // (Physical Washer let go of it, or the washer is put away while the case
    // is carried). Once taken it stays in that hand - the case can go back on
    // the shoulder meanwhile - until it is fitted to the washer (the next one
    // in line appears on the case at once) or dropped / thrown (the next one
    // grows in a moment later). It does not go back onto the case.
    private sealed class HeldItem
    {
        internal Transform? Holder;
        internal BaseEquipmentData? Data;
        internal GameInput.Prop Kind;
    }

    private readonly HeldItem?[] inHand = new HeldItem?[2];
    private readonly Vector3[] lastHand = new Vector3[2];
    private readonly Vector3[] handVelocity = new Vector3[2];
    private readonly bool[] lastKnown = new bool[2];
    private readonly GameObject?[] guides = new GameObject?[2];
    private int freeIndex;

    private void Items(PlayerRig rig, GameState state, GameInput input, Haptics haptics, Settings settings,
        Controllers controllers, bool canTake, bool carrying)
    {
        var deltaTime = Time.unscaledDeltaTime;
        TrackHand(0, controllers.Left, deltaTime);
        TrackHand(1, controllers.Right, deltaTime);
        var toWorld = rig.TrackingToWorldRotation;
        freeIndex = settings.LeftHanded ? 1 : 0;

        for (var index = 0; index < 2; index++)
        {
            var left = index == 0;
            var isFree = index == freeIndex;
            var grip = isFree ? input.FreeGrip : input.WasherGrip;
            ref var hand = ref left ? ref controllers.Left : ref controllers.Right;
            var item = inHand[index];
            if (item is not null)
            {
                if (item.Holder is null || item.Holder == null)
                {
                    inHand[index] = null;
                    Guide(index, null, null);
                    continue;
                }

                HoldAt(rig, item.Holder, hand);
                // Fitted only to a washer you can see.
                var tip = washerHidden ? null : NozzleTip(rig);
                Guide(index, item.Holder.position, tip);
                if (tip.HasValue && WasherFixes.NearWasher(rig, item.Holder.position, tip.Value, AttachReach))
                {
                    Attach(state, item.Data, item.Kind, haptics);
                    UnityEngine.Object.Destroy(item.Holder.gameObject);
                    inHand[index] = null;
                    Guide(index, null, null);
                    continue;
                }

                if (!grip.Down)
                {
                    var velocity = toWorld * handVelocity[index];
                    if (velocity.sqrMagnitude > 15f * 15f)
                        velocity = velocity.normalized * 15f;
                    inHand[index] = null;
                    Discard(item.Holder, item.Data?.UniqueId ?? -1, velocity, item.Data, item.Kind);
                    Guide(index, null, null);
                    haptics.Pulse(!left, 0.25f, 0.03f);
                }

                continue;
            }

            Guide(index, null, null);
            if (!hand.Tracked)
                continue;
            if (carrying && isFree)
                continue;
            // The washer hand takes nothing while it holds the washer (with
            // Physical Washer it may once the washer is away).
            if (!isFree && !PhysicalWasher.Away)
                continue;

            var world = rig.TrackingToWorldPosition + toWorld * hand.GripPosition;
            // Catching something thrown (from the other hand, or in the air).
            if (discarded.Count > 0 && !PhysicalWasher.HandBusy[index] && TryCatch(index, world, grip.Pressed, grip.Down, haptics))
                continue;
            if (!canTake || rootTransform is null)
                continue;
            PropSlot? nearest = null;
            var best = float.MaxValue;
            foreach (var slot in BothSlots)
            {
                if (slot.Data is null || slot.Holder is null || slot.Holder.localScale.x < 0.5f)
                    continue;
                var distance = (slot.Holder.position - world).magnitude;
                if (distance < Reach(slot) && distance < best)
                {
                    best = distance;
                    nearest = slot;
                }
            }

            var nearCase = placed && isFree && (rootTransform.position + rootTransform.up * CaseGripRaise - world).magnitude < CaseReach;
            if (isFree && (nearest is not null || nearCase))
                nearPlaced = true;
            if (!grip.Pressed || PhysicalWasher.HandBusy[index])
                continue;
            if (nearest is not null)
            {
                // The item comes off as its own object; the next one in line
                // starts growing in its place straight away.
                var holder = nearest.Holder!;
                holder.SetParent(null, true);
                UnityEngine.Object.DontDestroyOnLoad(holder.gameObject);
                inHand[index] = new HeldItem { Holder = holder, Data = nearest.Data, Kind = nearest.Kind };
                nearest.Holder = null;
                Next(state, nearest);
                Show(nearest);
                nearest.GrowAt = Time.unscaledTime;
                if (nearest.Holder is not null)
                    nearest.Holder.localScale = Vector3.zero;
                haptics.Pulse(!left, 0.5f, 0.04f);
            }
            else if (nearCase)
            {
                Pick(input, null, rig, true);
                haptics.Pulse(!left, 0.6f, 0.05f);
            }
        }
    }


    // Items in the hands (for the multiplayer body): equipment id and object.
    internal void HeldItems(List<(int Id, Transform Item)> into)
    {
        into.Clear();
        foreach (var item in inHand)
        {
            if (item?.Holder is { } holder && holder != null && item.Data is not null)
                into.Add((item.Data.UniqueId, holder));
        }

        // Without Physical Attachments: the prop taken off the case.
        if (HeldKind != 0 && (HeldKind == 1 ? extension : soap) is { Data: { } data, Holder: { } propHolder }
            && propHolder != null && into.Count < 2)
            into.Add((data.UniqueId, propHolder));
    }

    private void TrackHand(int index, in HandInput hand, float deltaTime)
    {
        if (lastKnown[index] && deltaTime > 1e-4f)
            handVelocity[index] = Vector3.Lerp(handVelocity[index], (hand.GripPosition - lastHand[index]) / deltaTime, 0.5f);
        lastHand[index] = hand.GripPosition;
        lastKnown[index] = hand.Tracked;
    }

    private static void HoldAt(PlayerRig rig, Transform holder, in HandInput hand)
    {
        if (holder is null || holder == null)
            return;
        var toWorld = rig.TrackingToWorldRotation;
        var rotation = toWorld * hand.GripRotation;
        holder.SetPositionAndRotation(rig.TrackingToWorldPosition + toWorld * hand.GripPosition + rotation * new Vector3(0f, 0f, 0.04f), rotation);
    }

    // The blue guide from an item in a hand to the end of the washer.
    private void Guide(int index, Vector3? from, Vector3? to)
    {
        var guide = guides[index];
        if (!from.HasValue || !to.HasValue || Props.HideHints)
        {
            Props.SetActive(guide, false);
            return;
        }

        if (guide is null || guide == null)
        {
            guide = Props.Primitive(PrimitiveType.Cube, "PowerWashVR Attachment Guide", null,
                Props.Transparent(new Color(0.3f, 0.65f, 1f, 0.35f)));
            UnityEngine.Object.DontDestroyOnLoad(guide);
            guides[index] = guide;
        }

        Props.SetActive(guide, true);
        var span = to.Value - from.Value;
        var length = span.magnitude;
        if (length < 1e-3f)
            return;
        guide.transform.SetPositionAndRotation(from.Value + span * 0.5f, Quaternion.LookRotation(span / length));
        guide.transform.localScale = new Vector3(0.004f, 0.004f, length);
    }

    // Fitted to the washer: the game's own extension / nozzle change.
    private void Attach(GameState state, BaseEquipmentData? data, GameInput.Prop kind, Haptics haptics)
    {
        var configuration = state.Configuration;
        if (configuration is null || data is null)
            return;
        try
        {
            if (kind == GameInput.Prop.Extension && data.TryCast<ExtensionData>() is { } extensionData)
                configuration.UpdateExtension(extensionData);
            else if (data.TryCast<NozzleData>() is { } nozzleData)
                configuration.UpdateNozzle(nozzleData);
            haptics.Pulse(true, 0.8f, 0.06f);
            haptics.Pulse(false, 0.8f, 0.06f);
            log.Msg($"backpack: fitted \"{data.name}\"");
        }
        catch (Exception exception)
        {
            log.Warning($"backpack: fitting failed ({exception.GetType().Name}: {exception.Message})");
        }
    }

    // ---- going through the items: drop one, the next grows in ----
    private int discardLogs;

    private sealed class Discarded
    {
        internal GameObject? Object;
        internal int Id;
        internal float Until;
        internal BaseEquipmentData? Data;
        internal GameInput.Prop Kind;
        internal Rigidbody? Body;
        internal Collider? Shape;
    }

    private const float CatchReach = 0.14f;

    // A thrown item caught by an empty hand: in that hand again, as if taken
    // off the case (fitted to the washer or thrown on from there).
    private bool TryCatch(int index, Vector3 hand, bool gripPressed, bool gripDown, Haptics haptics)
    {
        Discarded? best = null;
        var bestDistance = float.MaxValue;
        foreach (var item in discarded)
        {
            if (item.Object is null || item.Object == null || item.Data is null || item.Kind == GameInput.Prop.None)
                continue;
            var distance = (item.Object.transform.position - hand).magnitude;
            // Squeezed near it, or flying into a hand already closed.
            var flying = item.Body is not null && item.Body != null && item.Body.velocity.sqrMagnitude > 1f;
            if ((gripPressed && distance < CatchReach) || (gripDown && flying && distance < CatchReach * 0.7f))
            {
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = item;
                }
            }
        }

        if (best is null)
            return false;
        discarded.Remove(best);
        var holder = best.Object!.transform;
        if (best.Body is not null && best.Body != null)
        {
            best.Body.isKinematic = true;
            UnityEngine.Object.Destroy(best.Body);
        }

        if (best.Shape is not null && best.Shape != null)
        {
            best.Shape.enabled = false;
            UnityEngine.Object.Destroy(best.Shape);
        }

        UnityEngine.Object.DontDestroyOnLoad(holder.gameObject);
        inHand[index] = new HeldItem { Holder = holder, Data = best.Data, Kind = best.Kind };
        haptics.Pulse(index == 1, 0.5f, 0.04f);
        if (catchLogs++ < 10)
            log.Msg($"backpack: caught \"{holder.name}\" in the {(index == 0 ? "left" : "right")} hand");
        return true;
    }

    private int catchLogs;

    private readonly List<Discarded> discarded = new();

    // Dropped items still falling (for the multiplayer body): id and object.
    internal void Thrown(List<(int Id, Transform Token)> into)
    {
        foreach (var item in discarded)
        {
            if (item.Object is not null && item.Object != null && into.Count < 8)
                into.Add((item.Id, item.Object.transform));
        }
    }

    // A let-go item falls and bounces for a moment, then is gone.
    private void Discard(Transform holder, int id, Vector3 velocity, BaseEquipmentData? data = null, GameInput.Prop kind = GameInput.Prop.None)
    {
        var copy = holder.gameObject;
        holder.SetParent(null, true);
        copy.SetActive(true);
        var scale = Mathf.Max(0.01f, holder.lossyScale.x);
        // A capsule along the item's long side (+Z), as long as the model.
        var length = 0f;
        var renderers = copy.GetComponentsInChildren<Renderer>(true);
        for (var index = 0; renderers is not null && index < renderers.Length; index++)
        {
            var renderer = renderers[index];
            if (renderer is null || renderer == null)
                continue;
            renderer.enabled = true;
            renderer.forceRenderingOff = false;
            length = Mathf.Max(length, renderer.bounds.size.magnitude);
        }

        Collider shape;
        if (length > 0.2f)
        {
            var capsule = copy.AddComponent<CapsuleCollider>();
            capsule.direction = 2;
            capsule.radius = 0.035f / scale;
            capsule.height = Mathf.Min(length, 1.5f) * 0.8f / scale;
            shape = capsule;
        }
        else
        {
            var sphere = copy.AddComponent<SphereCollider>();
            sphere.radius = 0.04f / scale;
            shape = sphere;
        }

        if (discardLogs++ < 20)
            log.Msg($"backpack: dropped \"{copy.name}\" ({renderers?.Length ?? 0} part(s), {length:0.00} m, scale {scale:0.00}, {velocity.magnitude:0.0} m/s)");
        var body = copy.AddComponent<Rigidbody>();
        body.mass = 0.4f;
        body.interpolation = RigidbodyInterpolation.Interpolate;
        body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
        body.velocity = velocity;
        IgnorePlayer(shape);
        discarded.Add(new Discarded { Object = copy, Id = id, Until = Time.unscaledTime + DiscardLife, Data = data, Kind = kind, Body = body, Shape = shape });
    }

    private void UpdateDiscards()
    {
        for (var index = discarded.Count - 1; index >= 0; index--)
        {
            var item = discarded[index];
            if (item.Object is null || item.Object == null || Time.unscaledTime > item.Until)
            {
                if (discardLogs < 24)
                {
                    discardLogs++;
                    log.Msg(item.Object is null || item.Object == null
                        ? "backpack: a dropped item was destroyed early"
                        : $"backpack: dropped item gone at {item.Object.transform.position} (active {item.Object.activeInHierarchy})");
                }

                if (item.Object is not null && item.Object != null)
                    UnityEngine.Object.Destroy(item.Object);
                discarded.RemoveAt(index);
            }
        }
    }

    private void Grow()
    {
        foreach (var slot in BothSlots)
        {
            if (slot.Holder is null || slot.GrowAt <= 0f)
                continue;
            var t = Mathf.Clamp01((Time.unscaledTime - slot.GrowAt) / GrowTime);
            var eased = t * t * (3f - 2f * t);
            slot.Holder.localScale = Vector3.one * eased;
            if (t >= 1f)
                slot.GrowAt = 0f;
        }
    }

    // The next owned extension (or, for the soap slot, the next owned nozzle
    // that is not one of the belt's).
    private void Next(GameState state, PropSlot slot)
    {
        var options = Options(state, slot.Kind);
        if (options.Count == 0)
            return;
        var at = slot.Data is null ? -1 : options.FindIndex(item => item.UniqueId == slot.Data.UniqueId);
        slot.Data = options[(at + 1) % options.Count];
        if (putLogs++ < 30)
            log.Msg($"backpack: next {(slot.Kind == GameInput.Prop.Extension ? "extension" : "nozzle")} \"{slot.Data.name}\"");
    }

    private List<BaseEquipmentData> Options(GameState state, GameInput.Prop kind)
    {
        var result = new List<BaseEquipmentData>();
        var configuration = state.Configuration;
        var current = configuration?.CurrentConfiguration;
        if (configuration is null || current is null)
            return result;
        try
        {
            var belt = new HashSet<int>();
            Belt?.NozzleIds(belt);
            if (kind == GameInput.Prop.Extension)
            {
                var list = current.CompatibleExtensions();
                for (var index = 0; list is not null && index < list.Count; index++)
                {
                    var item = list[index];
                    if (item is not null && item != null && Owned(configuration, item))
                        result.Add(item);
                }
            }
            else
            {
                var list = current.CompatibleNozzles();
                for (var index = 0; list is not null && index < list.Count; index++)
                {
                    var item = list[index];
                    if (item is not null && item != null && Owned(configuration, item) && !belt.Contains(item.UniqueId))
                        result.Add(item);
                }
            }
        }
        catch
        {
            // Nothing to go through then.
        }

        return result;
    }

    private static bool Owned(ConfigurationManager configuration, BaseEquipmentData item)
    {
        try
        {
            return configuration.IsOwned(item);
        }
        catch
        {
            return true;
        }
    }

    private static Vector3? NozzleTip(PlayerRig rig)
    {
        if (WasherFixes.JetCount > 0)
            return WasherFixes.JetOrigin[0];
        if (rig.HasWasher)
            return rig.WasherPosition + rig.WasherRotation * new Vector3(0f, 0f, 0.6f);
        return null;
    }

    private void DrawLine(Vector3 from, Vector3? to)
    {
        if (!to.HasValue)
        {
            Props.SetActive(line, false);
            return;
        }

        if (line is null || line == null)
        {
            line = Props.Primitive(PrimitiveType.Cube, "PowerWashVR Attachment Guide", null,
                Props.Transparent(new Color(0.3f, 0.65f, 1f, 0.35f)));
            UnityEngine.Object.DontDestroyOnLoad(line);
            lineTransform = line.transform;
        }

        Props.SetActive(line, true);
        var span = to.Value - from;
        var length = span.magnitude;
        if (length < 1e-3f)
            return;
        lineTransform!.SetPositionAndRotation(from + span * 0.5f, Quaternion.LookRotation(span / length));
        lineTransform.localScale = new Vector3(0.004f, 0.004f, length);
    }

    private static void IgnorePlayer(Collider collider)
    {
        try
        {
            var own = PhysicalWasher.PlayerRoot?.GetComponentsInChildren<Collider>(true);
            for (var index = 0; own is not null && index < own.Length; index++)
            {
                if (own[index] is { } other && other != null)
                    Physics.IgnoreCollision(collider, other, true);
            }
        }
        catch
        {
            // A bump off the player at worst.
        }
    }

    private static Backpack? current;
    private PlayerRig? lastRig;

    // Before the eyes and the smooth camera draw: the put-away washer stays
    // hidden whatever the game swapped in since.
    internal static void BeforeCamera()
    {
        var self = current;
        if (self is null || self.lastRig is null)
            return;
        if (self.washerHidden)
            self.HideWasher(self.lastRig, true);
        else
            self.WasherGrace(self.lastRig);
    }

    internal void Reapply(PlayerRig rig, Settings settings, Controllers controllers)
    {
        // Just before drawing: anything the game swapped in since stays hidden.
        if (washerHidden)
            HideWasher(rig, true);
        else
            WasherGrace(rig);
        for (var index = 0; index < 2 && rig.HasPose; index++)
        {
            var item = inHand[index];
            if (item?.Holder is null || item.Holder == null)
                continue;
            HoldAt(rig, item.Holder, index == 0 ? controllers.Left : controllers.Right);
            Guide(index, item.Holder.position, washerHidden ? null : NozzleTip(rig));
        }

        if (placed && root is not null && root != null && rig.HasPose)
        {
            PlacePut(rig);
            return;
        }

        if (!held || root is null || root == null || !rig.HasPose)
            return;

        Place(rig, settings, controllers);
        if (prop != GameInput.Prop.None && !settings.PhysicalAttachments)
            HoldProp(rig, controllers, settings);
    }

    private void Release(GameInput input, Hands hands, PlayerRig rig, bool keepWasherHidden = false)
    {
        if (prop != GameInput.Prop.None)
            Return(prop);

        // The game rebuilds this player's third-person washer when the case
        // is let go; with the washer never hidden (physical modes) the grace
        // that keeps that copy out of the spectator camera starts here too.
        if (held && !washerHidden && !keepWasherHidden)
            thirdGraceUntil = Time.unscaledTime + ThirdPersonGrace;

        held = false;
        prop = GameInput.Prop.None;
        input.CaseHeld = false;
        input.PropHeld = GameInput.Prop.None;
        input.WasherHandBusy = false;
        hands.FreeHidden = false;
        hands.WasherFree = false;
        hands.WasherHidden = false;
        HideWasher(rig, keepWasherHidden);
    }

    // Up beside the ear, a little behind it.
    private Vector3 Shoulder(PlayerRig rig, Settings settings)
    {
        var side = settings.LeftHanded ? 1f : -1f;
        return rig.HeadPosition + body.Rotation * new Vector3(0.15f * side, -0.04f, -0.05f);
    }

    // Hanging from the free hand by its handle, turned toward the face.
    private void Place(PlayerRig rig, Settings settings, Controllers controllers)
    {
        ref var free = ref settings.LeftHanded ? ref controllers.Right : ref controllers.Left;
        var toWorld = rig.TrackingToWorldRotation;
        var grip = rig.TrackingToWorldPosition + toWorld * free.GripPosition;
        var head = rig.TrackingToWorldPosition + toWorld * rig.HeadPosition;
        var up = toWorld * Vector3.up;

        var position = grip - up * 0.12f;
        var toHead = head - position;
        toHead -= up * Vector3.Dot(toHead, up);
        var facing = toHead.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(-toHead.normalized, up) : toWorld;
        rootTransform!.SetPositionAndRotation(position, facing);
    }

    private void HoldProp(PlayerRig rig, Controllers controllers, Settings settings)
    {
        var slot = prop == GameInput.Prop.Extension ? extension : soap;
        if (slot.Holder is null)
            return;

        ref var washer = ref settings.LeftHanded ? ref controllers.Left : ref controllers.Right;
        var toWorld = rig.TrackingToWorldRotation;
        var rotation = toWorld * washer.GripRotation;
        slot.Holder.SetPositionAndRotation(rig.TrackingToWorldPosition + toWorld * washer.GripPosition + rotation * new Vector3(0f, 0f, 0.04f),
            rotation);
    }

    // ---- Things hung on the case, on a hinge (as in the PWS2 mod) ----
    // The extension and soap hang on the case's sides and the next washer
    // lies on its front, each held off the case by half its own thickness.
    // Each is hinged at its tip (its front end) to the case and can only
    // swing in the plane of the face it is on, a few degrees: shake the case
    // and it swings and settles, never leaving its spot or going into the
    // case. Taken in a hand, it is the hand's as before.
    private sealed class Hinge
    {
        internal Vector3 Surface, Normal;            // on the case, case space
        internal Quaternion Rotation;                // its rest rotation, case space
        internal float Angle, Speed;                 // degrees, degrees per second
        internal Vector3 LastPivot, LastVelocity;
        internal bool Started;
        internal float HalfThick = 0.02f, Tip = 0.1f; // measured from its model
        internal int Measured = -1;
        internal Vector3 RestLocal => Surface + Normal * (HalfThick + 0.01f);
        internal void Reset() => Started = false;
    }

    private readonly Hinge extensionHinge = new() { Normal = Vector3.right, Rotation = Quaternion.Euler(-90f, 0f, 0f) };
    private readonly Hinge soapHinge = new() { Normal = Vector3.left, Rotation = Quaternion.Euler(-90f, 0f, 0f) };
    private readonly Hinge nextHinge = new() { Normal = Vector3.back, Rotation = Quaternion.Euler(0f, 90f, 0f) };
    private const float HingeStiffness = 160f, HingeDamping = 14f, MaxSwing = 10f, Drive = 0.2f;
    private Vector3 caseHalf = new(0.15f, 0.11f, 0.05f);

    private float caseWasherScale = 1f;
    private string? shownSkinName;

    // For other modded players: how the case's items and the next washer
    // hang on it (local to the case, sway included), and which washer in
    // which skin that is.
    internal void CasePoses(out Vector3 extensionPosition, out Quaternion extensionRotation, out Vector3 soapPosition,
        out Quaternion soapRotation, out int washerId, out Vector3 washerPosition, out Quaternion washerRotation,
        out float washerGrow, out string? washerSkin)
    {
        extensionPosition = extension.Local;
        extensionRotation = PropLocalRotation;
        soapPosition = soap.Local;
        soapRotation = PropLocalRotation;
        if (extension.Holder is { } eh && eh != null && eh.parent == rootTransform)
            eh.GetLocalPositionAndRotation(out extensionPosition, out extensionRotation);
        if (soap.Holder is { } sh && sh != null && sh.parent == rootTransform)
            sh.GetLocalPositionAndRotation(out soapPosition, out soapRotation);
        washerId = -1;
        washerPosition = nextHinge.RestLocal;
        washerRotation = nextHinge.Rotation;
        washerGrow = 1f;
        washerSkin = null;
        if (caseWasher is not null && caseWasher != null && caseWasher.activeInHierarchy && caseWasher.transform.parent == rootTransform)
        {
            washerId = caseWasherId;
            caseWasher.transform.GetLocalPositionAndRotation(out washerPosition, out washerRotation);
            washerGrow = NextGrow();
            washerSkin = skinFor == caseWasherId ? shownSkinName : null;
        }
    }
    private float nextGrowAt = -10f;
    private float NextGrow() => Mathf.SmoothStep(0.05f, 1f, Mathf.Clamp01((Time.unscaledTime - nextGrowAt) / 0.35f));

    private void FitToCase(Vector3 half)
    {
        caseHalf = half;
        extensionHinge.Surface = new Vector3(half.x, 0f, 0f);
        soapHinge.Surface = new Vector3(-half.x, 0f, 0f);
        nextHinge.Surface = new Vector3(0f, -0.1f * half.y, -half.z);
        foreach (var hinge in new[] { extensionHinge, soapHinge, nextHinge })
        {
            hinge.Measured = -1;
            hinge.Reset();
        }

        extension.Local = extensionHinge.RestLocal;
        soap.Local = soapHinge.RestLocal;
        log.Msg($"backpack: hinged on the case ({half.x * 2f:0.00} x {half.y * 2f:0.00} x {half.z * 2f:0.00} m)");
    }

    private void Wobble()
    {
        if (rootTransform is null || rootTransform == null)
            return;
        var dt = Mathf.Min(Time.deltaTime, 0.05f);
        extension.Local = Swing(extension.Holder, extensionHinge, dt);
        soap.Local = Swing(soap.Holder, soapHinge, dt);
        // The next washer, on the case's front.
        if (caseWasher is not null && caseWasher != null)
        {
            if (caseWasher.transform.parent != rootTransform)
                caseWasher.transform.SetParent(rootTransform, true);
            Swing(caseWasher.transform, nextHinge, dt);
            // A new one grows in.
            caseWasher.transform.localScale = Vector3.one * caseWasherScale * NextGrow();
        }
    }

    // Its size from its meshes, in its own space: how far its front end (the
    // tip it hangs from) is, and half its thickness across the case face.
    private static void Measure(Transform holder, Hinge hinge)
    {
        var filters = holder.GetComponentsInChildren<MeshFilter>(false);
        var count = filters?.Length ?? 0;
        var key = count == 0 ? 0 : count * 7919 + filters![0].GetInstanceID();
        if (key == hinge.Measured)
            return;
        hinge.Measured = key;
        if (count == 0)
            return;
        var across = Quaternion.Inverse(hinge.Rotation) * hinge.Normal;
        float tip = 0f, thick = 0f;
        foreach (var filter in filters!)
        {
            var mesh = filter.sharedMesh;
            if (mesh is null || mesh == null)
                continue;
            var b = mesh.bounds;
            for (var corner = 0; corner < 8; corner++)
            {
                var c = b.center + Vector3.Scale(b.extents, new Vector3((corner & 1) == 0 ? -1 : 1, (corner & 2) == 0 ? -1 : 1, (corner & 4) == 0 ? -1 : 1));
                var p = holder.InverseTransformPoint(filter.transform.TransformPoint(c));
                tip = Mathf.Max(tip, p.z);
                thick = Mathf.Max(thick, Mathf.Abs(Vector3.Dot(p, across)));
            }
        }

        if (tip > 0.01f)
            hinge.Tip = tip;
        if (thick > 0.002f)
            hinge.HalfThick = Mathf.Min(thick, 0.15f);
        hinge.Reset();
    }

    // Gives its rest place (case space) for the rest of the backpack.
    private Vector3 Swing(Transform? holder, Hinge hinge, float dt, float? grow = null)
    {
        if (holder is null || holder == null || holder.parent != rootTransform || !holder.gameObject.activeInHierarchy)
        {
            hinge.Reset();
            return hinge.RestLocal;
        }

        var root = rootTransform!;
        var scale = grow ?? 1f;
        Measure(holder, hinge);
        var rest = hinge.RestLocal;
        var restWorld = root.TransformPoint(rest);
        var restRotation = root.rotation * hinge.Rotation;
        var normal = root.TransformDirection(hinge.Normal);
        var pivot = restWorld + restRotation * new Vector3(0f, 0f, hinge.Tip * scale);
        if (!hinge.Started)
        {
            hinge.Started = true;
            hinge.Angle = hinge.Speed = 0f;
            hinge.LastPivot = pivot;
            hinge.LastVelocity = Vector3.zero;
        }
        else if (dt > 1e-4f)
        {
            // The hinge's own acceleration swings the body the other way: a
            // pendulum in the face's plane, sprung back to rest.
            var velocity = (pivot - hinge.LastPivot) / dt;
            var acceleration = (velocity - hinge.LastVelocity) / dt;
            hinge.LastPivot = pivot;
            hinge.LastVelocity = velocity;
            var arm = (restWorld - pivot).normalized;
            var sideways = Vector3.Cross(normal, arm);
            var push = -Vector3.Dot(acceleration, sideways);
            push = Mathf.Clamp(push, -40f, 40f);
            for (var step = 0; step < 2; step++)
            {
                var h = dt * 0.5f;
                var pull = -hinge.Angle * HingeStiffness - hinge.Speed * HingeDamping + push / Mathf.Max(hinge.Tip, 0.08f) * Mathf.Rad2Deg * Drive;
                hinge.Speed += pull * h;
                hinge.Angle += hinge.Speed * h;
            }

            if (Mathf.Abs(hinge.Angle) > MaxSwing)
            {
                hinge.Angle = Mathf.Sign(hinge.Angle) * MaxSwing;
                hinge.Speed *= -0.3f;
            }
        }

        var turn = Quaternion.AngleAxis(hinge.Angle, normal);
        holder.SetPositionAndRotation(pivot + turn * (restWorld - pivot), turn * restRotation);
        if (grow.HasValue)
            holder.localScale = Vector3.one * scale;
        return rest;
    }

    private GameObject FittedCase()
    {
        var made = BuildCase(rootTransform!);
        FitToCase(new Vector3(0.155f, 0.105f, 0.05f));
        return made;
    }

    private void Return(GameInput.Prop kind)
    {
        var slot = kind == GameInput.Prop.Extension ? extension : soap;
        if (slot.Holder is null || slot.Holder == null)
            return;
        if (rootTransform is not null && rootTransform != null && slot.Holder.parent != rootTransform)
            slot.Holder.SetParent(rootTransform, false);
        slot.Holder.SetLocalPositionAndRotation(slot.Local, Quaternion.Euler(-90f, 0f, 0f));
    }

    // The washer is put away while the case is out: everything under the
    // hand's equipment anchor is kept from drawing (the game's own switches
    // are left alone). Taking something off the case makes the game rebuild
    // or swap the washer, so the anchor is looked over again the moment its
    // hierarchy changes, and the switch is held every frame.
    private int washerHierarchy = -1;
    private readonly Transform?[] washerRoots = new Transform?[2];

    // After the case is put away the hand's washer comes back at once, but
    // this player's own third-person washer (never meant for this player's
    // cameras) stays hidden a moment longer: the game rebuilds it then, and
    // the smooth camera caught the rebuilt one as a second washer.
    private const float ThirdPersonGrace = 1.2f;
    private float thirdGraceUntil;

    private void HideWasher(PlayerRig rig, bool hide)
    {
        if (!hide)
        {
            if (!washerHidden)
                return;
            washerHidden = false;
            RestoreWasher(thirdToo: false);
            thirdGraceUntil = Time.unscaledTime + ThirdPersonGrace;
            return;
        }

        if (!washerHidden)
            nextVisibleCheck = Time.unscaledTime + 0.5f;
        washerHidden = true;
        thirdGraceUntil = 0f;
        HoldWasher(rig, first: true);

        if (Time.unscaledTime >= nextVisibleCheck)
        {
            nextVisibleCheck = Time.unscaledTime + 1f;
            ReportVisible(rig);
        }
    }

    // Every frame and before each camera: the grace period after putting the
    // case away.
    private void WasherGrace(PlayerRig rig)
    {
        if (washerHidden || thirdGraceUntil <= 0f)
            return;
        if (Time.unscaledTime < thirdGraceUntil)
        {
            HoldWasher(rig, first: false);
            return;
        }

        thirdGraceUntil = 0f;
        RestoreWasher(thirdToo: true);
    }

    private void RestoreWasher(bool thirdToo)
    {
        for (var index = washerRenderers.Count - 1; index >= 0; index--)
        {
            var (renderer, third) = washerRenderers[index];
            if (third && !thirdToo)
                continue;
            if (renderer is not null && renderer != null)
                renderer.forceRenderingOff = false;
            washerRenderers.RemoveAt(index);
        }

        for (var index = washerParts.Count - 1; index >= 0; index--)
        {
            var (part, scale, third) = washerParts[index];
            if (third && !thirdToo)
                continue;
            if (part is not null && part != null)
                part.localScale = scale;
            washerParts.RemoveAt(index);
        }

        washerHierarchy = -1;
    }

    private void HoldWasher(PlayerRig rig, bool first)
    {
        // The hand's anchor (looked up again: the game can replace it when it
        // swaps equipment) and this player's own third-person washer.
        washerRoots[0] = null;
        washerRoots[1] = null;
        var cam = rig.CameraTransform;
        if (cam is not null && cam != null)
        {
            if (first)
                washerRoots[0] = cam.Find("EquipmentAnchor");
            washerRoots[1] = cam.root.Find("Third Person Visuals/EquipmentAnchor");
        }

        if (first && (washerRoots[0] is null || washerRoots[0] == null))
            washerRoots[0] = rig.Anchor is { } anchor && anchor != null ? anchor : rig.Assembly;

        var signature = first ? 17 : 19;
        foreach (var root in washerRoots)
            signature = signature * 31 + (root is not null && root != null ? root.hierarchyCount * 7 + (int)(root.Pointer.ToInt64() & 0xFFFF) : 0);
        if (signature != washerHierarchy)
        {
            washerHierarchy = signature;
            washerRenderers.RemoveAll(entry => entry.Renderer is null || entry.Renderer == null);
            washerParts.RemoveAll(entry => entry.Part is null || entry.Part == null);
            for (var slot = 0; slot < washerRoots.Length; slot++)
            {
                var root = washerRoots[slot];
                if (root is null || root == null)
                    continue;
                var third = slot == 1;
                // Each piece in the anchor is also shrunk to nothing: whatever
                // the game switches on there while the case is out stays unseen.
                for (var child = 0; child < root.childCount; child++)
                {
                    var part = root.GetChild(child);
                    if (part is null || part == null || washerParts.Any(entry => entry.Part!.Pointer == part.Pointer))
                        continue;
                    washerParts.Add((part, part.localScale, third));
                }

                var found = root.GetComponentsInChildren<Renderer>(true);
                for (var index = 0; found is not null && index < found.Length; index++)
                {
                    var renderer = found[index];
                    if (renderer is null || renderer == null || renderer.forceRenderingOff)
                        continue;
                    washerRenderers.Add((renderer, third));
                }
            }
        }

        for (var index = 0; index < washerRenderers.Count; index++)
        {
            var renderer = washerRenderers[index].Renderer;
            if (renderer is not null && renderer != null && !renderer.forceRenderingOff)
                renderer.forceRenderingOff = true;
        }

        for (var index = 0; index < washerParts.Count; index++)
        {
            var part = washerParts[index].Part;
            if (part is not null && part != null && part.localScale != Vector3.zero)
                part.localScale = Vector3.zero;
        }
    }

    private readonly List<(Transform? Part, Vector3 Scale, bool Third)> washerParts = new();
    private float nextVisibleCheck;
    private readonly HashSet<string> visibleLogged = new();

    // Diagnostics: anything still drawn near the head while the washer is away
    // (named once each).
    private void ReportVisible(PlayerRig rig)
    {
        if (visibleLogged.Count > 20)
            return;
        try
        {
            var cam = rig.CameraTransform;
            if (cam is null)
                return;
            var renderers = cam.root.GetComponentsInChildren<Renderer>(false);
            var head = cam.position;
            for (var index = 0; renderers is not null && index < renderers.Length; index++)
            {
                var renderer = renderers[index];
                if (renderer is null || renderer == null || !renderer.enabled || renderer.forceRenderingOff || !renderer.isVisible)
                    continue;
                if (renderer.transform.IsChildOf(rootTransform!) || (renderer.bounds.center - head).magnitude > 1.2f)
                    continue;
                var path = renderer.name;
                for (var node = renderer.transform.parent; node is not null && node != null && node != cam.root; node = node.parent)
                    path = node.name + "/" + path;
                if (visibleLogged.Add(path))
                    log.Msg($"backpack: still drawn while the washer is away: \"{path}\" ({renderer.GetIl2CppType().Name}, layer {renderer.gameObject.layer})");
            }
        }
        catch
        {
            // Diagnostics only.
        }
    }

    // The short extension and the soap nozzle the current washer takes.
    private void RefreshProps(GameState state, bool cycling)
    {
        var configuration = state.Configuration;
        var current = configuration?.CurrentConfiguration;
        if (configuration is null || current is null)
            return;

        try
        {
            // A choice made by going through them is kept while the washer
            // still takes it.
            // Without Physical Attachments nothing cycles: the first in line.
            if (!cycling || !Keeps(configuration, current.CompatibleExtensions(), extension.Data))
                extension.Data = Pick(configuration, current.CompatibleExtensions(), "SHORT");
            if (!cycling || !Keeps(configuration, current.CompatibleNozzles(), soap.Data))
                soap.Data = Pick(configuration, current.CompatibleNozzles(), "SOAP", required: true);
        }
        catch
        {
            // Keeps whatever was found before.
        }

        foreach (var slot in BothSlots)
            Show(slot);

        // Everything the slots can go through, loaded ahead.
        foreach (var kind in new[] { GameInput.Prop.Extension, GameInput.Prop.Soap })
        {
            foreach (var item in Options(state, kind))
                models.Preload(item);
        }
    }

    private static bool Keeps<T>(ConfigurationManager configuration, Il2CppSystem.Collections.Generic.List<T>? list, BaseEquipmentData? chosen)
        where T : BaseEquipmentData
    {
        if (list is null || chosen is null)
            return false;
        for (var index = 0; index < list.Count; index++)
        {
            if (list[index] is { } item && item != null && item.UniqueId == chosen.UniqueId)
                return true;
        }

        return false;
    }

    private static BaseEquipmentData? Pick<T>(ConfigurationManager configuration,
        Il2CppSystem.Collections.Generic.List<T>? list, string word, bool required = false) where T : BaseEquipmentData
    {
        if (list is null)
            return null;

        BaseEquipmentData? first = null;
        for (var index = 0; index < list.Count; index++)
        {
            var item = list[index];
            if (item is null || item == null)
                continue;

            bool owned;
            try
            {
                owned = configuration.IsOwned(item);
            }
            catch
            {
                owned = true;
            }

            if (!owned)
                continue;

            string name;
            try
            {
                name = (item.UniqueName ?? "") + " " + item.name;
            }
            catch
            {
                name = item.name;
            }

            if (name.Contains(word, StringComparison.OrdinalIgnoreCase))
                return item;
            first ??= item;
        }

        return required ? null : first;
    }

    private void Show(PropSlot slot)
    {
        if (rootTransform is null)
            return;

        if (slot.Holder is null || slot.Holder == null)
        {
            slot.Holder = new GameObject($"Prop {slot.Kind}").transform;
            slot.Holder.SetParent(rootTransform, false);
            slot.ShownId = -1;
            Return(slot.Kind);
        }

        var id = slot.Data is null ? -1 : slot.Data.UniqueId;
        if (id != slot.ShownId)
        {
            slot.ShownId = id;
            slot.HasModel = false;
            for (var child = slot.Holder.childCount - 1; child >= 0; child--)
                UnityEngine.Object.Destroy(slot.Holder.GetChild(child).gameObject);

            if (slot.Data is not null)
            {
            }
        }

        if (slot.Data is not null && !slot.HasModel)
        {
            var template = models.Get(slot.Data);
            if (template is not null)
            {
                for (var child = slot.Holder.childCount - 1; child >= 0; child--)
                    UnityEngine.Object.Destroy(slot.Holder.GetChild(child).gameObject);
                var copy = UnityEngine.Object.Instantiate(template, slot.Holder, false);
                copy.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                copy.SetActive(true);
                slot.HasModel = true;
            }
        }
    }

    private void EnsureRoot()
    {
        if (root is not null && root != null)
            return;

        root = new GameObject("PowerWashVR Washer Case");
        UnityEngine.Object.DontDestroyOnLoad(root);
        rootTransform = root.transform;
        root.SetActive(false);
    }

    private MeshRenderer? caseRenderer;

    // The outfit's colours are on the backpack renderer (property blocks and
    // its current materials), not in the shared mesh: copied across.
    private void CopyColours(GameState state)
    {
        if (caseRenderer is null || caseRenderer == null)
            return;
        try
        {
            Renderer? source = null; // no backpack cosmetic in the first game
            if (source is null || source == null)
                return;
            CopyLook(source, caseRenderer);
        }
        catch
        {
            // Next refresh.
        }
    }

    internal static void CopyLook(Renderer source, Renderer target)
    {
        target.sharedMaterials = source.sharedMaterials;
        var block = new MaterialPropertyBlock();
        source.GetPropertyBlock(block);
        target.SetPropertyBlock(block);
        var count = source.sharedMaterials?.Length ?? 0;
        for (var index = 0; index < count; index++)
        {
            if (!source.HasPropertyBlock())
                break;
            var slot = new MaterialPropertyBlock();
            source.GetPropertyBlock(slot, index);
            if (!slot.isEmpty)
                target.SetPropertyBlock(slot, index);
        }
    }

    private bool backpackListed;
    private SkinnedMeshRenderer? bodyPack;
    private Transform? bodyPackBone;
    private bool bodyPackCentred;
    private int badCentres;
    private int packRetries;
    private IntPtr bodyPackCharacter;
    internal const float BodyPackScale = 0.85f;

    // The first game's backpack is part of the character's body mesh, skinned
    // to its "Backpack" bone. A copy of that mesh is drawn with every other
    // bone shrunk to nothing, which leaves only the backpack.
    // The backpack out of a character's body mesh (see BuildBodyPack), for
    // other players' cases too. Centred later with CentrePack, once drawn.
    internal static GameObject? CopyPack(Component? visuals, Transform characterRoot, Transform parent,
        out SkinnedMeshRenderer? skin, out Transform? packBone)
    {
        skin = null;
        packBone = null;
        if (visuals is null || visuals == null)
            return null;
        SkinnedMeshRenderer? source = null;
        var at = -1;
        foreach (var renderer in visuals.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (renderer is null || renderer == null || renderer.sharedMesh is null)
                continue;
            var bones = renderer.bones;
            for (var index = 0; bones is not null && index < bones.Length; index++)
            {
                if (bones[index] is { } bone && bone != null && bone.name == "Backpack")
                {
                    source = renderer;
                    at = index;
                    break;
                }
            }

            if (source is not null)
                break;
        }

        if (source is null || at < 0)
            return null;
        var original = source.bones[at];
        var root = new GameObject("Case");
        root.transform.SetParent(parent, false);
        root.transform.localScale = Vector3.one * BodyPackScale;
        root.layer = parent.gameObject.layer;
        var skinObject = new GameObject("Backpack Mesh");
        skinObject.transform.SetParent(root.transform, false);
        skinObject.layer = root.layer;
        var count = source.bones.Length;
        var newBones = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Transform>(count);
        for (var index = 0; index < count; index++)
        {
            var bone = new GameObject(index == at ? "Backpack" : "Off").transform;
            bone.SetParent(root.transform, false);
            if (index == at)
            {
                bone.localRotation = Quaternion.Inverse(FacingFrame(visuals, characterRoot).rotation) * original.rotation;
                packBone = bone;
            }
            else
            {
                bone.localScale = Vector3.zero;
            }

            newBones[index] = bone;
        }

        skin = skinObject.AddComponent<SkinnedMeshRenderer>();
        skin.sharedMesh = source.sharedMesh;
        skin.sharedMaterials = source.sharedMaterials;
        skin.bones = newBones;
        skin.rootBone = packBone;
        skin.updateWhenOffscreen = true;
        skin.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        return root;
    }

    // The frame the body faces in. The game never turns the character's root
    // when the player turns, only the body's visuals (their look), so taking
    // the root's turn out of the backpack bone left in whichever way the body
    // happened to face when it was copied: right after a level start, turned
    // after joining a lobby (spawned facing elsewhere). The visuals' own turn
    // is taken out instead.
    private static Transform FacingFrame(Component? visuals, Transform characterRoot)
        => visuals is not null && visuals != null ? visuals.transform : characterRoot;

    // Centres a copied pack on its case root once it has been drawn; its
    // half size (in the root's parent space) when done.
    internal static bool CentrePack(SkinnedMeshRenderer? skin, Transform? packBone, Transform caseRoot, out Vector3 half)
    {
        half = Vector3.zero;
        if (skin is null || skin == null || packBone is null || packBone == null)
            return false;
        var bounds = skin.bounds;
        if (bounds.size.magnitude < 0.02f || bounds.size.magnitude > 3f)
            return false;
        var centre = caseRoot.InverseTransformPoint(bounds.center);
        packBone.localPosition -= centre;
        foreach (var other in caseRoot.GetComponentsInChildren<Transform>(true))
        {
            if (other is not null && other != null && other.name == "Off")
                other.localPosition = packBone.localPosition;
        }

        var scale = caseRoot.parent is { } parent && parent != null ? parent.lossyScale : Vector3.one;
        half = new Vector3(bounds.extents.x / Mathf.Max(scale.x, 1e-3f), bounds.extents.y / Mathf.Max(scale.y, 1e-3f), bounds.extents.z / Mathf.Max(scale.z, 1e-3f));
        return true;
    }

    private GameObject? BuildBodyPack(GameState state)
    {
        try
        {
            var visuals = state.Character?.ThirdPersonVisuals;
            if (visuals is null || visuals == null)
                return null;
            SkinnedMeshRenderer? source = null;
            var at = -1;
            foreach (var renderer in visuals.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (renderer is null || renderer == null || renderer.sharedMesh is null)
                    continue;
                var bones = renderer.bones;
                for (var index = 0; bones is not null && index < bones.Length; index++)
                {
                    if (bones[index] is { } bone && bone != null && bone.name == "Backpack")
                    {
                        source = renderer;
                        at = index;
                        break;
                    }
                }

                if (source is not null)
                    break;
            }

            if (source is null || at < 0)
                return null;

            var original = source.bones[at];
            var characterRoot = state.Character!.transform;
            var root = new GameObject("Case");
            root.transform.SetParent(rootTransform, false);
            root.transform.localScale = Vector3.one * BodyPackScale;
            var skinObject = new GameObject("Backpack Mesh");
            skinObject.transform.SetParent(root.transform, false);
            root.layer = rootTransform!.gameObject.layer;
            skinObject.layer = root.layer;
            var count = source.bones.Length;
            var newBones = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Transform>(count);
            Transform? pack = null;
            for (var index = 0; index < count; index++)
            {
                var bone = new GameObject(index == at ? "Backpack" : "Off").transform;
                bone.SetParent(root.transform, false);
                if (index == at)
                {
                    // As it sits on the character, the character's facing
                    // taken out: its outer face towards you.
                    bone.localRotation = Quaternion.Inverse(FacingFrame(visuals, characterRoot).rotation) * original.rotation;
                    pack = bone;
                }
                else
                {
                    bone.localScale = Vector3.zero;
                }

                newBones[index] = bone;
            }

            var skin = skinObject.AddComponent<SkinnedMeshRenderer>();
            skin.sharedMesh = source.sharedMesh;
            skin.sharedMaterials = source.sharedMaterials;
            skin.bones = newBones;
            skin.rootBone = pack;
            skin.updateWhenOffscreen = true;
            skin.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            bodyPack = skin;
            bodyPackBone = pack;
            bodyPackCharacter = state.Character!.Pointer;
            bodyPackCentred = false;
            badCentres = 0;
            log.Msg($"backpack: the character's own backpack (part of \"{source.name}\", bone {at} of {count})");
            // Evidence for the facing fix: how far the body was turned from
            // the character's root when the backpack was copied.
            log.Msg($"backpack: copied with the body turned {Quaternion.Angle(characterRoot.rotation, FacingFrame(visuals, characterRoot).rotation):0} deg from the character's root (that turn left out)");
            return root;
        }
        catch (Exception exception)
        {
            log.Msg($"backpack: the character's backpack could not be copied ({exception.GetType().Name}); the made-up case instead");
            return null;
        }
    }

    // Once drawn, the backpack is centred on the hand and its face marked
    // for the next washer.
    private void CentreBodyPack()
    {
        if (bodyPackCentred || bodyPack is null || bodyPack == null || bodyPackBone is null || model is null || model == null)
            return;
        var bounds = bodyPack.bounds;
        if (bounds.size.magnitude < 0.02f || bounds.size.magnitude > 3f)
        {
            // Drawn but empty or broken (an outfit without the backpack):
            // the made-up case instead.
            if (bodyPack.isVisible && ++badCentres >= 3)
            {
                log.Msg($"backpack: the character's backpack came out {bounds.size.magnitude:0.00} m across; the made-up case instead");
                UnityEngine.Object.Destroy(model);
                model = FittedCase();
                bodyPack = null;
                packRetries = 10;
                caseWasherId = -2;
            }

            return;
        }
        bodyPackCentred = true;
        var caseRoot = model.transform;
        var centre = caseRoot.InverseTransformPoint(bounds.center);
        bodyPackBone.localPosition -= centre;
        foreach (var other in caseRoot.GetComponentsInChildren<Transform>(true))
        {
            if (other is not null && other != null && other.name == "Off")
                other.localPosition = bodyPackBone.localPosition;
        }

        var depth = bounds.extents.z / Mathf.Max(caseRoot.lossyScale.z, 1e-3f);
        var height = bounds.extents.y / Mathf.Max(caseRoot.lossyScale.y, 1e-3f);
        var panel = new GameObject("Panel");
        panel.transform.SetParent(caseRoot, false);
        panel.transform.localPosition = new Vector3(0f, 0f, -depth);
        // The next washer rests on top; the cosmetics button hangs below.
        var top = new GameObject("Top");
        top.transform.SetParent(caseRoot, false);
        top.transform.localPosition = new Vector3(0f, height, 0f);
        var rootScale = rootTransform is not null && rootTransform != null ? rootTransform.lossyScale : Vector3.one;
        FitToCase(new Vector3(bounds.extents.x / Mathf.Max(rootScale.x, 1e-3f), bounds.extents.y / Mathf.Max(rootScale.y, 1e-3f),
            bounds.extents.z / Mathf.Max(rootScale.z, 1e-3f)));
        var bottomMark = new GameObject("Bottom");
        bottomMark.transform.SetParent(caseRoot, false);
        bottomMark.transform.localPosition = new Vector3(0f, -height, 0f);
        caseWasherId = -2;
        log.Msg($"backpack: sized {bounds.size.x:0.00}x{bounds.size.y:0.00}x{bounds.size.z:0.00} m");
    }


    // The first game's character wears a backpack: the renderer named for it,
    // else the one skinned (mostly) to the "Backpack" bone.
    private Renderer? FindBackpack(Component? visuals)
    {
        if (visuals is null || visuals == null)
            return null;
        var all = visuals.GetComponentsInChildren<Renderer>(true);
        Renderer? byBone = null;
        var names = new List<string>();
        foreach (var renderer in all)
        {
            if (renderer is null || renderer == null)
                continue;
            names.Add(renderer.name);
            if (renderer.name.Contains("backpack", StringComparison.OrdinalIgnoreCase)
                || renderer.name.Contains("rucksack", StringComparison.OrdinalIgnoreCase))
            {
                if (!backpackListed)
                    log.Msg($"backpack: the character's own backpack is \"{renderer.name}\"");
                backpackListed = true;
                return renderer;
            }

            if (byBone is null && renderer.TryCast<SkinnedMeshRenderer>() is { } skinned)
            {
                var bones = skinned.bones;
                var count = 0;
                var total = bones?.Length ?? 0;
                for (var index = 0; index < total; index++)
                {
                    var bone = bones![index];
                    if (bone is not null && bone != null && bone.name.Contains("Backpack", StringComparison.OrdinalIgnoreCase))
                        count++;
                }

                if (total > 0 && (skinned.rootBone is { } rootBone && rootBone != null && rootBone.name.Contains("Backpack", StringComparison.OrdinalIgnoreCase)
                    || count * 2 >= total))
                    byBone = renderer;
            }
        }

        if (!backpackListed)
        {
            backpackListed = true;
            log.Msg(byBone is not null
                ? $"backpack: the character's own backpack is \"{byBone.name}\" (skinned to its backpack bone)"
                : $"backpack: no backpack found on the character (renderers: {string.Join(", ", names.Take(30))}); the made-up case instead");
        }

        return byBone;
    }

    // The character's backpack, as a static mesh; a plain case if there is
    // none.
    private void RefreshModel(GameState state)
    {
        Mesh? mesh = null;
        Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Material>? materials = null;

        try
        {
            var visuals = state.Character?.ThirdPersonVisuals;
            var renderer = FindBackpack(visuals);
            if (renderer is not null && renderer != null)
            {
                var skinned = renderer.TryCast<SkinnedMeshRenderer>();
                if (skinned is not null)
                    mesh = skinned.sharedMesh;
                else
                    mesh = renderer.GetComponent<MeshFilter>()?.sharedMesh;
                materials = renderer.sharedMaterials;
            }
        }
        catch
        {
            mesh = null;
        }

        var pointer = mesh is null || mesh == null ? new IntPtr(-1) : mesh.Pointer;
        if (pointer == modelMesh && model is not null && model != null)
        {
            // A new level: a new character, whose body mesh the old copy no
            // longer has. Built again from the new one.
            var characterNow = state.Character is { } who && who != null ? who.Pointer : IntPtr.Zero;
            if (bodyPack is not null && (bodyPack == null || bodyPack.sharedMesh is null || bodyPack.sharedMesh == null
                || (characterNow != IntPtr.Zero && characterNow != bodyPackCharacter)))
            {
                UnityEngine.Object.Destroy(model);
                model = null;
                bodyPack = null;
                packRetries = 0;
                var fresh = BuildBodyPack(state);
                model = fresh ?? FittedCase();
                caseWasherId = -2;
                return;
            }

            if (characterNow != IntPtr.Zero && characterNow != bodyPackCharacter && bodyPack is null)
            {
                bodyPackCharacter = characterNow;
                packRetries = 0;
            }

            // The character may not have been ready when the case was made:
            // its backpack is tried again for a while.
            if (bodyPack is null && packRetries < 10 && model.transform.Find("Backpack Mesh") is null)
            {
                packRetries++;
                var pack = BuildBodyPack(state);
                if (pack is not null)
                {
                    UnityEngine.Object.Destroy(model);
                    model = pack;
                    caseWasherId = -2;
                }
            }

            CentreBodyPack();
            CopyColours(state);
            return;
        }

        modelMesh = pointer;
        if (model is not null && model != null)
            UnityEngine.Object.Destroy(model);

        var size = mesh is null || mesh == null ? 0f : mesh.bounds.size.magnitude;
        if (mesh is not null && mesh != null && materials is not null && size > 0.05f && size < 1.2f)
        {
            model = new GameObject("Case");
            model.transform.SetParent(rootTransform, false);
            model.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = model.AddComponent<MeshRenderer>();
            renderer.sharedMaterials = materials;
            caseRenderer = renderer;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;

            // Centred on the shoulder, whatever the mesh's own origin.
            var bounds = mesh.bounds;
            model.transform.localScale = Vector3.one * CaseScale;
            model.transform.localPosition = -bounds.center * CaseScale;
            // Where the next washer lies: on its face towards you.
            var panel = new GameObject("Panel");
            panel.transform.SetParent(model.transform, false);
            panel.transform.localPosition = new Vector3(bounds.center.x, bounds.center.y, bounds.min.z);
            CopyColours(state);
            log.Msg($"backpack: using the character's backpack \"{mesh.name}\" ({bounds.size.x:0.00}x{bounds.size.y:0.00}x{bounds.size.z:0.00})");
        }
        else
        {
            model = BuildBodyPack(state) ?? FittedCase();
        }

        caseWasherId = -2;
    }

    // ---- Changing washers ----
    // The case shows the next washer. Tap your washer against it and you
    // switch to that one (and the case shows the one after). With Physical
    // Washer, grab it off the case with an empty hand instead: it becomes
    // your washer, in that hand.
    private const float TapReach = 0.13f;
    private const float WasherGrabReach = 0.16f;
    private bool tapNear;
    private float nextSwitch;
    private Edge leftWasherGrip, rightWasherGrip;

    private void SwitchWasher(PlayerRig rig, GameState state, Controllers controllers, GameInput input, Haptics haptics, Settings settings)
    {
        leftWasherGrip.Update(controllers.Left.Grip, 0.6f, 0.35f);
        rightWasherGrip.Update(controllers.Right.Grip, 0.6f, 0.35f);
        PollSkin();
        UpdateLabel();
        CosmeticsButton(rig, state, controllers, input, haptics, settings);
        input.WasherGripClaimed = false;
        var shown = caseWasher;
        var next = nextWasher;
        var toWorld = rig.TrackingToWorldRotation;

        // The washer hand's grip takes props off the case: it does not toggle
        // the spray while the hand is at one.
        if (held && !settings.PhysicalAttachments)
        {
            ref var hand = ref settings.LeftHanded ? ref controllers.Left : ref controllers.Right;
            var at = rig.TrackingToWorldPosition + toWorld * hand.GripPosition;
            foreach (var slot in BothSlots)
            {
                if (slot.Data is not null && slot.Holder is not null && slot.Holder != null && (slot.Holder.position - at).magnitude < PropReach * 1.3f)
                    input.WasherGripClaimed = true;
            }
        }

        if (shown is null || shown == null || next is null || next == null || !shown.activeInHierarchy || state.Mode != UiMode.Gameplay)
            return;

        var target = shown.transform.position;
        var now = Time.unscaledTime;

        if (!PhysicalWasher.Active)
        {
            // Hold your washer up to the one on the case and squeeze the
            // washer hand's grip.
            var near = false;
            if (rig.HasWasher && !washerHidden)
            {
                var grip = rig.WasherPosition;
                var forward = rig.WasherRotation * Vector3.forward;
                for (var step = 0; step <= 3 && !near; step++)
                    near = (grip + forward * (0.1f * step) - target).magnitude < TapReach;
            }

            if (near)
                input.WasherGripClaimed = true;
            if (near && !nearShown)
                haptics.Pulse(!settings.LeftHanded, 0.15f, 0.02f);
            nearShown = near;

            if (near && input.WasherGrip.Pressed)
            {
                nextSwitch = now + 0.6f;
                Equip(state, next);
                haptics.Pulse(!settings.LeftHanded, 0.7f, 0.06f);
                haptics.Pulse(settings.LeftHanded, 0.4f, 0.04f);
            }

            return;
        }

        // Physical Washer: a hand with nothing in it grabs the shown washer.
        foreach (var left in new[] { true, false })
        {
            ref var hand = ref left ? ref controllers.Left : ref controllers.Right;
            var grip = left ? leftWasherGrip : rightWasherGrip;
            if (!hand.Tracked || !grip.Pressed || PhysicalWasher.HandBusy[left ? 0 : 1] || Holds(left) || PhysicalWasher.HeldIn(left))
                continue;
            var position = rig.TrackingToWorldPosition + toWorld * hand.GripPosition;
            if ((position - target).magnitude > WasherGrabReach)
                continue;
            nextSwitch = now + 0.8f;
            Equip(state, next);
            PhysicalWasher.Instance?.TakeInto(left, settings, haptics);
            break;
        }
    }

    private bool nearShown;

    // ---- The shown washer's name, above it ----
    private Props.Card? label;
    private string labelText = "";

    private void UpdateLabel()
    {
        var shown = caseWasher;
        var next = nextWasher;
        // Hidden while the tutorial hints are up (they sit right there).
        // (The washer's name is no longer shown.)
        var visible = false;
        if (!visible)
        {
            if (label is not null)
                Props.SetActive(label.Root, false);
            return;
        }

        if (label is null || label.Root == null)
        {
            label = new Props.Card("PowerWashVR Case Label", model!.transform, new Vector2(0.3f, 0.045f));
            label.Root.transform.localPosition = new Vector3(0f, 0.2f, -0.02f);
            label.Root.transform.localRotation = Quaternion.identity;
            labelText = "";
        }
        else if (label.Root.transform.parent is null || label.Root.transform.parent.Pointer != model!.transform.Pointer)
        {
            label.Root.transform.SetParent(model!.transform, false);
            label.Root.transform.localPosition = new Vector3(0f, 0.2f, -0.02f);
        }

        // Above the washer: on the backpack it lies on top, so higher up.
        var topMark = model!.transform.Find("Top");
        label.Root.transform.localPosition = topMark is null
            ? new Vector3(0f, 0.2f, -0.02f)
            : topMark.localPosition + new Vector3(0f, 0.3f / Mathf.Max(model.transform.localScale.y, 1e-3f), 0f);
        Props.SetActive(label.Root, true);
        string name;
        try
        {
            name = next!.LocalizedName;
            if (string.IsNullOrWhiteSpace(name))
                name = next.name;
        }
        catch
        {
            name = next!.name;
        }

        if (name != labelText)
        {
            labelText = name;
            label.SetText(name);
        }
    }

    // ---- "Washer Cosmetics": a button above the case ----
    // Pushed with a fingertip (either hand), it opens the game's inventory,
    // where the washer and its skins are changed.
    private Props.Card? cosmeticsButton;
    private bool buttonArmed = true;
    private bool buttonHover;

    // Pointed at with the free hand (a laser shows) and clicked with its trigger.
    private GameObject? buttonLaser;

    private bool PointedAt(Transform button, Vector2 size, out Vector3 point)
    {
        point = Vector3.zero;
        if (!Patches.AimValid)
            return false;
        var origin = Patches.AimPosition;
        var direction = Patches.AimRotation * Vector3.forward;
        var plane = new Plane(button.forward, button.position);
        var ray = new Ray(origin, direction);
        if (!plane.Raycast(ray, out var distance) || distance < 0f || distance > 4f)
            return false;
        point = ray.GetPoint(distance);
        var local = button.InverseTransformPoint(point);
        // The card's canvas is size x 1000 units across.
        return Mathf.Abs(local.x) <= size.x * 500f && Mathf.Abs(local.y) <= size.y * 500f;
    }

    private void ShowLaser(Vector3 from, Vector3? to)
    {
        if (to is null)
        {
            Props.SetActive(buttonLaser, false);
            return;
        }

        if (buttonLaser is null || buttonLaser == null)
        {
            buttonLaser = Props.Primitive(PrimitiveType.Cube, "PowerWashVR Button Laser", null, Props.Unlit(new Color(0.2f, 0.55f, 1f, 1f)));
            UnityEngine.Object.DontDestroyOnLoad(buttonLaser);
        }

        Props.SetActive(buttonLaser, true);
        var span = to.Value - from;
        var length = span.magnitude;
        if (length < 1e-3f)
            return;
        buttonLaser.transform.SetPositionAndRotation(from + span * 0.5f, Quaternion.LookRotation(span / length));
        buttonLaser.transform.localScale = new Vector3(0.004f, 0.004f, length);
    }

    // ---- Your glove, hanging under the case on a blue string ----
    // Pulled a little (grip it and tug down/away), it opens the game's
    // inventory, where the washer and its skins are changed. It can also be
    // pointed at with the free hand's laser and clicked with the trigger.
    internal const float StringLength = 0.13f;
    private GameObject? glove;
    private GameObject? gloveString;
    private IntPtr gloveFrom;
    private Vector3 gloveFinger = Vector3.down; // wrist -> fingers, in the glove's own space
    private Vector3 glovePosition, gloveVelocity;
    private bool gloveSettled;
    private int gloveHeldBy; // 0 none, 1 left, 2 right
    private bool gloveFired, glovePulled;
    private float nextGloveBuild;

    // Every frame, whatever else runs: the glove is only there while the case
    // is out in play; once the case is put away a pulled glove comes back
    // for next time.
    private void GloveHousekeeping(GameState state)
    {
        var caseOut = held || placed;
        if (caseOut && state.Mode == UiMode.Gameplay && !glovePulled)
            return;
        Props.SetActive(glove, false);
        Props.SetActive(gloveString, false);
        if (buttonLaser is not null && buttonLaser != null && buttonLaser.activeSelf)
            buttonLaser.SetActive(false);
        gloveHeldBy = 0;
        gloveClaimsFree = false;
        if (!caseOut)
        {
            glovePulled = false;
            gloveSettled = false;
        }
    }

    private void CosmeticsButton(PlayerRig rig, GameState state, Controllers controllers, GameInput input, Haptics haptics, Settings settings)
    {
        var visible = model is not null && model != null && !Tutorial.Showing && state.Mode == UiMode.Gameplay && model.activeInHierarchy;
        if (cosmeticsButton is not null)
            Props.SetActive(cosmeticsButton.Root, false);
        if (!visible)
        {
            Props.SetActive(glove, false);
            Props.SetActive(gloveString, false);
            ShowLaser(Vector3.zero, null);
            gloveHeldBy = 0;
            gloveSettled = false;
            gloveClaimsFree = false;
            glovePulled = false;
            return;
        }

        gloveClaimsFree = false;
        EnsureGlove(rig);
        if (glove is null || glove == null)
            return;
        if (glovePulled)
        {
            Props.SetActive(glove, false);
            Props.SetActive(gloveString, false);
            ShowLaser(Vector3.zero, null);
            return;
        }

        Props.SetActive(glove, true);

        // Where the string is tied: under the case.
        var caseTransform = model!.transform;
        var bottom = caseTransform.Find("Bottom");
        var tie = bottom is null
            ? caseTransform.TransformPoint(new Vector3(0f, -0.11f, 0f))
            : caseTransform.TransformPoint(bottom.localPosition);
        if (!gloveSettled)
        {
            glovePosition = tie + Vector3.down * StringLength;
            gloveVelocity = Vector3.zero;
            gloveSettled = true;
        }

        var toWorld = rig.TrackingToWorldRotation;
        Vector3 HandAt(in HandInput hand) => rig.TrackingToWorldPosition + toWorld * (hand.GripPosition + hand.GripRotation * new Vector3(0f, -0.01f, 0.03f));
        var dt = Mathf.Clamp(Time.unscaledDeltaTime, 0.001f, 0.05f);

        // Grabbing: either hand's grip, close to the glove.
        var centre = glovePosition + (glovePosition - tie).normalized * 0.06f;
        if (gloveHeldBy == 0)
        {
            foreach (var left in new[] { true, false })
            {
                // Only the off hand (the one without the washer) pulls it.
                if (left == settings.LeftHanded)
                    continue;
                ref var hand = ref left ? ref controllers.Left : ref controllers.Right;
                if (!hand.Tracked)
                    continue;
                var at = HandAt(hand);
                var near = (at - centre).magnitude < 0.09f;
                if (near)
                {
                    if (left == settings.LeftHanded)
                        input.WasherGripClaimed = true;
                    else
                        gloveClaimsFree = true;
                }

                if (near && hand.Grip > 0.7f)
                {
                    gloveHeldBy = left ? 1 : 2;
                    gloveFired = false;
                    haptics.Pulse(!left, 0.3f, 0.03f);
                    break;
                }
            }
        }

        if (gloveHeldBy != 0)
        {
            ref var hand = ref gloveHeldBy == 1 ? ref controllers.Left : ref controllers.Right;
            if ((gloveHeldBy == 1) == settings.LeftHanded)
                input.WasherGripClaimed = true;
            else
                gloveClaimsFree = true;
            if (!hand.Tracked || hand.Grip < 0.45f)
            {
                gloveHeldBy = 0;
            }
            else
            {
                var at = HandAt(hand);
                var pull = (at - tie).magnitude;
                var previous = glovePosition;
                // Held: the string goes taut, the glove stays on it.
                var from = at - tie;
                glovePosition = tie + (from.sqrMagnitude > 1e-6f ? from.normalized : Vector3.down) * Mathf.Min(pull, StringLength + 0.07f);
                gloveVelocity = (glovePosition - previous) / dt;
                if (pull > StringLength + 0.06f && !gloveFired)
                {
                    // Pulled off: gone until the case next comes out.
                    gloveFired = true;
                    glovePulled = true;
                    Props.SetActive(glove, false);
                    Props.SetActive(gloveString, false);
                    haptics.Pulse(gloveHeldBy == 2, 0.7f, 0.06f);
                    gloveHeldBy = 0;
                    OpenInventory(state);
                }
            }
        }

        if (gloveHeldBy == 0)
        {
            // A pendulum on the string, swinging as the case moves.
            gloveVelocity += Physics.gravity * dt;
            gloveVelocity *= Mathf.Exp(-2.5f * dt);
            glovePosition += gloveVelocity * dt;
            var hang = glovePosition - tie;
            var length = hang.magnitude;
            if (length > StringLength)
            {
                var along = hang / length;
                glovePosition = tie + along * StringLength;
                gloveVelocity -= along * Vector3.Dot(gloveVelocity, along);
            }

            // Far away (the case was swung off): back under it.
            if ((glovePosition - tie).sqrMagnitude > 1f)
                gloveSettled = false;
        }

        // The glove hangs fingers-down along the string, facing as the case does.
        var down = glovePosition - tie;
        down = down.sqrMagnitude > 1e-6f ? down.normalized : Vector3.down;
        var turned = Quaternion.FromToRotation(caseTransform.rotation * gloveFinger, down) * caseTransform.rotation;
        glove.transform.SetPositionAndRotation(glovePosition, turned);

        // The string.
        if (gloveString is null || gloveString == null)
        {
            gloveString = Props.Primitive(PrimitiveType.Cube, "PowerWashVR Glove String", null, Props.Unlit(new Color(0.15f, 0.45f, 0.95f, 1f)));
            UnityEngine.Object.DontDestroyOnLoad(gloveString);
        }

        Props.SetActive(gloveString, true);
        var span = glovePosition - tie;
        var spanLength = span.magnitude;
        if (spanLength > 1e-3f)
        {
            gloveString.transform.SetPositionAndRotation(tie + span * 0.5f, Quaternion.LookRotation(span / spanLength));
            gloveString.transform.localScale = new Vector3(0.004f, 0.004f, spanLength);
        }

        // Pointed at and clicked.
        var pointed = false;
        var pointedAt = Vector3.zero;
        if (Patches.AimValid)
        {
            var ray = new Ray(Patches.AimPosition, Patches.AimRotation * Vector3.forward);
            var toCentre = centre - ray.origin;
            var along = Vector3.Dot(toCentre, ray.direction);
            if (along > 0f && along < 4f && (toCentre - ray.direction * along).magnitude < 0.07f)
            {
                pointed = true;
                pointedAt = ray.GetPoint(along);
            }
        }

        ShowLaser(Patches.AimPosition, pointed ? pointedAt : null);
        if (pointed && input.FreeTrigger.Pressed)
        {
            haptics.Pulse(settings.LeftHanded, 0.6f, 0.05f);
            glovePulled = true;
            OpenInventory(state);
        }

    }

    // Where the glove hangs and where its string is tied, in the held case's
    // own space, for other players (they draw it on their copy of the case).
    // False while it isn't showing (pulled, the case away, a menu up).
    internal bool GlovePose(out Vector3 gloveLocal, out Vector3 tieLocal, out int heldBy)
    {
        gloveLocal = tieLocal = Vector3.zero;
        heldBy = gloveHeldBy;
        var holder = HeldCase;
        if (holder is null || glove is null || glove == null || !glove.activeInHierarchy
            || gloveString is null || gloveString == null || !gloveString.activeInHierarchy)
            return false;
        gloveLocal = holder.InverseTransformPoint(glovePosition);
        var span = gloveString.transform.localScale.z;
        var tie = gloveString.transform.position - gloveString.transform.forward * (span * 0.5f);
        tieLocal = holder.InverseTransformPoint(tie);
        return true;
    }

    // Another player's glove for their case: a copy of a skinned mesh with
    // only the right hand's bones kept (as for your own glove). The fingers'
    // direction in the copy's own space comes back in finger.
    internal static GameObject? CopyHand(SkinnedMeshRenderer source, int layer, out Vector3 finger)
    {
        finger = Vector3.down;
        var bones = source.bones;
        Transform? hand = null;
        var handIndex = -1;
        foreach (var name in new[] { "R_Hand", "Hand_R", "RightHand" })
        {
            for (var index = 0; bones is not null && index < bones.Length && hand is null; index++)
            {
                if (bones[index] is { } bone && bone != null && bone.name == name)
                {
                    hand = bone;
                    handIndex = index;
                }
            }

            if (hand is not null)
                break;
        }

        if (hand is null || bones is null)
            return null;
        var root = new GameObject("PowerWashVR Remote Glove");
        root.layer = layer;
        var inverse = Quaternion.Inverse(hand.rotation);
        var copies = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Transform>(bones.Length);
        var fingers = Vector3.zero;
        var fingerCount = 0;
        for (var index = 0; index < bones.Length; index++)
        {
            var bone = bones[index];
            var copy = new GameObject("b").transform;
            copy.SetParent(root.transform, false);
            if (bone is not null && bone != null && (bone.Pointer == hand.Pointer || bone.IsChildOf(hand)))
            {
                copy.localPosition = inverse * (bone.position - hand.position);
                copy.localRotation = inverse * bone.rotation;
                copy.localScale = Vector3.one;
                if (bone.Pointer != hand.Pointer && bone.name.Contains("Middle", StringComparison.OrdinalIgnoreCase))
                {
                    fingers += copy.localPosition;
                    fingerCount++;
                }
            }
            else
            {
                copy.localScale = Vector3.zero;
            }

            copies[index] = copy;
        }

        finger = fingerCount > 0 && fingers.sqrMagnitude > 1e-6f ? (fingers / fingerCount).normalized : Vector3.forward;
        var skinObject = new GameObject("Glove Mesh");
        skinObject.layer = layer;
        skinObject.transform.SetParent(root.transform, false);
        var skin = skinObject.AddComponent<SkinnedMeshRenderer>();
        skin.sharedMesh = source.sharedMesh;
        skin.sharedMaterials = source.sharedMaterials;
        skin.bones = copies;
        skin.rootBone = copies[handIndex];
        skin.updateWhenOffscreen = true;
        skin.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        return root;
    }

    // A copy of your equipped glove (the first-person right glove): every
    // bone outside the right hand shrunk to nothing, the hand's own bones in
    // the pose they have now.
    private void EnsureGlove(PlayerRig rig)
    {
        var now = Time.unscaledTime;
        if (glove is not null && glove != null && now < nextGloveBuild)
            return;
        nextGloveBuild = now + 1f;
        var source = rig.GloveSkin;
        // The game may replace the glove when its cosmetic changes: found
        // again among the first-person arms.
        if ((source is null || source == null) && rig.ArmsPivot is { } arms && arms != null)
        {
            foreach (var candidate in arms.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (candidate is not null && candidate != null && candidate.sharedMesh is not null
                    && (candidate.name.Contains("glove", StringComparison.OrdinalIgnoreCase) || candidate.name.Contains("hands", StringComparison.OrdinalIgnoreCase)))
                {
                    source = candidate;
                    break;
                }
            }
        }

        if (source is null || source == null || source.sharedMesh is null)
            return;
        // The glove you wear: its mesh and its materials (a cosmetic change
        // swaps either).
        var key = source.sharedMesh.Pointer;
        var materials = source.sharedMaterials;
        for (var index = 0; materials is not null && index < materials.Length; index++)
        {
            if (materials[index] is { } material && material != null)
                key = new IntPtr(key.ToInt64() * 31 + material.Pointer.ToInt64());
        }

        if (source.gameObject.activeInHierarchy == false && glove is not null && glove != null)
            return;
        if (glove is not null && glove != null && key == gloveFrom)
            return;
        try
        {
            var bones = source.bones;
            Transform? hand = null;
            var handIndex = -1;
            foreach (var name in new[] { "R_Hand", "Hand_R", "RightHand", "L_Hand" })
            {
                for (var index = 0; index < bones.Length && hand is null; index++)
                {
                    if (bones[index] is { } bone && bone != null && bone.name == name)
                    {
                        hand = bone;
                        handIndex = index;
                    }
                }

                if (hand is not null)
                    break;
            }

            if (hand is null)
            {
                log.Msg("backpack: no hand bone in the glove; the glove is not hung");
                return;
            }

            if (glove is not null && glove != null)
                UnityEngine.Object.Destroy(glove);
            glove = new GameObject("PowerWashVR Glove");
            UnityEngine.Object.DontDestroyOnLoad(glove);
            var inverse = Quaternion.Inverse(hand.rotation);
            var copies = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Transform>(bones.Length);
            var fingers = Vector3.zero;
            var fingerCount = 0;
            for (var index = 0; index < bones.Length; index++)
            {
                var bone = bones[index];
                var copy = new GameObject("b").transform;
                copy.SetParent(glove.transform, false);
                if (bone is not null && bone != null && (bone.Pointer == hand.Pointer || bone.IsChildOf(hand)))
                {
                    copy.localPosition = inverse * (bone.position - hand.position);
                    copy.localRotation = inverse * bone.rotation;
                    copy.localScale = Vector3.one;
                    if (bone.Pointer != hand.Pointer && bone.name.Contains("Middle", StringComparison.OrdinalIgnoreCase))
                    {
                        fingers += copy.localPosition;
                        fingerCount++;
                    }
                }
                else
                {
                    copy.localScale = Vector3.zero;
                }

                copies[index] = copy;
            }

            gloveFinger = fingerCount > 0 && fingers.sqrMagnitude > 1e-6f ? (fingers / fingerCount).normalized : Vector3.forward;
            var skinObject = new GameObject("Glove Mesh");
            skinObject.transform.SetParent(glove.transform, false);
            var skin = skinObject.AddComponent<SkinnedMeshRenderer>();
            skin.sharedMesh = source.sharedMesh;
            skin.sharedMaterials = source.sharedMaterials;
            skin.bones = copies;
            skin.rootBone = copies[handIndex];
            skin.updateWhenOffscreen = true;
            skin.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            glove.layer = model is not null && model != null ? model.layer : 0;
            skinObject.layer = glove.layer;
            gloveFrom = key;
            gloveSettled = false;
            log.Msg($"backpack: your glove hung under the case (\"{source.name}\", hand bone \"{hand.name}\")");
        }
        catch (Exception exception)
        {
            log.Msg($"backpack: the glove could not be copied ({exception.GetType().Name}: {exception.Message})");
        }
    }

    private void OpenInventory(GameState state)
    {
        try
        {
            var character = state.Character;
            var manager = GameStateManager.HasInstance ? GameStateManager.Instance : null;
            var machine = manager is null || manager == null ? null : manager.StateMachine;
            if (character is null || machine is null)
                return;
            machine.Push(new Il2CppPWS.States.InventoryState(character));
            log.Msg("backpack: washer cosmetics opened");
        }
        catch (Exception exception)
        {
            log.Warning($"backpack: washer cosmetics not opened ({exception.GetType().Name}: {exception.Message})");
        }
    }

    // ---- The shown washer in your chosen skin ----
    private int skinFor = -1;
    private UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationHandle<Material>? skinHandle;

    private void StartSkin(GameState state, PowerWasherData washer)
    {
        skinFor = washer.UniqueId;
        shownSkinName = null;
        skinHandle = null;
        try
        {
            var cosmetics = state.Character?.CosmeticsManager;
            if (cosmetics is null || cosmetics == null)
                return;
            WasherSkinData? skin = null;
            if (!cosmetics.TryGetWasherSkin(washer.UniqueId, out skin) || skin is null || skin == null)
                return;
            shownSkinName = skin.name;
            log.Msg($"backpack: case shows \"{washer.name}\" in skin \"{skin.name}\"");
            var reference = skin.GunMaterial;
            if (reference is null || !reference.RuntimeKeyIsValid())
                return;
            skinHandle = UnityEngine.AddressableAssets.Addressables.LoadAssetAsync<Material>(reference.RuntimeKey);
        }
        catch (Exception exception)
        {
            if (skinLogs++ < 3)
                log.Msg($"backpack: washer skin not loaded ({exception.GetType().Name})");
        }
    }

    private int skinLogs;

    private void PollSkin()
    {
        var handle = skinHandle;
        if (handle is null)
            return;
        try
        {
            if (!handle.IsDone)
                return;
            skinHandle = null;
            var material = handle.Status == UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationStatus.Succeeded ? handle.Result : null;
            if (material is null || material == null || caseWasher is null || caseWasher == null || caseWasherId != skinFor)
                return;
            var plainSkin = models.PlainOf(material);
            var painted = 0;
            foreach (var renderer in caseWasher.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (!renderer.name.StartsWith(NozzleModels.SkinPrefix, StringComparison.Ordinal))
                    continue;
                var materials = renderer.sharedMaterials;
                var first = materials.Length > 0 && materials[0] is not null && materials[0] != null ? materials[0].name : null;
                for (var slot = 0; slot < materials.Length; slot++)
                {
                    if (slot == 0 || (materials[slot] is not null && materials[slot] != null && materials[slot].name == first))
                        materials[slot] = plainSkin;
                }

                renderer.sharedMaterials = materials;
                painted++;
            }

            if (skinLogs++ < 5)
                log.Msg($"backpack: washer skin \"{material.name}\" on {painted} part(s) of the shown washer");
        }
        catch
        {
            skinHandle = null;
        }
    }

    private readonly float[] skinResendAt = { -1f, -1f };
    private int skinSendLogs;

    private void SendSkin(GameState state)
    {
        try
        {
            var character = state.Character;
            var cosmetics = character?.CosmeticsManager;
            if (character is null || character == null || cosmetics is null || cosmetics == null)
                return;
            character.TriggerCosmeticRPC(cosmetics);
            if (skinSendLogs++ < 6)
                log.Msg("backpack: washer skin sent to the other players");
        }
        catch (Exception exception)
        {
            log.Warning($"backpack: washer skin not sent ({exception.GetType().Name}: {exception.Message})");
        }
    }

    private void SendSkinLater(GameState state)
    {
        var now = Time.unscaledTime;
        for (var index = 0; index < skinResendAt.Length; index++)
        {
            if (skinResendAt[index] > 0f && now >= skinResendAt[index])
            {
                skinResendAt[index] = -1f;
                SendSkin(state);
            }
        }
    }

    private void Equip(GameState state, PowerWasherData washer)
    {
        try
        {
            var configuration = state.Configuration;
            if (configuration is null || configuration.IsCurrentPressureGun(washer.UniqueId))
                return;
            configuration.SwitchConfiguration(washer.UniqueId);
            log.Msg($"backpack: switched to washer \"{washer.name}\"");

            // The game's own washer switch puts that washer's chosen skin on;
            // switching here does the same.
            var cosmetics = state.Character?.CosmeticsManager;
            if (cosmetics is not null && cosmetics != null && cosmetics.TryGetWasherSkin(washer.UniqueId, out var skin)
                && skin is not null && skin != null)
            {
                cosmetics.ApplyWasherSkin(skin, true);
                log.Msg($"backpack: skin \"{skin.name}\" put on");
            }

            // Other players: the game only tells them about a skin through its
            // cosmetics message, which ApplyWasherSkin doesn't send. Sent now
            // and twice more, in case the washer switch (its own message)
            // reaches them after it and puts the default skin back.
            SendSkin(state);
            var now = Time.unscaledTime;
            skinResendAt[0] = now + 0.5f;
            skinResendAt[1] = now + 1.5f;
        }
        catch (Exception exception)
        {
            log.Warning($"backpack: washer not switched ({exception.GetType().Name}: {exception.Message})");
        }

        // The case shows the one after it now.
        nextRefresh = 0f;
        caseWasherId = -2;
    }

    // The first game's character carries no backpack: a washer case in the
    // game's yellow and charcoal, with a handle, latches and the current
    // washer shown on its front (the game's own model of it).
    private static GameObject BuildCase(Transform parent)
    {
        var yellow = Props.Lit(new Color(0.96f, 0.72f, 0.08f));
        var charcoal = Props.Lit(new Color(0.13f, 0.14f, 0.16f));
        var steel = Props.Lit(new Color(0.55f, 0.57f, 0.6f));
        var root = new GameObject("Case");
        root.transform.SetParent(parent, false);

        Part(root.transform, "Shell", yellow, new Vector3(0f, 0f, 0f), new Vector3(0.3f, 0.2f, 0.09f));
        // Darker bumpers round the edges.
        Part(root.transform, "Rim Top", charcoal, new Vector3(0f, 0.1f, 0f), new Vector3(0.31f, 0.02f, 0.1f));
        Part(root.transform, "Rim Bottom", charcoal, new Vector3(0f, -0.1f, 0f), new Vector3(0.31f, 0.02f, 0.1f));
        Part(root.transform, "Rim Left", charcoal, new Vector3(-0.15f, 0f, 0f), new Vector3(0.02f, 0.21f, 0.1f));
        Part(root.transform, "Rim Right", charcoal, new Vector3(0.15f, 0f, 0f), new Vector3(0.02f, 0.21f, 0.1f));
        // The lid's seam and the front panel the washer sits on.
        Part(root.transform, "Seam", charcoal, new Vector3(0f, 0f, 0f), new Vector3(0.305f, 0.006f, 0.095f));
        Part(root.transform, "Panel", charcoal, new Vector3(0f, -0.005f, -0.047f), new Vector3(0.25f, 0.15f, 0.004f));
        // Handle on top.
        Part(root.transform, "Handle", charcoal, new Vector3(0f, 0.145f, 0f), new Vector3(0.12f, 0.018f, 0.025f));
        Part(root.transform, "Handle Post L", charcoal, new Vector3(-0.05f, 0.122f, 0f), new Vector3(0.015f, 0.03f, 0.02f));
        Part(root.transform, "Handle Post R", charcoal, new Vector3(0.05f, 0.122f, 0f), new Vector3(0.015f, 0.03f, 0.02f));
        // Latches.
        Part(root.transform, "Latch L", steel, new Vector3(-0.1f, 0.0f, -0.048f), new Vector3(0.025f, 0.03f, 0.008f));
        Part(root.transform, "Latch R", steel, new Vector3(0.1f, 0.0f, -0.048f), new Vector3(0.025f, 0.03f, 0.008f));
        return root;
    }

    private static void Part(Transform parent, string name, Material material, Vector3 position, Vector3 size)
    {
        var part = Props.Primitive(PrimitiveType.Cube, name, parent, material);
        part.transform.localPosition = position;
        part.transform.localScale = size;
    }

    private int caseWasherId = -2;
    private GameObject? caseWasher;
    private PowerWasherData? nextWasher;
    private readonly List<PowerWasherData> owned = new();

    // The washers you own, in the game's order.
    private void RefreshOwned(GameState state)
    {
        owned.Clear();
        var configuration = state.Configuration;
        try
        {
            var all = Resources.FindObjectsOfTypeAll<PowerWasherData>();
            for (var index = 0; all is not null && index < all.Length; index++)
            {
                var washer = all[index];
                if (washer is null || washer == null || owned.Any(known => known.UniqueId == washer.UniqueId))
                    continue;
                bool own;
                try
                {
                    own = configuration is null || configuration.IsOwned(washer);
                }
                catch
                {
                    own = false;
                }

                if (own)
                    owned.Add(washer);
            }
        }
        catch
        {
            // Next refresh.
        }

        owned.Sort((a, b) => a.UniqueId.CompareTo(b.UniqueId));
        foreach (var washer in owned)
            models.Preload(washer);
    }

    // The washer after the one in use (none with only one washer).
    private PowerWasherData? NextWasher(GameState state)
    {
        if (owned.Count < 2)
            return null;
        var currentId = -1;
        try
        {
            currentId = state.Configuration?.CurrentConfiguration?.PressureGun?.UniqueId ?? -1;
        }
        catch
        {
            currentId = -1;
        }

        var at = owned.FindIndex(washer => washer.UniqueId == currentId);
        return owned[(at + 1) % owned.Count];
    }

    // The next washer on the case's front panel, lying across it.
    private void ShowWasherOnCase(GameState state)
    {
        if (model is null || model == null || model.name != "Case" || model.transform.Find("Panel") is null)
            return;
        RefreshOwned(state);
        BaseEquipmentData? gun = nextWasher = NextWasher(state);

        var id = gun is null || gun == null ? -1 : gun.UniqueId;
        if (id == caseWasherId && (id < 0 || (caseWasher is not null && caseWasher != null)))
            return;

        var template = gun is null || gun == null ? null : models.Get(gun);
        if (id >= 0 && template is null)
            return; // still loading: tried again on the next refresh

        caseWasherId = id;
        if (caseWasher is not null && caseWasher != null)
            UnityEngine.Object.Destroy(caseWasher);
        caseWasher = null;
        if (template is null)
            return;

        var holder = new GameObject("Washer");
        holder.transform.SetParent(model.transform, false);
        var copy = UnityEngine.Object.Instantiate(template, holder.transform, false);
        copy.SetActive(true);
        copy.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
        // Fitted to the panel: its length (+Z) across the case.
        var renderers = copy.GetComponentsInChildren<Renderer>(true);
        var bounds = new Bounds();
        var any = false;
        for (var index = 0; renderers is not null && index < renderers.Length; index++)
        {
            var renderer = renderers[index];
            if (renderer is null || renderer == null)
                continue;
            if (!any)
            {
                bounds = renderer.bounds;
                any = true;
            }
            else
            {
                bounds.Encapsulate(renderer.bounds);
            }
        }

        var length = any ? Mathf.Max(bounds.size.x, Mathf.Max(bounds.size.y, bounds.size.z)) : 0f;
        var scale = length > 1e-3f ? 0.22f / length : 1f;
        // On the case's front, lying across it, hung on its hinge (Wobble
        // keeps it there and lets it swing).
        holder.transform.SetParent(rootTransform, false);
        holder.transform.SetLocalPositionAndRotation(nextHinge.RestLocal, nextHinge.Rotation);
        // (Measured under the case model, whose scale is taken back out.)
        caseWasherScale = scale * model.transform.localScale.x;
        holder.transform.localScale = Vector3.one * caseWasherScale * 0.05f;
        nextGrowAt = Time.unscaledTime;
        nextHinge.Measured = -1;
        nextHinge.Reset();
        caseWasher = holder;
        if (gun is not null && gun != null && gun.TryCast<PowerWasherData>() is { } shownWasher)
            StartSkin(state, shownWasher);
    }
}
