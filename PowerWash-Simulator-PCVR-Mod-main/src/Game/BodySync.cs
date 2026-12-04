using System.Linq;
using Il2CppPWS;
using MelonLoader;
using Il2CppMLAPI;
using Il2CppMLAPI.Messaging;
using Il2CppMLAPI.Transports;
using UnityEngine;

namespace PowerWashVR.Game;

// Multiplayer bodies between players who have the mod.
//
// The sender poses its OWN third-person body (the one other players see) in
// the frame's late update: arms reach to where the VR hands are (two-bone IK,
// hand turned like the drawn hand, finger joints copied from the drawn
// fingers), and the hips drop with the head when crouching - physically or
// with the mod's crouch - with the legs bent to keep the feet planted. The
// resulting joint rotations are sent about 15 times a second as a Netcode
// named message. Everyone with the mod applies them to that player's body
// after its animation; players without the mod never see the message.
//
// Netcode only lets clients message the host, so the host relays: this
// works when the host has the mod (VR or not).
internal sealed class BodySync
{
    private const string Channel = "PowerWashVR.Body.8";
    private const float SendInterval = 1f / 15f;
    private const float Timeout = 1f;
    private const byte Version = 10;

    // Set every frame while VR runs: this player's washer is spraying.
    internal static bool Spraying;
    // Set every frame while VR runs: this player's own wash equipment.
    internal static WashEquipment? OwnWasher;

    // Other VR players' jets, by their wash equipment on this machine
    // (relative to their character, so they sit on the body as drawn here).
    internal sealed class Jets
    {
        internal readonly Vector3[] Origin = new Vector3[3];
        internal readonly Vector3[] Direction = new Vector3[3];
        internal int Count;
        internal float Time;
        internal Transform? Root;
    }

    internal static readonly Dictionary<IntPtr, Jets> RemoteJets = new();

    private readonly MelonLogger.Instance log;

    // Canonical joints, the same list on every machine.
    private static readonly string[] Slots = BuildSlots();
    private static readonly Dictionary<string, string[]> Aliases = BuildAliases();

    private static string[] BuildSlots()
    {
        var list = new List<string> { "Hips" };
        foreach (var s in new[] { "L", "R" })
        {
            list.Add($"{s}_UpperArm");
            list.Add($"{s}_LowerArm");
            list.Add($"{s}_Hand");
            foreach (var finger in new[] { "Thumb", "Index", "Middle", "Ring", "Pinky" })
            {
                for (var joint = 1; joint <= 3; joint++)
                    list.Add($"{s}_{finger}0{joint}");
            }

            list.Add($"{s}_UpperLeg");
            list.Add($"{s}_LowerLeg");
            list.Add($"{s}_Foot");
        }

        return list.ToArray();
    }

    private static Dictionary<string, string[]> BuildAliases()
    {
        var aliases = new Dictionary<string, string[]>
        {
            ["Hips"] = new[] { "Hips", "Pelvis", "Hip", "Root_Hips" },
        };
        foreach (var (s, word) in new[] { ("L", "Left"), ("R", "Right") })
        {
            aliases[$"{s}_UpperArm"] = new[] { $"{s}_UpperArm", $"{s}_UpArm", $"{s}_Arm", $"{word}UpperArm", $"{word}Arm" };
            aliases[$"{s}_LowerArm"] = new[] { $"{s}_LowerArm", $"{s}_Forearm", $"{s}_ForeArm", $"{word}LowerArm", $"{word}ForeArm" };
            aliases[$"{s}_Hand"] = new[] { $"{s}_Hand", $"{word}Hand" };
            aliases[$"{s}_UpperLeg"] = new[] { $"{s}_UpperLeg", $"{s}_Thigh", $"{s}_UpLeg", $"{word}UpperLeg", $"{word}UpLeg" };
            aliases[$"{s}_LowerLeg"] = new[] { $"{s}_LowerLeg", $"{s}_Calf", $"{s}_Shin", $"{s}_Leg", $"{word}LowerLeg", $"{word}Leg" };
            aliases[$"{s}_Foot"] = new[] { $"{s}_Foot", $"{s}_Ankle", $"{word}Foot" };
            // The first game's skeleton: L_UpArm1 (twist L_UpArm2), L_Arm1
            // (twists L_Arm2, L_Arm3), L_Leg1, fingers L_Index1..3.
            aliases[$"{s}_UpperArm"] = aliases[$"{s}_UpperArm"].Append($"{s}_UpArm1").ToArray();
            aliases[$"{s}_LowerArm"] = aliases[$"{s}_LowerArm"].Append($"{s}_Arm1").ToArray();
            aliases[$"{s}_LowerLeg"] = aliases[$"{s}_LowerLeg"].Append($"{s}_Leg1").ToArray();
            foreach (var finger in new[] { "Thumb", "Index", "Middle", "Ring", "Pinky" })
            {
                for (var joint = 1; joint <= 3; joint++)
                    aliases[$"{s}_{finger}0{joint}"] = new[] { $"{s}_{finger}0{joint}", $"{s}_{finger}{joint}" };
            }
        }

        return aliases;
    }

    // Any game's name for a joint -> its slot.
    private static readonly Dictionary<string, int> SlotByName = BuildSlotNames();

    private static Dictionary<string, int> BuildSlotNames()
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var slot = 0; slot < Slots.Length; slot++)
        {
            map[Slots[slot]] = slot;
            if (Aliases.TryGetValue(Slots[slot], out var names))
            {
                foreach (var name in names)
                    map.TryAdd(name, slot);
            }
        }

        return map;
    }

    private sealed class Rig
    {
        internal IntPtr Visuals;
        internal readonly Transform?[] Bones = new Transform?[Slots.Length];
        internal Transform? Head;
        internal Transform? Anchor, LeftAttachment, RightAttachment, BackpackBone;
        internal bool Complete;
        // The bind-pose turn from a mirrored right hand to the left hand's
        // bone frame (as the VR hands do it), for a left-handed washer.
        internal bool BindRead, HasMirrorFix;
        internal Quaternion MirrorFix = Quaternion.identity;
        internal Vector3 MirrorNormal = Vector3.right;
        internal Transform? Assembly;
    }

    private sealed class ItemView
    {
        internal int Id = int.MinValue;
        internal readonly PoseTrack Track = new();
        internal Transform? Holder;
        internal bool Seen, Model;
    }

    private sealed class ThrownNozzle
    {
        internal readonly PoseTrack Track = new();
        internal Transform? Holder;
        internal bool Seen, Model, Logged;
    }

    private sealed class Remote
    {
        internal readonly Dictionary<int, ThrownNozzle> Thrown = new();
        internal readonly ItemView[] Items = { new(), new() };
        internal bool Grabbing, GrabRight;
        internal ulong GrabId;
        internal Transform? GrabItem;
        internal float NextGrabLook;
        internal readonly PoseTrack GrabTrack = new();
        internal bool WasherAway;
        internal readonly PoseTrack AwayTrack = new();
        internal readonly Vector3[] JetOrigin = new Vector3[3];
        internal readonly Vector3[] JetDirection = new Vector3[3];
        internal int JetCount;
        internal float JetTime = -10f;
        internal WashEquipment[]? Equipment;
        internal float NextEquipmentLook;
        internal PlayerCharacter? Character;
        internal Rig? Rig;
        internal ulong Mask;
        internal readonly Quaternion[] Target = new Quaternion[Slots.Length];
        internal readonly Quaternion[] Current = new Quaternion[Slots.Length];
        internal Vector3 HipsTarget, HipsCurrent;
        internal bool HasCurrent;
        internal bool WasherLeft;
        internal int Stance, AppliedStance = -1;
        internal float StanceAt;
        internal bool CaseOut, ClipOut;
        internal readonly PoseTrack CaseTrack = new(), ClipTrack = new(), HeldTrack = new(), NozzleTrack = new();
        internal int NozzleId = -1, NozzleShown = -2;
        internal bool NozzleModel, NozzleLogged, NozzleOut;
        internal bool WasherHidden, WasherOff;
        internal readonly List<Renderer> HiddenWasher = new();
        internal readonly List<(Transform Part, Vector3 Scale)> HiddenParts = new();
        internal int HiddenHierarchy = -1;
        internal Transform? NozzleHolder;
        internal int ExtensionId = -1, SoapId = -1, HeldKind;
        internal Transform? ExtensionHolder, SoapHolder;
        internal int ExtensionShown = -2, SoapShown = -2;
        internal bool ExtensionModel, SoapModel;
        internal Vector3 CasePosition, ClipPosition;
        internal Quaternion CaseRotation = Quaternion.identity, ClipRotation = Quaternion.identity;
        internal GameObject? CaseProp, ClipProp;
        internal IntPtr CaseMesh;
        // Their case as they see it: items and the next washer where they hang
        // (sway included), that washer and its skin.
        internal bool CaseDetails;
        internal Vector3 ExtensionLocal, SoapLocal, NextLocal;
        internal Quaternion ExtensionTurn = Quaternion.identity, SoapTurn = Quaternion.identity, NextTurn = Quaternion.identity;
        internal int NextWasherId = -1;
        internal float NextGrow = 1f;
        internal string? NextSkin;
        internal GameObject? NextWasher;
        internal int NextShown = -2;
        internal string? NextSkinShown;
        internal float NextLength;
        internal UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationHandle<Material>? NextSkinLoad;
        internal SkinnedMeshRenderer? PackSkin;
        internal Transform? PackBone;
        internal bool PackCentred;
        internal float LastPacket = -10f;
        internal bool HoldKnown;
        internal Vector3 HoldRightPosition;
        internal Quaternion HoldRight = Quaternion.identity;
        // Where this mod last put the washer (to tell when the game has
        // copied it back onto the right hand since).
        internal Vector3 SetPosition;
        internal Quaternion SetRotation = Quaternion.identity;
        internal bool HasSet, HoldLogged;
        // Each hand's turn on their body (left, right), sent by newer builds:
        // bit 0 left, bit 1 right.
        internal int HandTurnKnown;
        internal readonly Quaternion[] HandTurnTarget = { Quaternion.identity, Quaternion.identity };
        internal readonly Quaternion[] HandTurn = { Quaternion.identity, Quaternion.identity };
        internal readonly bool[] HandTurnSet = new bool[2];
        // Their backpack's turn inside their case, as they see it.
        internal bool PackTurnKnown;
        internal Quaternion PackTurn = Quaternion.identity;
        internal Quaternion PackTurnShown = Quaternion.identity;
        internal bool PackTurnLogged, PackTurnApplied;
        internal bool RollKnown;
        internal float Roll;
        // Their glove on its string under the case (newer builds send it).
        internal bool GloveKnown;
        internal Vector3 GloveLocal, TieLocal;
        internal GameObject? Glove, GloveString;
        internal Vector3 GloveFinger = Vector3.down;
        internal float NextGloveBuild;
        internal bool GloveLogged;
        internal int GloveHand;
        internal Vector3 GloveShown;
        internal bool GloveShownSet;
        internal int GloveShownFrame = -1;
        internal Vector3 GloveVelocity;
        internal IntPtr GloveKey;
        internal bool NozzleTurnKnown;
        internal Quaternion NozzleTurn = Quaternion.identity;
        internal int PackCentreAfter;
    }

    // Just before drawing (after every late update, the game's included):
    // the washer's grip is read from where the game put it in the right hand,
    // and for a left-handed player it is mirrored into the left hand - across
    // the body, with the bind pose's turn between the two hands' bone frames
    // (the same mirror the VR hands use), so it sits in the left palm the way
    // it sits in the right. A player who put the washer away has it hidden.
    internal void BeforeRender()
    {
        foreach (var (_, remote) in remotes)
        {
            var rig = remote.Rig;
            if (rig is null || Time.unscaledTime - remote.LastPacket > Timeout)
                continue;
            try
            {
                // The hands again, in case anything turned them after the
                // late update (the washer and the case follow the hand).
                TurnHands(remote, rig, 0f, false);
                Diag.Trace("sync: hide washer");
                HideWasher(remote, rig);
                Diag.Trace("sync: place washer");
                PlaceWasher(remote, rig);
                StraightenWashers(remote);
                PlaceGrabbed(remote, rig);
                Diag.Trace("sync: render props");
                // Carried things on the hands as they are drawn (after every
                // late update).
                if (remote.Character is not null && remote.Character != null)
                    ShowProps(remote, rig);
            }
            catch
            {
                // Next frame.
            }
        }
    }

    private void PlaceWasher(Remote remote, Rig rig)
    {
        var anchor = rig.Anchor;
        var rightHand = rig.Bones[RightHandSlot];
        var leftHand = rig.Bones[LeftHandSlot];
        if (anchor is null || anchor == null || rightHand is null || rightHand == null)
            return;

        var position = anchor.position;
        var rotation = anchor.rotation;
        // Moved since this mod last placed it (or never placed): that is the
        // game's own right-hand grip, this frame.
        var gameMoved = !remote.HasSet || (position - remote.SetPosition).sqrMagnitude > 1e-8f
            || Mathf.Abs(Quaternion.Dot(rotation, remote.SetRotation)) < 0.999999f;
        if (gameMoved)
        {
            var inverse = Quaternion.Inverse(rightHand.rotation);
            remote.HoldRight = inverse * rotation;
            remote.HoldRightPosition = inverse * (position - rightHand.position);
            remote.HoldKnown = true;
            remote.HasSet = false;
            if (!remote.HoldLogged)
            {
                remote.HoldLogged = true;
                log.Msg($"body sync: washer grip read from the game ({remote.HoldRightPosition.magnitude:0.000} m from the right hand)");
            }
        }

        if (remote.WasherAway)
        {
            // Out of their hands: the washer itself where they have it.
            rig.Assembly ??= anchor.Find("PowerWasher_Assembly") ?? anchor.Find("PowerWasher_Assembly Third Person");
            var assembly = rig.Assembly;
            remote.AwayTrack.Sample(Time.unscaledTime, out var target, out var targetRotation);
            if (assembly is not null && assembly != null && assembly.parent is not null && assembly.parent.Pointer == anchor.Pointer)
            {
                assembly.GetLocalPositionAndRotation(out var local, out var localRotation);
                var anchorRotation = targetRotation * Quaternion.Inverse(localRotation);
                anchor.SetPositionAndRotation(target - anchorRotation * Vector3.Scale(local, anchor.lossyScale), anchorRotation);
            }
            else
            {
                anchor.SetPositionAndRotation(target, targetRotation);
            }

            remote.SetPosition = anchor.position;
            remote.SetRotation = anchor.rotation;
            remote.HasSet = true;
            return;
        }

        if (!remote.WasherLeft || !remote.HoldKnown || leftHand is null || leftHand == null)
            return;

        EnsureMirror(rig);
        Quaternion turn;
        Vector3 offset;
        if (rig.HasMirrorFix)
        {
            var frame = leftHand.rotation * Quaternion.Inverse(rig.MirrorFix);
            turn = frame * MathUtil.Mirror(remote.HoldRight, rig.MirrorNormal);
            offset = frame * Reflect(remote.HoldRightPosition, rig.MirrorNormal);
        }
        else
        {
            // No bind pose: the attachment points' frames, mirrored on X.
            turn = leftHand.rotation * MathUtil.Mirror(remote.HoldRight, Vector3.right);
            offset = leftHand.rotation * MathUtil.MirrorX(remote.HoldRightPosition);
        }

        var placed = leftHand.position + offset;
        anchor.SetPositionAndRotation(placed, turn);
        remote.SetPosition = anchor.position;
        remote.SetRotation = anchor.rotation;
        remote.HasSet = true;
    }

    private static Vector3 Reflect(Vector3 v, Vector3 n) => v - 2f * Vector3.Dot(v, n) * n;

    // The bind pose of the two hand bones, from the body's skinned mesh.
    private static void EnsureMirror(Rig rig)
    {
        if (rig.BindRead)
            return;
        rig.BindRead = true;
        var right = rig.Bones[RightHandSlot];
        var left = rig.Bones[LeftHandSlot];
        if (right is null || left is null)
            return;
        try
        {
            var root = right.root;
            var meshes = root.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (var index = 0; meshes is not null && index < meshes.Length; index++)
            {
                var mesh = meshes[index];
                var bones = mesh is null || mesh == null ? null : mesh.bones;
                var shared = mesh is null || mesh == null ? null : mesh.sharedMesh;
                if (bones is null || shared is null || shared == null)
                    continue;
                int r = -1, l = -1;
                for (var bone = 0; bone < bones.Length; bone++)
                {
                    var node = bones[bone];
                    if (node is null || node == null)
                        continue;
                    if (node.Pointer == right.Pointer)
                        r = bone;
                    else if (node.Pointer == left.Pointer)
                        l = bone;
                }

                var poses = shared.bindposes;
                if (r < 0 || l < 0 || poses is null || r >= poses.Length || l >= poses.Length)
                    continue;
                var rightBind = poses[r].inverse;
                var leftBind = poses[l].inverse;
                var normal = rightBind.MultiplyPoint3x4(Vector3.zero) - leftBind.MultiplyPoint3x4(Vector3.zero);
                if (normal.sqrMagnitude < 1e-6f)
                    continue;
                normal.Normalize();
                rig.MirrorNormal = normal;
                rig.MirrorFix = Quaternion.Inverse(MathUtil.Mirror(rightBind.rotation, normal)) * leftBind.rotation;
                rig.HasMirrorFix = true;
                return;
            }
        }
        catch
        {
            // Mirrored on the attachment frames instead.
        }
    }

    // The washer of a player who put it away (the case or clipboard out),
    // hidden on this machine; looked over again when the washer is rebuilt
    // (a nozzle swap).
    private static void HideWasher(Remote remote, Rig rig)
    {
        var anchor = rig.Anchor;
        if (anchor is null || anchor == null)
            return;
        if (remote.WasherHidden)
        {
            var size = anchor.hierarchyCount;
            if (!remote.WasherOff || size != remote.HiddenHierarchy)
            {
                remote.HiddenHierarchy = size;
                remote.WasherOff = true;
                remote.HiddenWasher.RemoveAll(renderer => renderer is null || renderer == null);
                remote.HiddenParts.RemoveAll(entry => entry.Part is null || entry.Part == null);
                for (var child = 0; child < anchor.childCount; child++)
                {
                    var part = anchor.GetChild(child);
                    if (part is null || part == null || remote.HiddenParts.Any(entry => entry.Part.Pointer == part.Pointer))
                        continue;
                    remote.HiddenParts.Add((part, part.localScale));
                }

                var renderers = anchor.GetComponentsInChildren<Renderer>(true);
                for (var index = 0; renderers is not null && index < renderers.Length; index++)
                {
                    var renderer = renderers[index];
                    if (renderer is null || renderer == null || renderer.forceRenderingOff)
                        continue;
                    remote.HiddenWasher.Add(renderer);
                }
            }

            // Held every frame, after the game's own late update; the pieces
            // are shrunk to nothing too (the game's item wheel shows the
            // washer again otherwise).
            for (var index = 0; index < remote.HiddenWasher.Count; index++)
            {
                var renderer = remote.HiddenWasher[index];
                if (renderer is not null && renderer != null && !renderer.forceRenderingOff)
                    renderer.forceRenderingOff = true;
            }

            foreach (var (part, _) in remote.HiddenParts)
            {
                if (part is not null && part != null && part.localScale != Vector3.zero)
                    part.localScale = Vector3.zero;
            }
        }
        else if (remote.WasherOff)
        {
            ShowWasher(remote);
        }
    }

    private static void ShowWasher(Remote remote)
    {
        foreach (var renderer in remote.HiddenWasher)
        {
            if (renderer is not null && renderer != null)
                renderer.forceRenderingOff = false;
        }

        remote.HiddenWasher.Clear();
        foreach (var (part, scale) in remote.HiddenParts)
        {
            if (part is not null && part != null)
                part.localScale = scale;
        }

        remote.HiddenParts.Clear();
        remote.WasherOff = false;
        remote.HiddenHierarchy = -1;
    }

    private static readonly int RightHandSlot = Array.IndexOf(Slots, "R_Hand");
    private static readonly int LeftHandSlot = Array.IndexOf(Slots, "L_Hand");

    // Two received poses and when they came: shown a packet interval behind,
    // moving smoothly between them (a little past the newest when late).
    private sealed class PoseTrack
    {
        private Vector3 fromPosition, toPosition;
        private Quaternion fromRotation = Quaternion.identity, toRotation = Quaternion.identity;
        private float fromTime, toTime;
        private int count;
        internal int Side = -1;

        internal void Reset() => count = 0;

        internal void Push(Vector3 position, Quaternion rotation, float time)
        {
            if (count == 0)
            {
                fromPosition = toPosition = position;
                fromRotation = toRotation = rotation;
                fromTime = time - SendInterval;
                toTime = time;
                count = 1;
                return;
            }

            fromPosition = toPosition;
            fromRotation = toRotation;
            fromTime = toTime;
            toPosition = position;
            toRotation = rotation;
            toTime = time;
            count = 2;
        }

        internal void Sample(float now, out Vector3 position, out Quaternion rotation)
        {
            var span = Mathf.Max(0.01f, toTime - fromTime);
            var shown = now - span;
            var t = Mathf.Clamp((shown - fromTime) / span, 0f, 1.3f);
            position = Vector3.LerpUnclamped(fromPosition, toPosition, t);
            rotation = Quaternion.SlerpUnclamped(fromRotation, toRotation, t);
        }
    }

    // The extension and soap nozzle on the case's sides, or in the hand.
    private NozzleModels? models;
    private readonly Dictionary<int, BaseEquipmentData> equipment = new();
    private float nextEquipmentScan;

    private void ShowCaseItems(Remote remote, Transform caseRoot, Transform root)
    {
        remote.ExtensionHolder = Item(remote.ExtensionHolder, caseRoot, "Extension");
        remote.SoapHolder = Item(remote.SoapHolder, caseRoot, "Soap");
        Model(remote.ExtensionHolder, remote.ExtensionId, ref remote.ExtensionShown, ref remote.ExtensionModel, false);
        Model(remote.SoapHolder, remote.SoapId, ref remote.SoapShown, ref remote.SoapModel, true);

        // The items in their hands are shown on their own (ShowItems).
        if (remote.CaseDetails)
        {
            remote.ExtensionHolder?.SetLocalPositionAndRotation(remote.ExtensionLocal, remote.ExtensionTurn);
            remote.SoapHolder?.SetLocalPositionAndRotation(remote.SoapLocal, remote.SoapTurn);
        }
        else
        {
            foreach (var (holder, local) in new[] { (remote.ExtensionHolder, Backpack.ExtensionLocal), (remote.SoapHolder, Backpack.SoapLocal) })
            {
                if (holder is not null)
                    holder.SetLocalPositionAndRotation(local, Backpack.PropLocalRotation);
            }
        }

        ShowCaseWasher(remote, caseRoot);
    }

    private static Transform Item(Transform? holder, Transform parent, string name)
    {
        if (holder is not null && holder != null)
            return holder;
        var created = new GameObject($"PowerWashVR Remote {name}").transform;
        created.SetParent(parent, false);
        return created;
    }

    private void Model(Transform holder, int id, ref int shown, ref bool hasModel, bool soap)
    {
        if (id != shown)
        {
            shown = id;
            hasModel = false;
            for (var child = holder.childCount - 1; child >= 0; child--)
                UnityEngine.Object.Destroy(holder.GetChild(child).gameObject);
            if (id == -1)
                return;
        }

        if (hasModel || id == -1)
            return;
        var data = Equipment(id);
        if (data is null)
            return;
        models ??= new NozzleModels(log, 1.5f);
        var template = models.Get(data);
        if (template is null)
            return;
        for (var child = holder.childCount - 1; child >= 0; child--)
            UnityEngine.Object.Destroy(holder.GetChild(child).gameObject);
        var copy = UnityEngine.Object.Instantiate(template, holder, false);
        copy.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
        copy.SetActive(true);
        hasModel = true;
    }

    // With modded players around, every nozzle and extension model is loaded
    // ahead (once per level, one a frame), so what they hold, throw or put on
    // their case shows at once.
    private int preloadedScene = int.MinValue;

    private void PreloadModels()
    {
        models ??= new NozzleModels(log, 1.5f);
        nozzleModels ??= new NozzleModels(log);
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
        if (scene != preloadedScene)
        {
            preloadedScene = scene;
            nextEquipmentScan = 0f;
            Equipment(int.MinValue);
            var count = 0;
            foreach (var (_, data) in equipment)
            {
                if (data is null || data == null)
                    continue;
                if (data.TryCast<NozzleData>() is not null)
                {
                    nozzleModels.Preload(data);
                    models.Preload(data);
                    count++;
                }
                else if (data.TryCast<ExtensionData>() is not null || data.TryCast<PowerWasherData>() is not null)
                {
                    models.Preload(data);
                    count++;
                }
            }

            log.Msg($"body sync: {count} nozzle/extension model(s) queued to load for other players");
        }

        models.Tick();
        nozzleModels.Tick();
    }

    private BaseEquipmentData? Equipment(int id)
    {
        if (equipment.TryGetValue(id, out var known) && known != null)
            return known;
        if (Time.unscaledTime < nextEquipmentScan)
            return null;
        nextEquipmentScan = Time.unscaledTime + 5f;
        try
        {
            var all = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<BaseEquipmentData>());
            for (var index = 0; all is not null && index < all.Length; index++)
            {
                var data = all[index]?.TryCast<BaseEquipmentData>();
                if (data is not null && data != null)
                    equipment[data.UniqueId] = data;
            }
        }
        catch
        {
            // Next scan.
        }

        return equipment.TryGetValue(id, out var found) ? found : null;
    }

    private readonly Dictionary<ulong, Remote> remotes = new();
    private Rig? own;
    private float nextSend;
    private float nextScan;
    private IntPtr registeredFor;
    private static BodySync? instance;
    private static CustomMessagingManager.HandleNamedMessageDelegate? handler;
    private int sent, received, relayed;
    private float nextStats;
    private bool ownLogged, firstSendLogged;
    private readonly HashSet<ulong> announced = new();
    private readonly List<(string Name, Quaternion Local)> fingerBuffer = new();
    private readonly byte[] buffer = new byte[8 + 8 + 8 + 6 + Slots.Length * 8 + 512];
    private float standingEye = 1.5f;
    private int recentersSeen = -1;
    private int ownStance = -1;
    private float ownStanceAt;
    private Backpack? backpack;
    private Belt? belt;
    private PowerWashVR.Input.Controllers? controllers;
    private int stanceLogs;

    internal BodySync(MelonLogger.Instance log)
    {
        this.log = log;
        instance = this;
    }

    // Every frame (VR or not): keeps the message handler registered and
    // applies other players' bodies.
    internal void ApplyRemotes()
    {
        var now = Time.unscaledTime;
        var manager = Manager();
        if (manager is null)
        {
            // Not in a session: the next one (a new lobby in the same run
            // restarts the same network manager with new messaging) is
            // registered from scratch.
            if (remotes.Count > 0)
                ClearRemotes();
            inbox.Clear();
            RemoteJets.Clear();
            RemoteWashers.Clear();
            RemoteNozzleTurn.Clear();
            registered = false;
            return;
        }

        Register(manager);
        Drain();
        if (remotes.Count == 0)
            return;
        Diag.Trace("sync: preload");
        PreloadModels();

        if (now >= nextScan)
        {
            nextScan = now + 2f;
            Diag.Trace("sync: find characters");
            FindCharacters();
        }

        var dt = Time.unscaledDeltaTime;
        var t = 1f - Mathf.Exp(-dt * 18f);
        foreach (var (_, remote) in remotes)
        {
            if (remote.Character is null || remote.Character == null)
                continue;
            if (now - remote.LastPacket > Timeout)
            {
                // Gone quiet: back to what the game shows.
                if (remote.AppliedStance > 0)
                    SetStance(remote.Character, 0);
                remote.AppliedStance = -1;
                Props.SetActive(remote.CaseProp, false);
                Props.SetActive(remote.ClipProp, false);
                HideGlove(remote);
                if (remote.NozzleHolder is not null && remote.NozzleHolder != null)
                    remote.NozzleHolder.gameObject.SetActive(false);
                if (remote.Rig?.BackpackBone is { } back && back != null)
                    back.localScale = Vector3.one;
                if (remote.WasherOff)
                    ShowWasher(remote);
                HideThrown(remote);
                HideItems(remote);
                // Their washer back to the game's own aiming.
                if (remote.Equipment is not null)
                {
                    foreach (var equipment in remote.Equipment)
                    {
                        if (equipment is not null)
                            RemoteWashers.Remove(equipment.Pointer);
                    }

                    remote.Equipment = null;
                }
                VrCharacters.Remove(remote.Character.Pointer);
                continue;
            }
            VrCharacters.Add(remote.Character.Pointer);
            var rig = remote.Rig;
            if (rig is null || !Fresh(rig, remote.Character))
            {
                if (remote.WasherOff)
                    ShowWasher(remote);
                remote.HasSet = false;
                Diag.Trace("sync: resolve");
                remote.Rig = rig = Resolve(remote.Character);
                if (rig is null)
                    continue;
            }

            Diag.Trace("sync: bones");
            for (var slot = 0; slot < Slots.Length; slot++)
            {
                if ((remote.Mask & (1UL << slot)) == 0)
                    continue;
                var bone = rig.Bones[slot];
                if (bone is null || bone == null)
                    continue;
                remote.Current[slot] = remote.HasCurrent ? Quaternion.Slerp(remote.Current[slot], remote.Target[slot], t) : remote.Target[slot];
                bone.localRotation = remote.Current[slot];
            }

            Diag.Trace("sync: hand turns");
            TurnHands(remote, rig, t, true);

            // Crouching: the game's own crouch (or lying) animation, set on
            // this machine only.
            // (Held every frame: the game's own network update would stand
            // them up again.)
            if (remote.Stance != remote.AppliedStance && remote.AppliedStance >= 0 && stanceLogs++ < 20)
                log.Msg($"body sync: player {remote.Character.OwnerClientId} shown {(Il2CppPWS.BaseInput.CharacterCrouchState)remote.Stance}");
            Diag.Trace("sync: stance");
            SetStance(remote.Character, remote.Stance);
            remote.AppliedStance = remote.Stance;
            remote.StanceAt = now;

            Diag.Trace("sync: props");
            ShowProps(remote, rig);
            ShareJets(remote);

            // The washer's hand (and hiding it) is done just before drawing.
            remote.HasCurrent = true;
        }
    }

    private bool jetsLogged;
    private int jetSendLogs;
    private float nextJetSendLog;

    // Their jets handed to the wash patch for their washer on this machine.
    // Another VR player's washer(s) on this machine, by wash equipment: the
    // nozzles are held straight on the washer and the spray goes straight out
    // of it (Patches.StraightenWasher), sprayng or not.
    internal static readonly HashSet<IntPtr> RemoteWashers = new();

    // Their nozzle mount's turn on the washer, by wash equipment (newer builds send it).
    internal static readonly Dictionary<IntPtr, Quaternion> RemoteNozzleTurn = new();
    private Quaternion sentNozzleTurn = new(0f, 0f, 0f, 0f);
    private int nozzleTurnLogs;

    // Other players sending VR bodies right now (by character). Only these
    // are touched; everyone else is drawn exactly as the game draws them.
    internal static readonly HashSet<IntPtr> VrCharacters = new();

    private void FindWashers(Remote remote)
    {
        var character = remote.Character!;
        var now = Time.unscaledTime;
        if (remote.Equipment is not null && now < remote.NextEquipmentLook)
            return;
        remote.NextEquipmentLook = now + 2f;
        Patches.EnsureRaycastPatch(log);
        if (remote.Equipment is not null)
        {
            foreach (var old in remote.Equipment)
            {
                if (old is not null)
                {
                    RemoteJets.Remove(old.Pointer);
                    RemoteWashers.Remove(old.Pointer);
                }
            }
        }

        remote.Equipment = character.GetComponentsInChildren<WashEquipment>(true)?.ToArray();
        if (remote.Equipment is null)
            return;
        foreach (var equipment in remote.Equipment)
        {
            if (equipment is not null && equipment != null)
                RemoteWashers.Add(equipment.Pointer);
        }

        if (!jetsLogged)
        {
            jetsLogged = true;
            log.Msg($"body sync: player {character.OwnerClientId}'s washer found ({remote.Equipment.Length} wash equipment); its spray goes straight out of it");
            // Where the nozzle hangs (evidence if it still trails the washer).
            try
            {
                var first = remote.Equipment.Length > 0 ? remote.Equipment[0] : null;
                var anchor = first?.m_nozzleRaycasters is { Length: > 0 } raycasters ? raycasters[0]?.NozzleAnchor : null;
                if (anchor is not null && anchor != null)
                {
                    var chain = new List<string>();
                    for (var node = anchor.transform; node is not null && node != null && chain.Count < 10; node = node.parent)
                        chain.Add(node.name);
                    log.Msg($"body sync: their nozzle hangs at {string.Join(" < ", chain)}");
                }
            }
            catch
            {
            }
        }
    }

    // Just before drawing, after their hand and washer are placed: nozzles
    // and spray effect straight on the washer, so nothing trails it.
    private static void StraightenWashers(Remote remote)
    {
        if (remote.Equipment is null)
            return;
        foreach (var equipment in remote.Equipment)
        {
            if (equipment is not null && equipment != null)
            {
                Patches.StraightenWasher(equipment, false);
                Patches.AttachSplashes(equipment);
            }
        }
    }

    private void ShareJets(Remote remote)
    {
        var character = remote.Character!;
        var now = Time.unscaledTime;
        FindWashers(remote);
        if (remote.Equipment is not null)
        {
            foreach (var equipment in remote.Equipment)
            {
                if (equipment is null || equipment == null)
                    continue;
                if (remote.NozzleTurnKnown)
                    RemoteNozzleTurn[equipment.Pointer] = remote.NozzleTurn;
                else
                    RemoteNozzleTurn.Remove(equipment.Pointer);
            }
        }
        if (remote.JetCount == 0 || now - remote.JetTime > 0.4f)
            return;
        if (remote.Equipment is null)
            return;
        foreach (var equipment in remote.Equipment)
        {
            if (equipment is null || equipment == null)
                continue;
            if (!RemoteJets.TryGetValue(equipment.Pointer, out var jets))
                RemoteJets[equipment.Pointer] = jets = new Jets();
            jets.Count = remote.JetCount;
            jets.Time = remote.JetTime;
            jets.Root = character.transform;
            Array.Copy(remote.JetOrigin, jets.Origin, 3);
            Array.Copy(remote.JetDirection, jets.Direction, 3);
        }
    }

    // Late update while VR runs: pose the local player's own body and send it.
    // Set from the settings: the VR washer is in the left hand.
    internal bool WasherLeft;
    // Set every frame: the VR washer is put away or switched off.
    internal bool WasherHidden;
    // Set every frame: Physical Washer, no hand holds it (on the belt or in
    // the air); its world pose is sent.
    internal bool WasherAway;

    internal void SendOwn(PlayerRig rig, GameState state, Hands hands, Backpack pack, Belt beltIn, PowerWashVR.Input.Controllers controllers)
    {
        backpack = pack;
        belt = beltIn;
        this.controllers = controllers;
        var manager = Manager();
        var character = state.Character;
        if (manager is null || character is null || character == null || state.Mode == UiMode.Menu || !rig.HasPose)
            return;
        if (!manager.IsServer && !manager.IsConnectedClient)
            return;

        var now = Time.unscaledTime;
        if (now < nextSend)
            return;
        nextSend = now + SendInterval;

        // Nobody else in the session: nothing to send.
        var targets = Targets(manager);
        if (targets is not null && targets.Count == 0)
            return;
        if (targets is null && !OthersPresent())
            return;

        if (own is null || !Fresh(own, character))
        {
            own = Resolve(character);
            if (own is null)
                return;
            AlwaysAnimate(character);
            if (!ownLogged)
            {
                ownLogged = true;
                LogSkeleton(character);
            }
        }

        try
        {
            Pose(own, character, rig, hands);
            var length = Write(own, manager.LocalClientId, character);
            Send(manager, targets, length);
            sent++;
            if (!firstSendLogged)
            {
                firstSendLogged = true;
                log.Msg($"body sync: sending this player's arms, fingers and crouch ({length} bytes, {1f / SendInterval:0}/s) to "
                    + (targets is null ? "the host" : $"client(s) {string.Join(", ", targets)}"));
            }
        }
        catch (Exception exception)
        {
            if (sent < 3)
                log.Warning($"body sync: send failed ({exception.GetType().Name}: {exception.Message})");
            sent++;
        }

        if (now >= nextStats)
        {
            nextStats = now + 60f;
            if (sent + received > 0)
                log.Msg($"body sync: {sent} sent, {received} received, {relayed} relayed, {remotes.Count} modded player(s) seen");
        }
    }

    private static NetworkManager? Manager()
    {
        try
        {
            var manager = NetworkManager.Singleton;
            return manager is not null && manager != null && manager.IsListening ? manager : null;
        }
        catch
        {
            return null;
        }
    }

    // Everything shown for other players is put back before they are forgotten.
    private void ClearRemotes()
    {
        foreach (var (_, remote) in remotes)
        {
            try
            {
                if (remote.WasherOff)
                    ShowWasher(remote);
                HideThrown(remote);
                HideItems(remote);
                Props.SetActive(remote.CaseProp, false);
                Props.SetActive(remote.ClipProp, false);
                HideGlove(remote);
                if (remote.NozzleHolder is not null && remote.NozzleHolder != null)
                    remote.NozzleHolder.gameObject.SetActive(false);
            }
            catch
            {
                // The objects may be gone with the old session.
            }
        }

        remotes.Clear();
        VrCharacters.Clear();
    }

    // MLAPI (the first game's networking) keeps one static message registry.
    private bool registered;
    private IntPtr registeredManager;

    private void Register(NetworkManager manager)
    {
        if (registered && registeredManager == manager.Pointer)
            return;
        try
        {
            handler ??= Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<CustomMessagingManager.HandleNamedMessageDelegate>(
                new Action<ulong, Il2CppSystem.IO.Stream>(OnMessage));
            try { CustomMessagingManager.UnregisterNamedMessageHandler(Channel); } catch { }
            CustomMessagingManager.RegisterNamedMessageHandler(Channel, handler);
            registered = true;
            registeredManager = manager.Pointer;
            ClearRemotes();
            announced.Clear();
            own = null;
            nextPeerScan = 0f;
            log.Msg($"body sync: listening for other modded players ({(manager.IsServer ? "host, relaying" : "client")})");
        }
        catch (Exception exception)
        {
            registered = true;
            registeredManager = manager.Pointer;
            log.Warning($"body sync: not available ({exception.GetType().Name}: {exception.Message})");
        }
    }

    // Everyone but this machine (host), or null for "the host" (client).
    // The other players are the owners of the other player characters,
    // looked up every two seconds.
    private readonly List<ulong> peers = new();
    private float nextPeerScan;

    private List<ulong>? Targets(NetworkManager manager)
    {
        if (!manager.IsServer)
            return null;
        if (Time.unscaledTime >= nextPeerScan)
        {
            nextPeerScan = Time.unscaledTime + 2f;
            peers.Clear();
            try
            {
                var all = UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<PlayerCharacter>());
                for (var index = 0; all is not null && index < all.Length; index++)
                {
                    var character = all[index]?.TryCast<PlayerCharacter>();
                    if (character is null || character == null || character.IsOwner || !(character.NetworkObject is { } spawned && spawned != null && spawned.IsSpawned)
                        || !character.gameObject.activeInHierarchy)
                        continue;
                    var id = character.OwnerClientId;
                    if (id != manager.LocalClientId && !peers.Contains(id))
                        peers.Add(id);
                }
            }
            catch
            {
                // Next scan.
            }
        }

        return peers;
    }

    // A client sends only while another player character exists.
    private float nextOthersCheck;
    private bool othersPresent;

    private bool OthersPresent()
    {
        if (Time.unscaledTime < nextOthersCheck)
            return othersPresent;
        nextOthersCheck = Time.unscaledTime + 2f;
        try
        {
            var all = UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<PlayerCharacter>());
            var others = 0;
            for (var index = 0; all is not null && index < all.Length; index++)
            {
                var character = all[index]?.TryCast<PlayerCharacter>();
                if (character is not null && character != null && !character.IsOwner && (character.NetworkObject is { } spawned && spawned != null && spawned.IsSpawned)
                    && character.gameObject.activeInHierarchy)
                    others++;
            }

            othersPresent = others > 0;
        }
        catch
        {
            othersPresent = false;
        }

        return othersPresent;
    }

    private void Send(NetworkManager manager, List<ulong>? targets, int length)
    {
        var data = new byte[length];
        Array.Copy(buffer, data, length);
        if (targets is null)
            SendTo(manager.ServerClientId, data);
        else
        {
            foreach (var id in targets)
                SendTo(id, data);
        }
    }

    private static void SendTo(ulong client, byte[] data)
    {
        var bytes = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<byte>(data.Length);
        for (var index = 0; index < data.Length; index++)
            bytes[index] = data[index];
        var stream = new Il2CppSystem.IO.MemoryStream(bytes);
        try
        {
            CustomMessagingManager.SendNamedMessage(Channel, client, stream, NetworkChannel.UnreliableRpc);
        }
        finally
        {
            stream.Dispose();
        }
    }

    // The game's network code calls this as a packet arrives: the bytes are
    // only copied out here, and looked at in this mod's own late update.
    private static readonly Queue<(ulong Sender, byte[] Bytes)> inbox = new();

    private static void OnMessage(ulong sender, Il2CppSystem.IO.Stream stream)
    {
        try
        {
            Diag.Trace("sync: message in");
            if (stream is null)
                return;
            var bytes = new byte[2048];
            var got = 0;
            while (got < bytes.Length)
            {
                var value = stream.ReadByte();
                if (value < 0)
                    break;
                bytes[got++] = (byte)value;
            }

            if (Diag.Tracing)
                Diag.Trace($"sync: {got} byte(s) copied");
            if (got >= 24 && inbox.Count < 64)
            {
                Array.Resize(ref bytes, got);
                inbox.Enqueue((sender, bytes));
            }
        }
        catch
        {
            // A bad packet is dropped.
        }
    }

    private void Drain()
    {
        while (inbox.Count > 0)
        {
            var (sender, bytes) = inbox.Dequeue();
            try
            {
                Diag.Trace("sync: packet");
                Receive(sender, bytes);
            }
            catch (Exception exception)
            {
                if (dropLogs++ < 5)
                    log.Warning($"body sync: a packet was dropped ({exception.GetType().Name}: {exception.Message})");
            }
        }
    }

    private int dropLogs;

    // Senders already reported as running a different build, so the warning shows once per player.
    private readonly HashSet<ulong> otherBuilds = new();

    private void Receive(ulong sender, byte[] bytes)
    {
        if (bytes.Length < 3 || bytes[0] != (byte)'P' || bytes[1] != (byte)'W')
            return;

        // A player on another build of the mod sends packets this build can't read. Say so,
        // otherwise it looks exactly like the other player not having the mod at all.
        if (bytes[2] != Version)
        {
            if (otherBuilds.Add(sender))
                log.Warning($"body sync: client {sender} runs a different build of the mod (packet version {bytes[2]}, this build {Version}); their packets are ignored. Both players need the same build.");
            return;
        }

        var manager = Manager();
        if (manager is null)
            return;

        var origin = BitConverter.ToUInt64(bytes, 8);
        // The host relays a client's body to everyone else, stamped with the
        // client it really came from.
        if (manager.IsServer && sender != manager.LocalClientId)
        {
            origin = sender;
            var stamp = BitConverter.GetBytes(origin);
            Array.Copy(stamp, 0, bytes, 8, 8);
            var targets = Targets(manager);
            if (targets is not null)
            {
                foreach (var id in targets)
                {
                    if (id == sender)
                        continue;
                    SendTo(id, bytes);
                    relayed++;
                }
            }
        }

        if (origin == manager.LocalClientId)
            return;

        if (!remotes.TryGetValue(origin, out var remote))
        {
            remote = new Remote();
            remotes[origin] = remote;
            nextScan = 0f;
        }

        if (announced.Add(origin))
            log.Msg($"body sync: player {origin} has the mod - showing their arms, fingers and crouch");

        Diag.Trace("sync: read packet");
        Read(bytes, remote);
        remote.LastPacket = Time.unscaledTime;
        received++;
    }

    private void FindCharacters()
    {
        try
        {
            var all = UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<PlayerCharacter>());
            for (var index = 0; all is not null && index < all.Length; index++)
            {
                var character = all[index]?.TryCast<PlayerCharacter>();
                if (character is null || character == null || character.IsOwner)
                    continue;
                if (remotes.TryGetValue(character.OwnerClientId, out var remote) && (remote.Character is null || remote.Character == null
                    || remote.Character.Pointer != character.Pointer))
                {
                    remote.Character = character;
                    remote.Rig = null;
                    remote.HoldKnown = false;
                    remote.HasSet = false;
                    remote.HiddenWasher.Clear();
                    remote.HiddenParts.Clear();
                    remote.WasherOff = false;
                    remote.HasCurrent = false;
                }
            }
        }
        catch
        {
            // Next scan.
        }
    }

    private static bool Fresh(Rig rig, PlayerCharacter character)
    {
        var visuals = character.ThirdPersonVisuals;
        return visuals is not null && visuals != null && visuals.Pointer == rig.Visuals
            && rig.Bones.All(bone => bone is null || bone != null);
    }

    // The body's skeleton is under "Rig" (CHAR_MP_Default/Rig) with the same
    // bone names as the first-person arms (L_UpperArm, L_LowerArm, L_Hand,
    // L_Index01..03 ...). Names are matched exactly and only under the
    // skeleton: the visuals also hold a mesh called "head" and a debug hand
    // with its own "L_Hand".
    private static Rig? Resolve(PlayerCharacter character)
    {
        var visuals = character.ThirdPersonVisuals;
        if (visuals is null || visuals == null)
            return null;
        var all = visuals.GetComponentsInChildren<Transform>(true);
        Transform? skeleton = null;
        Transform? anchor = null;
        for (var index = 0; all is not null && index < all.Length; index++)
        {
            var node = all[index];
            if (node is null || node == null)
                continue;
            if (skeleton is null && node.name == "Rig")
                skeleton = node;
            else if (anchor is null && node.name == "EquipmentAnchor")
                anchor = node;
            // The first game: the washer hangs off the right hand's item
            // attachment.
            else if (anchor is null && node.name == "R_ItemAttachment")
                anchor = node;
        }

        var transforms = (skeleton ?? visuals.transform).GetComponentsInChildren<Transform>(true);
        var byName = new Dictionary<string, Transform>(StringComparer.Ordinal);
        for (var index = 0; transforms is not null && index < transforms.Length; index++)
        {
            var node = transforms[index];
            if (node is not null && node != null && !byName.ContainsKey(node.name))
                byName[node.name] = node;
        }

        var rig = new Rig { Visuals = visuals.Pointer, Anchor = anchor };
        for (var slot = 0; slot < Slots.Length; slot++)
        {
            var names = Aliases.TryGetValue(Slots[slot], out var list) ? list : new[] { Slots[slot] };
            foreach (var name in names)
            {
                if (byName.TryGetValue(name, out var bone))
                {
                    rig.Bones[slot] = bone;
                    break;
                }
            }
        }

        rig.Head = byName.TryGetValue("Head", out var head) ? head : null;
        rig.LeftAttachment = byName.TryGetValue("L_HandAttachment", out var leftAttach) ? leftAttach : null;
        rig.RightAttachment = byName.TryGetValue("R_HandAttachment", out var rightAttach) ? rightAttach : null;
        // (Only a bone with nothing under it is shrunk while their case is out.)
        rig.BackpackBone = byName.TryGetValue("Backpack", out var pack) && pack.childCount == 0 ? pack : null;
        rig.Complete = rig.Bones[0] is not null && rig.Head is not null;
        return rig.Bones.Any(bone => bone is not null) ? rig : null;
    }

    private void LogSkeleton(PlayerCharacter character)
    {
        try
        {
            var visuals = character.ThirdPersonVisuals;
            var transforms = visuals.GetComponentsInChildren<Transform>(true);
            var names = new List<string>();
            for (var index = 0; transforms is not null && index < transforms.Length && names.Count < 160; index++)
            {
                if (transforms[index] is { } node && node != null)
                    names.Add(node.name);
            }

            var missing = Slots.Where((_, slot) => own!.Bones[slot] is null).ToArray();
            log.Msg($"body sync: third-person skeleton: {string.Join(", ", names)}");
            log.Msg($"body sync: {Slots.Length - missing.Length} of {Slots.Length} joints found, head {(own!.Head is null ? "missing" : "found")}"
                + (missing.Length > 0 ? $"; missing {string.Join(", ", missing)}" : ""));
        }
        catch
        {
            // Diagnostics only.
        }
    }

    // ---- the local player's body ----

    private void Pose(Rig rig, PlayerCharacter character, PlayerRig vr, Hands hands)
    {
        var camera = vr.CameraTransform;
        if (camera is null)
            return;
        var root = character.transform;
        var up = root.up;
        // The frame of where the player faces (the head's yaw): the body's
        // root does not always turn with the view.
        var facing = Quaternion.LookRotation(Vector3.ProjectOnPlane(camera.forward, up).sqrMagnitude > 1e-4f
            ? Vector3.ProjectOnPlane(camera.forward, up) : root.forward, up);
        var right = facing * Vector3.right;
        var eye = camera.position;
        var head = rig.Head;

        // Crouch, physical or the mod's: the eye height against the tallest
        // standing height seen (slowly forgotten), as the game's own stance
        // (its crouch and lying animations, legs and all). Set on this
        // player's body too, so the arms below are solved on the pose the
        // others will see.
        if (vr.TryFootY(out var footY))
        {
            var eyeNow = eye.y - footY;
            var standingNow = eyeNow + vr.CrouchDrop;
            // A recenter makes where the head is now the standing height.
            if (PlayerRig.Recenters != recentersSeen)
            {
                recentersSeen = PlayerRig.Recenters;
                standingEye = Mathf.Clamp(standingNow, 1.1f, 2.2f);
                log.Msg($"body sync: standing height reset by the recenter ({standingEye:0.00} m)");
            }

            standingEye = Mathf.Max(standingEye - SendInterval * 0.002f, Mathf.Clamp(standingNow, 1.1f, 2.2f));
            var ratio = eyeNow / standingEye;
            var stance = ratio < 0.42f ? 2 : ratio < 0.78f ? 1 : 0;
            // A little hysteresis against flicker at the edges.
            if (ownStance == 1 && stance == 0 && ratio < 0.83f)
                stance = 1;
            if (ownStance == 2 && stance == 1 && ratio < 0.47f)
                stance = 2;
            if (stance != ownStance && stanceLogs++ < 20)
                log.Msg($"body sync: stance {(Il2CppPWS.BaseInput.CharacterCrouchState)stance} (eye {eyeNow:0.00} m of {standingEye:0.00} m, ratio {ratio:0.00})");
            Stance = stance;
            var now = Time.unscaledTime;
            // (This player's own controller is left standing: the view and
            // the hitbox are the mod's. Others show the stance from the packet.)
            if (stance != ownStance || now - ownStanceAt > 2f)
            {
                ownStance = stance;
                ownStanceAt = now;
            }
        }

        // Arms: each hand to where the drawn VR hand is, relative to the head.
        // The body's animator always animates, so the arm starts from the
        // animation every time and nothing builds up between poses.
        for (var side = 0; side < 2; side++)
        {
            var left = side == 0;
            if (!hands.TryGetHand(left, out var hand, fingerBuffer) || hand is null)
            {
                vrHandValid[left ? 0 : 1] = false;
                continue;
            }

            vrHandPosition[left ? 0 : 1] = hand.position;
            vrHandRotation[left ? 0 : 1] = hand.rotation;
            vrHandValid[left ? 0 : 1] = true;
            var upper = rig.Bones[ArmSlots[side, 0]];
            var lower = rig.Bones[ArmSlots[side, 1]];
            var end = rig.Bones[ArmSlots[side, 2]];
            if (upper is null || lower is null || end is null)
                continue;

            var anchor = head is not null ? head.position + up * 0.1f : upper.position + up * 0.25f;
            var target = anchor + (hand.position - eye);
            // Elbow: behind the hand along the way the controller points (the
            // forearm), a little down and out - follows the hand wherever it
            // is, whichever way the player looks.
            var outward = left ? -right : right;
            var forearm = Forearm(vr, left);
            var hint = forearm.sqrMagnitude > 0.5f
                ? target - forearm * 0.3f - up * 0.12f + outward * 0.12f
                : (upper.position + target) * 0.5f - up * 0.35f + outward * 0.2f - (facing * Vector3.forward) * 0.2f;
            TwoBone(upper, lower, end, target, hint);
            end.rotation = hand.rotation;

            foreach (var (name, local) in fingerBuffer)
            {
                if (SlotByName.TryGetValue(name, out var slot) && rig.Bones[slot] is { } finger && finger != null)
                    finger.localRotation = local;
            }
        }
    }

    internal int Stance;
    // The drawn VR hands this frame (left, right): carried things are sent
    // relative to the hand holding them, and drawn on that hand by others.
    private readonly Vector3[] vrHandPosition = new Vector3[2];
    private readonly Quaternion[] vrHandRotation = { Quaternion.identity, Quaternion.identity };
    private readonly bool[] vrHandValid = new bool[2];

    // Hand byte (0 left, 1 right) and the pose relative to the nearer drawn
    // hand (offset at most MaxHandOffset).
    private int WriteHand(int at, Vector3 position, Quaternion rotation, Transform root)
    {
        var right = vrHandValid[1] && (!vrHandValid[0]
            || (position - vrHandPosition[1]).sqrMagnitude < (position - vrHandPosition[0]).sqrMagnitude);
        var side = right ? 1 : 0;
        if (!vrHandValid[side])
        {
            // No hand: relative to the body, marked 2.
            buffer[at++] = 2;
            return WritePose(at, root.InverseTransformPoint(position), Quaternion.Inverse(root.rotation) * rotation);
        }

        buffer[at++] = (byte)side;
        var inverse = Quaternion.Inverse(vrHandRotation[side]);
        var offset = inverse * (position - vrHandPosition[side]);
        if (offset.magnitude > MaxHandOffset)
            offset = offset.normalized * MaxHandOffset;
        return WritePose(at, offset, inverse * rotation);
    }

    private const float MaxHandOffset = 0.45f;

    // Side 3: a world pose (the case put down in the room).
    private int WriteHandWorld(int at, Vector3 position, Quaternion rotation)
    {
        buffer[at++] = 3;
        return WriteWorld(at, position, rotation);
    }

    // A world pose: three floats and the rotation as four shorts (20 bytes).
    private int WriteWorld(int at, Vector3 position, Quaternion rotation)
    {
        BitConverter.TryWriteBytes(new Span<byte>(buffer, at, 4), position.x);
        BitConverter.TryWriteBytes(new Span<byte>(buffer, at + 4, 4), position.y);
        BitConverter.TryWriteBytes(new Span<byte>(buffer, at + 8, 4), position.z);
        at += 12;
        at = Short(at, rotation.x * 32767f);
        at = Short(at, rotation.y * 32767f);
        at = Short(at, rotation.z * 32767f);
        return Short(at, rotation.w * 32767f);
    }

    private static int ReadWorld(byte[] bytes, int at, out Vector3 position, out Quaternion rotation)
    {
        position = new Vector3(BitConverter.ToSingle(bytes, at), BitConverter.ToSingle(bytes, at + 4), BitConverter.ToSingle(bytes, at + 8));
        rotation = Normalised(new Quaternion(ReadShort(bytes, at + 12) / 32767f, ReadShort(bytes, at + 14) / 32767f,
            ReadShort(bytes, at + 16) / 32767f, ReadShort(bytes, at + 18) / 32767f));
        return at + 20;
    }

    private static int ReadHand(byte[] bytes, int at, PoseTrack track, float now)
    {
        var side = bytes[at];
        Vector3 position;
        Quaternion rotation;
        if (side == 3)
        {
            if (bytes.Length < at + 21)
                return bytes.Length;
            at = ReadWorld(bytes, at + 1, out position, out rotation);
        }
        else
        {
            if (bytes.Length < at + 15)
                return bytes.Length;
            at = ReadPose(bytes, at + 1, out position, out rotation);
        }
        if (side != track.Side)
        {
            track.Reset();
            track.Side = side;
        }

        track.Push(position, rotation, now);
        return at;
    }

    // Where a carried thing is drawn: on that player's hand bone.
    private static void OnHand(Rig rig, Transform root, PoseTrack track, Transform target)
    {
        track.Sample(Time.unscaledTime, out var position, out var rotation);
        if (track.Side == 3)
        {
            target.SetPositionAndRotation(position, rotation);
            return;
        }

        var hand = track.Side switch { 0 => rig.Bones[LeftHandSlot], 1 => rig.Bones[RightHandSlot], _ => null };
        if (hand is null || hand == null)
        {
            target.SetPositionAndRotation(root.TransformPoint(position), root.rotation * rotation);
            return;
        }

        target.SetPositionAndRotation(hand.position + hand.rotation * position, hand.rotation * rotation);
    }

    // World direction the controller points (its aim pose), or zero.
    private Vector3 Forearm(PlayerRig vr, bool left)
    {
        var c = controllers;
        if (c is null)
            return Vector3.zero;
        var hand = left ? c.Left : c.Right;
        if (!hand.Tracked)
            return Vector3.zero;
        var rotation = vr.TrackingToWorldRotation * (hand.AimTracked ? hand.AimRotation : hand.GripRotation);
        return rotation * Vector3.forward;
    }

    // The game's stance, on the body's visuals only (nothing networked; the
    // character's collider and camera are untouched).
    private static void SetStance(PlayerCharacter character, int stance)
    {
        try
        {
            // The game's own crouch and lying animations, on this machine
            // only: the other player's controller is put in that stance, and
            // so are the two network states the game blends between (it sends
            // only what changed, so they are otherwise left as they are).
            var controller = character.CharacterController?.TryCast<Il2CppPWS.PhysicalCharacterController>();
            if (controller is null || controller == null)
                return;
            var want = (Il2CppPWS.BaseInput.CharacterCrouchState)Mathf.Clamp(stance, 0, 2);
            var last = controller.m_lastNetworkUpdate;
            if (last.CrouchState != want)
            {
                last.CrouchState = want;
                controller.m_lastNetworkUpdate = last;
            }

            var next = controller.m_nextNetworkUpdate;
            if (next.CrouchState != want)
            {
                next.CrouchState = want;
                controller.m_nextNetworkUpdate = next;
            }

            if (controller.CharacterCrouchState != want)
                controller.ForceCrouchingState(want);
        }
        catch
        {
            // Next frame.
        }
    }

    // The body is hidden for this player: without this its animator could
    // stop and the arm pose would build on itself.
    private static void AlwaysAnimate(PlayerCharacter character)
    {
        try
        {
            var animators = character.ThirdPersonVisuals.GetComponentsInChildren<Animator>(true);
            for (var index = 0; animators is not null && index < animators.Length; index++)
            {
                if (animators[index] is { } animator && animator != null)
                    animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            }
        }
        catch
        {
            // The arm may drift then.
        }
    }

    // ---- what the hands carry: the washer case and the clipboard ----

    private static void ShowProps(Remote remote, Rig rig)
    {
        var root = remote.Character!.transform;
        if (rig.BackpackBone is { } back && back != null)
        {
            var scale = remote.CaseOut ? Vector3.zero : Vector3.one;
            if (back.localScale != scale)
                back.localScale = scale;
        }

        if (remote.CaseOut)
        {
            EnsureCase(remote);
            if (remote.CaseProp is { } prop && prop != null)
            {
                Props.SetActive(prop, true);
                OnHand(rig, root, remote.CaseTrack, prop.transform);
                MatchPackTurn(remote, prop.transform);
                instance?.ShowCaseItems(remote, prop.transform, root);
                ShowGlove(remote, prop.transform, rig);
            }
        }
        else
        {
            Props.SetActive(remote.CaseProp, false);
            HideGlove(remote);
        }

        if (remote.ClipOut)
        {
            if (remote.ClipProp is null || remote.ClipProp == null)
            {
                remote.ClipProp = new GameObject("PowerWashVR Remote Clipboard");
                var board = Props.Primitive(PrimitiveType.Cube, "Board", remote.ClipProp.transform, Props.Lit(new Color(0.55f, 0.38f, 0.2f)));
                board.transform.localScale = new Vector3(Clipboard.BoardWidth, Clipboard.BoardHeight, 0.008f);
                var paper = Props.Primitive(PrimitiveType.Cube, "Paper", remote.ClipProp.transform, Props.Lit(new Color(0.95f, 0.95f, 0.92f)));
                paper.transform.localScale = new Vector3(Clipboard.BoardWidth * 0.86f, Clipboard.BoardHeight * 0.8f, 0.002f);
                paper.transform.localPosition = new Vector3(0f, -0.01f, -0.005f);
                var clip = Props.Primitive(PrimitiveType.Cube, "Clip", remote.ClipProp.transform, Props.Lit(new Color(0.75f, 0.76f, 0.8f)));
                clip.transform.localScale = new Vector3(Clipboard.BoardWidth * 0.4f, 0.035f, 0.02f);
                clip.transform.localPosition = new Vector3(0f, Clipboard.BoardHeight * 0.5f - 0.01f, -0.006f);
            }

            Props.SetActive(remote.ClipProp, true);
            OnHand(rig, root, remote.ClipTrack, remote.ClipProp.transform);
        }
        else
        {
            Props.SetActive(remote.ClipProp, false);
        }

        instance?.ShowNozzle(remote, root);
        instance?.ShowThrown(remote);
        instance?.ShowItems(remote, rig, root);
    }

    // The extension / nozzle items in their hands, wherever their case is.
    private void ShowItems(Remote remote, Rig rig, Transform root)
    {
        foreach (var view in remote.Items)
        {
            if (!view.Seen)
            {
                if (view.Holder is not null && view.Holder != null && view.Holder.gameObject.activeSelf)
                    view.Holder.gameObject.SetActive(false);
                continue;
            }

            if (view.Holder is null || view.Holder == null)
            {
                view.Holder = new GameObject("PowerWashVR Remote Held Item").transform;
                view.Model = false;
            }

            if (!view.Holder.gameObject.activeSelf)
                view.Holder.gameObject.SetActive(true);
            if (!view.Model)
            {
                for (var child = view.Holder.childCount - 1; child >= 0; child--)
                    UnityEngine.Object.Destroy(view.Holder.GetChild(child).gameObject);
                if (Equipment(view.Id) is { } data)
                {
                    models ??= new NozzleModels(log, 1.5f);
                    if (models.Get(data) is { } template)
                    {
                        var copy = UnityEngine.Object.Instantiate(template, view.Holder, false);
                        copy.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                        copy.SetActive(true);
                        view.Model = true;
                    }
                }
            }

            OnHand(rig, root, view.Track, view.Holder);
        }
    }

    private static void HideItems(Remote remote)
    {
        foreach (var view in remote.Items)
        {
            view.Seen = false;
            if (view.Holder is not null && view.Holder != null)
                view.Holder.gameObject.SetActive(false);
        }
    }

    // Nozzles the player threw or dropped, where they fell, until they are
    // back on the belt (or fitted).
    private void ShowThrown(Remote remote)
    {
        foreach (var (id, thrown) in remote.Thrown)
        {
            if (!thrown.Seen)
            {
                if (thrown.Holder is not null && thrown.Holder != null && thrown.Holder.gameObject.activeSelf)
                    thrown.Holder.gameObject.SetActive(false);
                continue;
            }

            if (thrown.Holder is null || thrown.Holder == null)
            {
                thrown.Holder = new GameObject("PowerWashVR Remote Thrown Nozzle").transform;
                thrown.Model = false;
            }

            if (!thrown.Holder.gameObject.activeSelf)
                thrown.Holder.gameObject.SetActive(true);
            if (!thrown.Model && Equipment(id) is { } data)
            {
                // Extensions at their real length (the nozzle cache shrinks
                // anything longer than a nozzle to a few centimetres).
                nozzleModels ??= new NozzleModels(log);
                models ??= new NozzleModels(log, 1.5f);
                var template = data.TryCast<NozzleData>() is not null ? nozzleModels.Get(data) : models.Get(data);
                if (template is not null)
                {
                    for (var child = thrown.Holder.childCount - 1; child >= 0; child--)
                        UnityEngine.Object.Destroy(thrown.Holder.GetChild(child).gameObject);
                    var copy = UnityEngine.Object.Instantiate(template, thrown.Holder, false);
                    copy.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                    copy.SetActive(true);
                    thrown.Model = true;
                }
            }

            if (!thrown.Logged)
            {
                thrown.Logged = true;
                log.Msg($"body sync: showing a thrown nozzle (nozzle {id})");
            }

            thrown.Track.Sample(Time.unscaledTime, out var position, out var rotation);
            thrown.Holder.SetPositionAndRotation(position, rotation);
        }
    }

    private static void HideThrown(Remote remote)
    {
        foreach (var thrown in remote.Thrown.Values)
        {
            thrown.Seen = false;
            if (thrown.Holder is not null && thrown.Holder != null && thrown.Holder.gameObject.activeSelf)
                thrown.Holder.gameObject.SetActive(false);
        }
    }

    private NozzleModels? nozzleModels;

    private void ShowNozzle(Remote remote, Transform root)
    {
        if (!remote.NozzleOut)
        {
            if (remote.NozzleHolder is not null && remote.NozzleHolder != null && remote.NozzleHolder.gameObject.activeSelf)
                remote.NozzleHolder.gameObject.SetActive(false);
            return;
        }

        if (remote.NozzleHolder is null || remote.NozzleHolder == null)
        {
            remote.NozzleHolder = new GameObject("PowerWashVR Remote Nozzle").transform;
            remote.NozzleShown = -2;
        }

        if (!remote.NozzleHolder.gameObject.activeSelf)
            remote.NozzleHolder.gameObject.SetActive(true);
        if (remote.NozzleId != remote.NozzleShown)
        {
            remote.NozzleShown = remote.NozzleId;
            remote.NozzleModel = false;
            for (var child = remote.NozzleHolder.childCount - 1; child >= 0; child--)
                UnityEngine.Object.Destroy(remote.NozzleHolder.GetChild(child).gameObject);
        }

        if (!remote.NozzleModel && Equipment(remote.NozzleId) is { } data)
        {
            nozzleModels ??= new NozzleModels(log);
            var template = nozzleModels.Get(data);
            if (template is not null)
            {
                for (var child = remote.NozzleHolder.childCount - 1; child >= 0; child--)
                    UnityEngine.Object.Destroy(remote.NozzleHolder.GetChild(child).gameObject);
                var copy = UnityEngine.Object.Instantiate(template, remote.NozzleHolder, false);
                copy.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                copy.SetActive(true);
                remote.NozzleModel = true;
            }
        }

        if (!remote.NozzleLogged)
        {
            remote.NozzleLogged = true;
            log.Msg($"body sync: showing a player's belt nozzle in their hand (nozzle {remote.NozzleId}, "
                + $"{(remote.NozzleModel ? "game model" : Equipment(remote.NozzleId) is null ? "equipment unknown, token" : "token while the model loads")})");
        }

        OnHand(remote.Rig!, root, remote.NozzleTrack, remote.NozzleHolder);
    }

    // Their glove under their case, on its blue string, where they see it
    // hang (sent each packet, so it swings as theirs does). Built from their
    // own character's right hand (their glove cosmetic): fingers down along
    // the string, facing as the case does, as on their screen.
    private static void ShowGlove(Remote remote, Transform caseRoot, Rig rig)
    {
        try
        {
            if (!remote.GloveKnown || remote.Character is null || remote.Character == null)
            {
                HideGlove(remote);
                return;
            }

            if (Time.unscaledTime >= remote.NextGloveBuild)
            {
                // Looked at again every second: a new glove cosmetic changes
                // the mesh or its materials, and the copy is made again.
                remote.NextGloveBuild = Time.unscaledTime + 1f;
                var visuals = remote.Character.ThirdPersonVisuals;
                SkinnedMeshRenderer? source = null;
                var rank = 0;
                var renderers = visuals is null || visuals == null ? null : visuals.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                for (var index = 0; renderers is not null && index < renderers.Length; index++)
                {
                    var renderer = renderers[index];
                    if (renderer is null || renderer == null || renderer.sharedMesh is null || renderer.bones is null)
                        continue;
                    // Never the copy itself: it was found as a "better" glove,
                    // then replaced by the body again, a rebuild every second
                    // (friend's log, 2026-11-30).
                    if (remote.Glove is not null && remote.Glove != null && renderer.transform.IsChildOf(remote.Glove.transform))
                        continue;
                    var hasHand = false;
                    foreach (var bone in renderer.bones)
                    {
                        if (bone is not null && bone != null && bone.name == "R_Hand")
                        {
                            hasHand = true;
                            break;
                        }
                    }

                    if (!hasHand)
                        continue;
                    var name = renderer.name;
                    var score = name.Contains("glove", StringComparison.OrdinalIgnoreCase) ? 3
                        : name.Contains("hand", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
                    if (score > rank)
                    {
                        rank = score;
                        source = renderer;
                    }
                }

                var key = IntPtr.Zero;
                if (source is not null)
                {
                    key = source.sharedMesh.Pointer;
                    var materials = source.sharedMaterials;
                    for (var index = 0; materials is not null && index < materials.Length; index++)
                    {
                        if (materials[index] is { } material && material != null)
                            key = new IntPtr(key.ToInt64() * 31 + material.Pointer.ToInt64());
                    }
                }

                if (source is not null && (remote.Glove is null || remote.Glove == null || key != remote.GloveKey))
                {
                    if (remote.Glove is not null && remote.Glove != null)
                    {
                        UnityEngine.Object.Destroy(remote.Glove);
                        if (remote.GloveLogged)
                            instance?.log.Msg("body sync: their glove changed; copied again");
                    }

                    remote.GloveKey = key;
                    remote.Glove = Backpack.CopyHand(source, caseRoot.gameObject.layer, out remote.GloveFinger);
                    if (remote.Glove is not null && !remote.GloveLogged)
                    {
                        remote.GloveLogged = true;
                        instance?.log.Msg($"body sync: their glove hung under their case (from \"{source.name}\")");
                    }
                }
            }

            if (remote.Glove is null || remote.Glove == null)
                return;
            // Hanging, it swings on its own here (the same pendulum as on their
            // screen), under their case as it moves: only while they hold it
            // is it put where they have it. (Set from their packets, about 15
            // a second, it stepped.)
            var tie = caseRoot.TransformPoint(remote.TieLocal);
            Vector3 gloveAt;
            if (remote.GloveHand is 1 or 2 && rig.Bones[remote.GloveHand == 1 ? LeftHandSlot : RightHandSlot] is { } holding && holding != null)
            {
                // Held: its middle in the palm (the hand bone is the wrist;
                // the palm is most of the way to the middle finger's first
                // joint). The glove's own origin is its wrist, 6 cm behind
                // its middle along the string.
                var middle = rig.Bones[remote.GloveHand == 1 ? LeftMiddleSlot : RightMiddleSlot];
                var palm = middle is not null && middle != null
                    ? Vector3.Lerp(holding.position, middle.position, 0.7f)
                    : holding.position;
                var along = palm - tie;
                along = along.sqrMagnitude > 1e-6f ? along.normalized : Vector3.down;
                gloveAt = palm - along * 0.06f;
                if (Time.frameCount != remote.GloveShownFrame)
                {
                    var dt = Mathf.Clamp(Time.unscaledDeltaTime, 0.001f, 0.05f);
                    remote.GloveVelocity = remote.GloveShownSet ? (gloveAt - remote.GloveShown) / dt : Vector3.zero;
                    remote.GloveShownFrame = Time.frameCount;
                }

                remote.GloveShown = gloveAt;
                remote.GloveShownSet = true;
            }
            else
            {
                if (!remote.GloveShownSet || (remote.GloveShown - tie).sqrMagnitude > 1f)
                {
                    remote.GloveShown = tie + Vector3.down * Backpack.StringLength;
                    remote.GloveVelocity = Vector3.zero;
                    remote.GloveShownSet = true;
                }

                if (Time.frameCount != remote.GloveShownFrame)
                {
                    remote.GloveShownFrame = Time.frameCount;
                    var dt = Mathf.Clamp(Time.unscaledDeltaTime, 0.001f, 0.05f);
                    remote.GloveVelocity += Physics.gravity * dt;
                    remote.GloveVelocity *= Mathf.Exp(-2.5f * dt);
                    remote.GloveShown += remote.GloveVelocity * dt;
                }

                // Kept on the string (also when the case moved since).
                var hang = remote.GloveShown - tie;
                var hangLength = hang.magnitude;
                if (hangLength > Backpack.StringLength && hangLength > 1e-6f)
                {
                    var unit = hang / hangLength;
                    remote.GloveShown = tie + unit * Backpack.StringLength;
                    remote.GloveVelocity -= unit * Vector3.Dot(remote.GloveVelocity, unit);
                }

                gloveAt = remote.GloveShown;
            }

            var down = gloveAt - tie;
            down = down.sqrMagnitude > 1e-6f ? down.normalized : Vector3.down;
            var turned = Quaternion.FromToRotation(caseRoot.rotation * remote.GloveFinger, down) * caseRoot.rotation;
            Props.SetActive(remote.Glove, true);
            remote.Glove.transform.SetPositionAndRotation(gloveAt, turned);

            if (remote.GloveString is null || remote.GloveString == null)
                remote.GloveString = Props.Primitive(PrimitiveType.Cube, "PowerWashVR Remote Glove String", null, Props.Unlit(new Color(0.15f, 0.45f, 0.95f, 1f)));
            Props.SetActive(remote.GloveString, true);
            var span = gloveAt - tie;
            var length = span.magnitude;
            if (length > 1e-3f)
            {
                remote.GloveString.transform.SetPositionAndRotation(tie + span * 0.5f, Quaternion.LookRotation(span / length));
                remote.GloveString.transform.localScale = new Vector3(0.004f, 0.004f, length);
            }
        }
        catch
        {
            // Next frame.
        }
    }

    private static void HideGlove(Remote remote)
    {
        Props.SetActive(remote.Glove, false);
        Props.SetActive(remote.GloveString, false);
        remote.GloveShownSet = false;
    }

    private static readonly int LeftMiddleSlot = Array.IndexOf(Slots, "L_Middle01");
    private static readonly int RightMiddleSlot = Array.IndexOf(Slots, "R_Middle01");

    // Their copied backpack turned inside the case the way they see it. The
    // turn is baked once on their side, so this happens about once; the pack
    // is centred again a couple of frames later, once drawn the new way.
    private static void MatchPackTurn(Remote remote, Transform caseRoot)
    {
        if (!remote.PackTurnKnown || remote.PackBone is null || remote.PackBone == null)
            return;
        var turn = remote.PackTurn;
        if (Quaternion.Angle(turn, remote.PackTurnShown) < 2f && remote.PackTurnApplied)
            return;
        var model = caseRoot.Find("Case");
        if (model is null || model == null)
            return;
        var before = Quaternion.Angle(remote.PackBone.rotation, caseRoot.rotation * turn);
        remote.PackBone.rotation = caseRoot.rotation * turn;
        remote.PackBone.localPosition = Vector3.zero;
        foreach (var other in model.GetComponentsInChildren<Transform>(true))
        {
            if (other is not null && other != null && other.name == "Off")
                other.localPosition = Vector3.zero;
        }

        remote.PackTurnShown = turn;
        remote.PackTurnApplied = true;
        remote.PackCentred = false;
        remote.PackCentreAfter = Time.frameCount + 2;
        if (!remote.PackTurnLogged)
        {
            remote.PackTurnLogged = true;
            instance?.log.Msg($"body sync: their backpack turned {before:0} deg to match how they see it");
        }
    }

    // The case is that player's own backpack (mesh and outfit colours), at
    // the size the VR player holds it.
    private static void EnsureCase(Remote remote)
    {
        try
        {
            if (remote.CaseProp is not null && remote.CaseProp != null)
            {
                // Centred on their hand once drawn.
                if (!remote.PackCentred && remote.PackSkin is not null && Time.frameCount >= remote.PackCentreAfter)
                {
                    var model = remote.CaseProp.transform.Find("Case");
                    if (model is not null && Backpack.CentrePack(remote.PackSkin, remote.PackBone, model, out _))
                        remote.PackCentred = true;
                }

                return;
            }

            remote.CaseProp = new GameObject("PowerWashVR Remote Case");
            remote.PackCentred = false;
            remote.PackTurnApplied = false;
            remote.PackSkin = null;
            var character = remote.Character;
            var pack = character is null ? null
                : Backpack.CopyPack(character.ThirdPersonVisuals, character.transform, remote.CaseProp.transform, out remote.PackSkin, out remote.PackBone);
            if (pack is null)
            {
                var box = Props.Primitive(PrimitiveType.Cube, "Case", remote.CaseProp.transform, Props.Lit(new Color(0.75f, 0.45f, 0.1f)));
                box.transform.localScale = new Vector3(0.3f, 0.22f, 0.1f);
            }
        }
        catch
        {
            // Next frame.
        }
    }

    // The washer hung on the front of their case (the one they would switch
    // to), in its skin.
    private void ShowCaseWasher(Remote remote, Transform caseRoot)
    {
        try
        {
            var id = remote.CaseDetails ? remote.NextWasherId : -1;
            if (id != remote.NextShown || remote.NextWasher is null || remote.NextWasher == null)
            {
                if (id < 0)
                {
                    if (remote.NextWasher is not null && remote.NextWasher != null)
                        UnityEngine.Object.Destroy(remote.NextWasher);
                    remote.NextWasher = null;
                    remote.NextShown = id;
                    return;
                }

                var data = Equipment(id);
                var template = data is null ? null : (models ??= new NozzleModels(log, 1.5f)).Get(data);
                if (data is not null && template is null)
                    models!.Preload(data);
                if (template is null)
                    return;
                if (remote.NextWasher is not null && remote.NextWasher != null)
                    UnityEngine.Object.Destroy(remote.NextWasher);
                var holder = new GameObject("PowerWashVR Remote Next Washer");
                holder.transform.SetParent(caseRoot, false);
                var copy = UnityEngine.Object.Instantiate(template, holder.transform, false);
                copy.SetActive(true);
                copy.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                var bounds = new Bounds();
                var any = false;
                foreach (var renderer in copy.GetComponentsInChildren<Renderer>(true))
                {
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
                remote.NextLength = length > 0.01f ? 0.22f / length : 1f;
                copy.transform.localPosition = any ? -holder.transform.InverseTransformPoint(bounds.center) : Vector3.zero;
                remote.NextWasher = holder.gameObject;
                remote.NextShown = id;
                remote.NextSkinShown = null;
            }

            var shown = remote.NextWasher!.transform;
            shown.SetLocalPositionAndRotation(remote.NextLocal, remote.NextTurn);
            shown.localScale = Vector3.one * (remote.NextLength * Mathf.Max(remote.NextGrow, 0.05f));
            ApplyNextSkin(remote);
        }
        catch
        {
            // Next frame.
        }
    }

    private void ApplyNextSkin(Remote remote)
    {
        if (remote.NextSkin != remote.NextSkinShown && remote.NextSkinLoad is null)
        {
            remote.NextSkinShown = remote.NextSkin;
            if (string.IsNullOrEmpty(remote.NextSkin))
                return;
            foreach (var found in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<WasherSkinData>()))
            {
                var skin = found?.TryCast<WasherSkinData>();
                if (skin is null || skin == null || skin.name != remote.NextSkin)
                    continue;
                var reference = skin.GunMaterial;
                if (reference is not null && reference.RuntimeKeyIsValid())
                    remote.NextSkinLoad = UnityEngine.AddressableAssets.Addressables.LoadAssetAsync<Material>(reference.RuntimeKey);
                break;
            }
        }

        var handle = remote.NextSkinLoad;
        if (handle is null || !handle.IsDone)
            return;
        remote.NextSkinLoad = null;
        var material = handle.Status == UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationStatus.Succeeded ? handle.Result : null;
        if (material is null || material == null || remote.NextWasher is null || remote.NextWasher == null)
            return;
        var plain = models!.PlainOf(material);
        foreach (var renderer in remote.NextWasher.GetComponentsInChildren<MeshRenderer>(true))
        {
            if (!renderer.name.StartsWith(NozzleModels.SkinPrefix, StringComparison.Ordinal))
                continue;
            var materials = renderer.sharedMaterials;
            var first = materials.Length > 0 && materials[0] is not null && materials[0] != null ? materials[0].name : null;
            for (var slot = 0; slot < materials.Length; slot++)
            {
                if (slot == 0 || (materials[slot] is not null && materials[slot] != null && materials[slot].name == first))
                    materials[slot] = plain;
            }

            renderer.sharedMaterials = materials;
        }
    }

    private static int Index(string slot) => Array.IndexOf(Slots, slot);

    // Upper arm, lower arm and hand slots of each side (left first), looked up once.
    private static readonly int[,] ArmSlots =
    {
        { Index("L_UpperArm"), Index("L_LowerArm"), Index("L_Hand") },
        { Index("R_UpperArm"), Index("R_LowerArm"), Index("R_Hand") },
    };

    // Two-bone IK: bend the middle joint for the reach, aim the chain at the
    // target, then turn it about that line so the middle joint faces the hint.
    private static void TwoBone(Transform a, Transform b, Transform c, Vector3 target, Vector3 hint)
    {
        var aPos = a.position;
        var bPos = b.position;
        var cPos = c.position;
        var lab = (bPos - aPos).magnitude;
        var lcb = (cPos - bPos).magnitude;
        if (lab < 1e-4f || lcb < 1e-4f)
            return;
        var toTarget = target - aPos;
        var lat = Mathf.Clamp(toTarget.magnitude, Mathf.Abs(lab - lcb) + 1e-3f, (lab + lcb) * 0.999f);

        var ba = (aPos - bPos) / lab;
        var bc = (cPos - bPos) / lcb;
        var current = Mathf.Acos(Mathf.Clamp(Vector3.Dot(ba, bc), -1f, 1f));
        var wanted = Mathf.Acos(Mathf.Clamp((lab * lab + lcb * lcb - lat * lat) / (2f * lab * lcb), -1f, 1f));
        var axis = Vector3.Cross(ba, bc);
        if (axis.sqrMagnitude < 1e-8f)
            axis = Vector3.Cross(toTarget, hint - aPos);
        if (axis.sqrMagnitude < 1e-8f)
            return;
        b.rotation = Quaternion.AngleAxis((wanted - current) * Mathf.Rad2Deg, axis.normalized) * b.rotation;

        var reach = c.position - aPos;
        if (reach.sqrMagnitude > 1e-8f && toTarget.sqrMagnitude > 1e-8f)
            a.rotation = Quaternion.FromToRotation(reach, toTarget) * a.rotation;

        var line = toTarget.normalized;
        var elbow = Vector3.ProjectOnPlane(b.position - aPos, line);
        var towards = Vector3.ProjectOnPlane(hint - aPos, line);
        if (elbow.sqrMagnitude > 1e-8f && towards.sqrMagnitude > 1e-8f)
            a.rotation = Quaternion.AngleAxis(Vector3.SignedAngle(elbow, towards, line), line) * a.rotation;
    }

    // ---- wire format ----
    // 'P' 'W' version 0 | origin client (8) | joint mask (8) | hips position
    // (3 x int16, mm) | per joint in the mask: rotation (4 x int16).

    private bool nozzleSentLogged, grabLogged;

    // The object the local player holds (picked up with the game's
    // interaction), and the nearer of the body's hands.
    private static Transform? HeldItem(PlayerCharacter character, Rig rig, out ulong id, out bool right)
    {
        id = 0;
        right = false;
        try
        {
            var item = HandAim.HeldItem(character);
            if (item is null || item == null)
                return null;
            var network = item.NetworkObject;
            if (network is null || network == null)
                return null;
            id = network.NetworkObjectId;
            var left = rig.Bones[LeftHandSlot];
            var rightHand = rig.Bones[RightHandSlot];
            if (left is null || left == null || rightHand is null || rightHand == null)
                return null;
            var place = item.transform.position;
            right = (place - rightHand.position).sqrMagnitude < (place - left.position).sqrMagnitude;
            return item.transform;
        }
        catch
        {
            return null;
        }
    }
    private readonly List<(int Id, Transform Token)> thrownOut = new();
    private readonly List<(int Id, Transform Item)> itemsOut = new();

    private int Write(Rig rig, ulong origin, PlayerCharacter character)
    {
        var root = character.transform;
        var held = backpack?.HeldCase;
        var clip = Clipboard.Held;
        var at = 0;
        buffer[at++] = (byte)'P';
        buffer[at++] = (byte)'W';
        buffer[at++] = Version;
        var nozzleId = belt?.HeldId ?? -1;
        var nozzle = belt?.HeldToken;
        if (nozzle is null || nozzle == null)
            nozzle = null;
        if (nozzle is not null && !nozzleSentLogged)
        {
            nozzleSentLogged = true;
            log.Msg($"body sync: sending the belt nozzle in hand (id {nozzleId})");
        }
        belt?.Thrown(thrownOut);
        if (belt is null)
            thrownOut.Clear();
        // Items dropped off the put-down case fly like thrown nozzles.
        backpack?.Thrown(thrownOut);
        var grabbed = HeldItem(character, rig, out var grabbedId, out var grabbedRight);
        buffer[at++] = (byte)((WasherLeft ? 1 : 0) | (held is not null ? 2 : 0) | (clip ? 4 : 0) | (nozzle is not null ? 8 : 0)
            | (WasherHidden ? 16 : 0) | (thrownOut.Count > 0 ? 32 : 0) | (grabbed is not null ? 64 : 0)
            | (WasherAway && PhysicalWasher.Instance is not null ? 128 : 0));
        buffer[at++] = (byte)Stance;
        backpack?.HeldItems(itemsOut);
        if (backpack is null)
            itemsOut.Clear();
        // A second belt nozzle (one in each hand, Physical Washer) goes as an
        // item in its hand.
        if (belt?.SecondToken is { } second && second != null && itemsOut.Count < 2)
            itemsOut.Add((belt.SecondId, second));
        var jets = Spraying ? Math.Min(WasherFixes.JetCount, 3) : 0;
        buffer[at++] = (byte)((itemsOut.Count > 0 ? 1 : 0) | (jets > 0 ? 2 : 0));
        at = 8;
        BitConverter.TryWriteBytes(new Span<byte>(buffer, at, 8), origin);
        at += 8;
        // Arms, hands and fingers only: hips and legs are the game's.
        var mask = 0UL;
        for (var slot = 0; slot < Slots.Length; slot++)
        {
            if (Synced(slot) && rig.Bones[slot] is { } bone && bone != null)
                mask |= 1UL << slot;
        }

        BitConverter.TryWriteBytes(new Span<byte>(buffer, at, 8), mask);
        at += 8;
        var hips = rig.Bones[0];
        var hipsPosition = hips is not null && hips != null ? hips.localPosition : Vector3.zero;
        at = Short(at, hipsPosition.x * 1000f);
        at = Short(at, hipsPosition.y * 1000f);
        at = Short(at, hipsPosition.z * 1000f);
        for (var slot = 0; slot < Slots.Length; slot++)
        {
            if ((mask & (1UL << slot)) == 0)
                continue;
            var q = rig.Bones[slot]!.localRotation;
            at = Short(at, q.x * 32767f);
            at = Short(at, q.y * 32767f);
            at = Short(at, q.z * 32767f);
            at = Short(at, q.w * 32767f);
        }

        if (held is not null)
        {
            at = backpack!.Placed ? WriteHandWorld(at, held.position, held.rotation) : WriteHand(at, held.position, held.rotation, root);
            BitConverter.TryWriteBytes(new Span<byte>(buffer, at, 4), backpack!.ExtensionId);
            BitConverter.TryWriteBytes(new Span<byte>(buffer, at + 4, 4), backpack.SoapId);
            at += 8;
        }
        if (clip)
            at = WriteHand(at, Clipboard.BoardPosition, Clipboard.BoardRotation, root);
        if (nozzle is not null)
        {
            BitConverter.TryWriteBytes(new Span<byte>(buffer, at, 4), nozzleId);
            at += 4;
            at = WriteHand(at, nozzle.position, nozzle.rotation, root);
        }

        // Thrown nozzles, in world space (they fly free of the player).
        if (thrownOut.Count > 0)
        {
            buffer[at++] = (byte)thrownOut.Count;
            foreach (var (id, token) in thrownOut)
            {
                BitConverter.TryWriteBytes(new Span<byte>(buffer, at, 4), id);
                var p = token.position;
                BitConverter.TryWriteBytes(new Span<byte>(buffer, at + 4, 4), p.x);
                BitConverter.TryWriteBytes(new Span<byte>(buffer, at + 8, 4), p.y);
                BitConverter.TryWriteBytes(new Span<byte>(buffer, at + 12, 4), p.z);
                at += 16;
                var q = token.rotation;
                at = Short(at, q.x * 32767f);
                at = Short(at, q.y * 32767f);
                at = Short(at, q.z * 32767f);
                at = Short(at, q.w * 32767f);
            }
        }

        // A picked-up object: which hand, its network id, its pose in that
        // hand (so others draw it there, not where their copy of the game
        // would hold it).
        if (grabbed is not null)
        {
            BitConverter.TryWriteBytes(new Span<byte>(buffer, at, 8), grabbedId);
            at += 8;
            at = WriteHand(at, grabbed.position, grabbed.rotation, root);
            grabbedRight = buffer[at - 15] == 1;
            if (!grabLogged)
            {
                grabLogged = true;
                log.Msg($"body sync: sending a held object (\"{grabbed.name}\", {(grabbedRight ? "right" : "left")} hand)");
            }
        }

        // Physical Washer: the washer where it is (belt or air), world.
        if (WasherAway && PhysicalWasher.Instance is { } physical)
            at = WriteWorld(at, physical.Position, physical.Rotation);

        // Items in the hands (Physical Attachments), one per hand at most.
        if (itemsOut.Count > 0)
        {
            buffer[at++] = (byte)itemsOut.Count;
            foreach (var (id, item) in itemsOut)
            {
                BitConverter.TryWriteBytes(new Span<byte>(buffer, at, 4), id);
                at = WriteHand(at + 4, item.position, item.rotation, root);
            }
        }

        // Spraying: each jet's start and direction, on the body.
        if (jets > 0)
        {
            if (jetSendLogs < 8 && Time.unscaledTime >= nextJetSendLog)
            {
                jetSendLogs++;
                nextJetSendLog = Time.unscaledTime + 2f;
                log.Msg($"spray sync: sending {jets} jet(s), first {WasherFixes.JetOrigin[0]} -> {WasherFixes.JetDirection[0]}");
            }

            buffer[at++] = (byte)jets;
            for (var index = 0; index < jets; index++)
            {
                var start = root.InverseTransformPoint(WasherFixes.JetOrigin[index]);
                var way = root.InverseTransformDirection(WasherFixes.JetDirection[index]).normalized;
                BitConverter.TryWriteBytes(new Span<byte>(buffer, at, 4), start.x);
                BitConverter.TryWriteBytes(new Span<byte>(buffer, at + 4, 4), start.y);
                BitConverter.TryWriteBytes(new Span<byte>(buffer, at + 8, 4), start.z);
                at += 12;
                at = Short(at, way.x * 32767f);
                at = Short(at, way.y * 32767f);
                at = Short(at, way.z * 32767f);
            }
        }

        // The case as this player sees it (items and next washer on it).
        if (held is not null && backpack is not null && at + 120 < buffer.Length)
        {
            backpack.CasePoses(out var extensionAt, out var extensionTurn, out var soapAt, out var soapTurn, out var washerId,
                out var washerAt, out var washerTurn, out var grow, out var skin);
            buffer[5] |= 4;
            at = WriteVector(at, extensionAt);
            at = WriteTurn(at, extensionTurn);
            at = WriteVector(at, soapAt);
            at = WriteTurn(at, soapTurn);
            BitConverter.TryWriteBytes(new Span<byte>(buffer, at, 4), washerId);
            at += 4;
            at = WriteVector(at, washerAt);
            at = WriteTurn(at, washerTurn);
            buffer[at++] = (byte)Mathf.Clamp(Mathf.RoundToInt(grow * 255f), 0, 255);
            var name = skin is null ? Array.Empty<byte>() : System.Text.Encoding.ASCII.GetBytes(skin);
            var length = Math.Min(name.Length, Math.Min(80, buffer.Length - at - 1));
            buffer[at++] = (byte)length;
            Array.Copy(name, 0, buffer, at, length);
            at += length;
        }

        // Each hand's turn on the body, as this player holds it. The arm's
        // joints alone don't get there on other screens: the forearm twist
        // bones aren't sent and are animated differently on each machine, so
        // a hand hanging at the side came out turned around its forearm (and
        // the case in it with it). Added at the end: older builds ignore it.
        if ((vrHandValid[0] || vrHandValid[1]) && at + 17 < buffer.Length)
        {
            buffer[5] |= 8;
            buffer[at++] = (byte)((vrHandValid[0] ? 1 : 0) | (vrHandValid[1] ? 2 : 0));
            var inverse = Quaternion.Inverse(root.rotation);
            at = WriteTurn(at, inverse * vrHandRotation[0]);
            at = WriteTurn(at, inverse * vrHandRotation[1]);
        }

        // The backpack's turn inside the held case (see Backpack.PackTurn).
        if (held is not null && backpack is not null && backpack.PackTurn(out var packTurn) && at + 8 < buffer.Length)
        {
            buffer[5] |= 16;
            at = WriteTurn(at, packTurn);
        }

        // The nozzle mount's turn on the washer (flag 64). Rotating the nozzle
        // plays the game's own animation on this mount (PowerWasherAssembler.
        // ToggleRotation); copying the mount itself carries that, mid-turn
        // too. (Flag 32, the game's GetNozzleRotation, read 0 whatever the
        // nozzle did, so it isn't sent any more.)
        try
        {
            var mount = OwnWasher is { } own && own != null ? own.m_nozzleLocatorsRoot : null;
            if (mount is not null && mount != null && at + 8 < buffer.Length)
            {
                var turn = mount.localRotation;
                buffer[5] |= 64;
                at = WriteTurn(at, turn);
                if (Quaternion.Angle(turn, sentNozzleTurn) > 5f)
                {
                    sentNozzleTurn = turn;
                    if (nozzleTurnLogs++ < 6)
                    {
                        // Evidence: the game's own rotated flag on each washer assembler.
                        var flags = new List<string>();
                        try
                        {
                            foreach (var assembler in mount.root.GetComponentsInChildren<PowerWasherAssembler>(true))
                            {
                                if (assembler is not null && assembler != null)
                                    flags.Add($"{assembler.name} rotated {assembler.m_isRotated}");
                            }
                        }
                        catch
                        {
                        }

                        log.Msg($"spray sync: sending the nozzle's turn {turn.eulerAngles} (\"{mount.name}\"; {string.Join(", ", flags)})");
                    }
                }
            }
        }
        catch
        {
        }

        // The glove hanging under the case on its string (flag 128): where it
        // hangs and where the string is tied, in the case's own space.
        // Then which hand holds it (0 none, 1 left, 2 right).
        if (held is not null && backpack is not null && backpack.GlovePose(out var gloveLocal, out var tieLocal, out var gloveHand) && at + 25 < buffer.Length)
        {
            buffer[5] |= 128;
            at = WriteVector(at, gloveLocal);
            at = WriteVector(at, tieLocal);
            buffer[at++] = (byte)gloveHand;
        }

        return at;
    }

    private int WriteVector(int at, Vector3 value)
    {
        BitConverter.TryWriteBytes(new Span<byte>(buffer, at, 4), value.x);
        BitConverter.TryWriteBytes(new Span<byte>(buffer, at + 4, 4), value.y);
        BitConverter.TryWriteBytes(new Span<byte>(buffer, at + 8, 4), value.z);
        return at + 12;
    }

    private int WriteTurn(int at, Quaternion value)
    {
        if (value.w < 0f)
            value = new Quaternion(-value.x, -value.y, -value.z, -value.w);
        at = Short(at, value.x * 32767f);
        at = Short(at, value.y * 32767f);
        at = Short(at, value.z * 32767f);
        return Short(at, value.w * 32767f);
    }

    private static Vector3 ReadVector(byte[] bytes, int at) =>
        new(BitConverter.ToSingle(bytes, at), BitConverter.ToSingle(bytes, at + 4), BitConverter.ToSingle(bytes, at + 8));

    private static Quaternion ReadTurn(byte[] bytes, int at)
    {
        var q = new Quaternion(ReadShort(bytes, at) / 32767f, ReadShort(bytes, at + 2) / 32767f, ReadShort(bytes, at + 4) / 32767f, ReadShort(bytes, at + 6) / 32767f);
        var length = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
        return length > 1e-4f ? new Quaternion(q.x / length, q.y / length, q.z / length, q.w / length) : Quaternion.identity;
    }

    private static bool Synced(int slot)
    {
        var name = Slots[slot];
        return slot != 0 && !name.EndsWith("Leg", StringComparison.Ordinal) && !name.EndsWith("Foot", StringComparison.Ordinal);
    }

    private int WritePose(int at, Vector3 position, Quaternion rotation)
    {
        at = Short(at, position.x * 1000f);
        at = Short(at, position.y * 1000f);
        at = Short(at, position.z * 1000f);
        at = Short(at, rotation.x * 32767f);
        at = Short(at, rotation.y * 32767f);
        at = Short(at, rotation.z * 32767f);
        return Short(at, rotation.w * 32767f);
    }

    private static int ReadPose(byte[] bytes, int at, out Vector3 position, out Quaternion rotation)
    {
        position = new Vector3(ReadShort(bytes, at), ReadShort(bytes, at + 2), ReadShort(bytes, at + 4)) / 1000f;
        rotation = Normalised(new Quaternion(ReadShort(bytes, at + 6) / 32767f, ReadShort(bytes, at + 8) / 32767f,
            ReadShort(bytes, at + 10) / 32767f, ReadShort(bytes, at + 12) / 32767f));
        return at + 14;
    }

    private static Quaternion Normalised(Quaternion q)
    {
        var length = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
        return length > 1e-4f ? new Quaternion(q.x / length, q.y / length, q.z / length, q.w / length) : Quaternion.identity;
    }

    private int Short(int at, float value)
    {
        var v = (short)Mathf.Clamp(Mathf.Round(value), short.MinValue, short.MaxValue);
        buffer[at] = (byte)(v & 0xFF);
        buffer[at + 1] = (byte)((v >> 8) & 0xFF);
        return at + 2;
    }

    private static float ReadShort(byte[] bytes, int at) => (short)(bytes[at] | (bytes[at + 1] << 8));

    private static void Read(byte[] bytes, Remote remote)
    {
        remote.WasherLeft = (bytes[3] & 1) != 0;
        remote.WasherHidden = (bytes[3] & 16) != 0;
        var caseOut = (bytes[3] & 2) != 0;
        var clipOut = (bytes[3] & 4) != 0;
        remote.Stance = Mathf.Clamp(bytes[4], 0, 2);
        var mask = BitConverter.ToUInt64(bytes, 16);
        var at = 24;
        if (bytes.Length < at + 6)
            return;
        remote.HipsTarget = new Vector3(ReadShort(bytes, at), ReadShort(bytes, at + 2), ReadShort(bytes, at + 4)) / 1000f;
        at += 6;
        for (var slot = 0; slot < Slots.Length; slot++)
        {
            if ((mask & (1UL << slot)) == 0)
                continue;
            if (bytes.Length < at + 8)
            {
                mask &= ~(1UL << slot);
                continue;
            }

            var q = new Quaternion(ReadShort(bytes, at) / 32767f, ReadShort(bytes, at + 2) / 32767f,
                ReadShort(bytes, at + 4) / 32767f, ReadShort(bytes, at + 6) / 32767f);
            at += 8;
            var length = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
            remote.Target[slot] = length > 1e-4f ? new Quaternion(q.x / length, q.y / length, q.z / length, q.w / length) : Quaternion.identity;
        }

        remote.Mask = mask;
        var now = Time.unscaledTime;
        remote.CaseOut = caseOut && bytes.Length > at && bytes.Length >= at + (bytes[at] == 3 ? 21 : 15) + 8;
        if (remote.CaseOut)
        {
            at = ReadHand(bytes, at, remote.CaseTrack, now);
            remote.ExtensionId = BitConverter.ToInt32(bytes, at);
            remote.SoapId = BitConverter.ToInt32(bytes, at + 4);
            at += 8;
        }
        else
        {
            remote.CaseTrack.Reset();
        }

        remote.ClipOut = clipOut && bytes.Length >= at + 15;
        if (remote.ClipOut)
            at = ReadHand(bytes, at, remote.ClipTrack, now);
        else
        {
            remote.ClipTrack.Reset();
        }

        // A nozzle from the belt in the hand.
        var nozzleOut = (bytes[3] & 8) != 0 && bytes.Length >= at + 4 + 15;
        if (nozzleOut)
        {
            var id = BitConverter.ToInt32(bytes, at);
            if (id != remote.NozzleId)
                remote.NozzleTrack.Reset();
            at = ReadHand(bytes, at + 4, remote.NozzleTrack, now);
            remote.NozzleId = id;
            remote.NozzleOut = true;
        }
        else
        {
            remote.NozzleId = -1;
            remote.NozzleOut = false;
            remote.NozzleTrack.Reset();
        }


        // Thrown nozzles.
        foreach (var thrown in remote.Thrown.Values)
            thrown.Seen = false;
        if ((bytes[3] & 32) != 0 && bytes.Length > at)
        {
            var count = bytes[at++];
            for (var index = 0; index < count && bytes.Length >= at + 24; index++)
            {
                var id = BitConverter.ToInt32(bytes, at);
                var position = new Vector3(BitConverter.ToSingle(bytes, at + 4), BitConverter.ToSingle(bytes, at + 8), BitConverter.ToSingle(bytes, at + 12));
                var rotation = Normalised(new Quaternion(ReadShort(bytes, at + 16) / 32767f, ReadShort(bytes, at + 18) / 32767f,
                    ReadShort(bytes, at + 20) / 32767f, ReadShort(bytes, at + 22) / 32767f));
                at += 24;
                if (!remote.Thrown.TryGetValue(id, out var thrown))
                {
                    thrown = new ThrownNozzle();
                    remote.Thrown[id] = thrown;
                }

                thrown.Seen = true;
                thrown.Track.Push(position, rotation, now);
            }
        }

        foreach (var thrown in remote.Thrown.Values)
        {
            if (!thrown.Seen)
                thrown.Track.Reset();
        }

        // A held object.
        if ((bytes[3] & 64) != 0 && bytes.Length >= at + 8 + 15)
        {
            var id = BitConverter.ToUInt64(bytes, at);
            if (id != remote.GrabId || !remote.Grabbing)
            {
                remote.GrabTrack.Reset();
                remote.GrabItem = null;
            }

            at = ReadHand(bytes, at + 8, remote.GrabTrack, now);
            remote.GrabRight = remote.GrabTrack.Side == 1;
            remote.GrabId = id;
            remote.Grabbing = true;
        }
        else
        {
            remote.Grabbing = false;
            remote.GrabItem = null;
            remote.GrabTrack.Reset();
        }

        // Physical Washer: their washer on their belt or in the air.
        if ((bytes[3] & 128) != 0 && bytes.Length >= at + 20)
        {
            at = ReadWorld(bytes, at, out var awayPosition, out var awayRotation);
            if (!remote.WasherAway)
                remote.AwayTrack.Reset();
            remote.WasherAway = true;
            remote.AwayTrack.Push(awayPosition, awayRotation, now);
        }
        else
        {
            remote.WasherAway = false;
            remote.AwayTrack.Reset();
        }

        // Items in their hands.
        foreach (var view in remote.Items)
            view.Seen = false;
        if ((bytes[5] & 1) != 0 && bytes.Length > at)
        {
            var count = Math.Min((int)bytes[at++], remote.Items.Length);
            for (var index = 0; index < count && bytes.Length >= at + 4 + 15; index++)
            {
                var id = BitConverter.ToInt32(bytes, at);
                var view = remote.Items[index];
                if (view.Id != id)
                {
                    view.Id = id;
                    view.Model = false;
                    view.Track.Reset();
                }

                at = ReadHand(bytes, at + 4, view.Track, now);
                view.Seen = true;
            }
        }

        // Their jets while they spray.
        remote.JetCount = 0;
        if ((bytes[5] & 2) != 0 && bytes.Length > at)
        {
            var count = Math.Min((int)bytes[at++], 3);
            for (var index = 0; index < count && bytes.Length >= at + 18; index++)
            {
                remote.JetOrigin[index] = new Vector3(BitConverter.ToSingle(bytes, at), BitConverter.ToSingle(bytes, at + 4), BitConverter.ToSingle(bytes, at + 8));
                remote.JetDirection[index] = new Vector3(ReadShort(bytes, at + 12), ReadShort(bytes, at + 14), ReadShort(bytes, at + 16)).normalized;
                at += 18;
                remote.JetCount = index + 1;
            }

            remote.JetTime = now;
        }

        // Their case details.
        remote.CaseDetails = false;
        if ((bytes[5] & 4) != 0 && bytes.Length >= at + 12 + 8 + 12 + 8 + 4 + 12 + 8 + 2)
        {
            remote.ExtensionLocal = ReadVector(bytes, at);
            remote.ExtensionTurn = ReadTurn(bytes, at + 12);
            remote.SoapLocal = ReadVector(bytes, at + 20);
            remote.SoapTurn = ReadTurn(bytes, at + 32);
            remote.NextWasherId = BitConverter.ToInt32(bytes, at + 40);
            remote.NextLocal = ReadVector(bytes, at + 44);
            remote.NextTurn = ReadTurn(bytes, at + 56);
            remote.NextGrow = bytes[at + 64] / 255f;
            var length = bytes[at + 65];
            at += 66;
            remote.NextSkin = length > 0 && bytes.Length >= at + length ? System.Text.Encoding.ASCII.GetString(bytes, at, length) : null;
            at += length;
            remote.CaseDetails = true;
        }

        // Their hands' turn on the body (older builds don't send it).
        remote.HandTurnKnown = 0;
        if ((bytes[5] & 8) != 0 && bytes.Length >= at + 17)
        {
            remote.HandTurnKnown = bytes[at] & 3;
            remote.HandTurnTarget[0] = ReadTurn(bytes, at + 1);
            remote.HandTurnTarget[1] = ReadTurn(bytes, at + 9);
            at += 17;
        }

        // Their backpack's turn inside the case.
        if ((bytes[5] & 16) != 0 && bytes.Length >= at + 8)
        {
            remote.PackTurn = ReadTurn(bytes, at);
            remote.PackTurnKnown = true;
            at += 8;
        }

        // Their nozzle's rotation round the washer.
        remote.RollKnown = false;
        if ((bytes[5] & 32) != 0 && bytes.Length >= at + 4)
        {
            remote.Roll = BitConverter.ToSingle(bytes, at);
            remote.RollKnown = !float.IsNaN(remote.Roll) && !float.IsInfinity(remote.Roll);
            at += 4;
        }

        // Their nozzle mount's turn on the washer.
        remote.NozzleTurnKnown = false;
        if ((bytes[5] & 64) != 0 && bytes.Length >= at + 8)
        {
            remote.NozzleTurn = ReadTurn(bytes, at);
            remote.NozzleTurnKnown = true;
            at += 8;
        }

        // Their glove under the case.
        remote.GloveKnown = false;
        if ((bytes[5] & 128) != 0 && bytes.Length >= at + 24)
        {
            remote.GloveLocal = ReadVector(bytes, at);
            remote.TieLocal = ReadVector(bytes, at + 12);
            remote.GloveKnown = true;
            at += 24;
            remote.GloveHand = bytes.Length > at ? bytes[at++] : 0;
        }
    }

    // Each hand turned on the body the way that player holds it, whatever
    // this machine's arm twist bones did. Smoothed like the joints (smooth
    // true, in the late update), or the last smoothed turn again just before
    // drawing.
    private void TurnHands(Remote remote, Rig rig, float t, bool smooth)
    {
        if (remote.HandTurnKnown == 0 || remote.Character is null || remote.Character == null)
            return;
        var root = remote.Character.transform;
        for (var side = 0; side < 2; side++)
        {
            if ((remote.HandTurnKnown & (1 << side)) == 0)
                continue;
            var hand = rig.Bones[side == 0 ? LeftHandSlot : RightHandSlot];
            if (hand is null || hand == null)
                continue;
            if (smooth)
            {
                remote.HandTurn[side] = remote.HandTurnSet[side]
                    ? Quaternion.Slerp(remote.HandTurn[side], remote.HandTurnTarget[side], t)
                    : remote.HandTurnTarget[side];
                remote.HandTurnSet[side] = true;
            }
            else if (!remote.HandTurnSet[side])
            {
                continue;
            }

            var want = root.rotation * remote.HandTurn[side];
            if (smooth && handTurnLogs < 6 && Time.unscaledTime >= nextHandTurnLog)
            {
                // Evidence for the fix: how far this machine's arm left the hand.
                var off = Quaternion.Angle(hand.rotation, want);
                if (off > 10f)
                {
                    handTurnLogs++;
                    nextHandTurnLog = Time.unscaledTime + 3f;
                    log.Msg($"body sync: player {remote.Character.OwnerClientId}'s {(side == 0 ? "left" : "right")} hand was {off:0} deg off how they hold it; turned back");
                }
            }

            hand.rotation = want;
        }
    }

    private int handTurnLogs;
    private float nextHandTurnLog;

    // The held object to that player's hand, just before drawing (after the
    // game has put it where its copy of that player would hold it).
    private void PlaceGrabbed(Remote remote, Rig rig)
    {
        if (!remote.Grabbing)
            return;
        var hand = rig.Bones[remote.GrabRight ? RightHandSlot : LeftHandSlot];
        if (hand is null || hand == null)
            return;
        if (remote.GrabItem is null || remote.GrabItem == null)
        {
            remote.GrabItem = null;
            if (Time.unscaledTime < remote.NextGrabLook)
                return;
            remote.NextGrabLook = Time.unscaledTime + 0.25f;
            var manager = Manager();
            var spawned = manager is null ? null : Il2CppMLAPI.Spawning.NetworkSpawnManager.SpawnedObjects;
            if (spawned is null || !spawned.TryGetValue(remote.GrabId, out var network) || network is null || network == null)
                return;
            remote.GrabItem = network.transform;
            if (grabShownLogs++ < 5)
                log.Msg($"body sync: holding \"{network.name}\" in a player's {(remote.GrabRight ? "right" : "left")} hand");
        }

        OnHand(rig, remote.Character!.transform, remote.GrabTrack, remote.GrabItem);
    }

    private int grabShownLogs;
}
