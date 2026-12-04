using UnityEngine;

namespace PowerWashVR;

// Unity 2020.3 (PowerWash Simulator) lacks a few Transform calls the mod was
// written with on Unity 6; these extensions stand in for them.
internal static class Compat
{
    internal static void GetLocalPositionAndRotation(this Transform transform, out Vector3 position, out Quaternion rotation)
    {
        position = transform.localPosition;
        rotation = transform.localRotation;
    }

    internal static void GetPositionAndRotation(this Transform transform, out Vector3 position, out Quaternion rotation)
    {
        position = transform.position;
        rotation = transform.rotation;
    }

    internal static void SetLocalPositionAndRotation(this Transform transform, Vector3 position, Quaternion rotation)
    {
        transform.localPosition = position;
        transform.localRotation = rotation;
    }

    // Object.FindObjectsByType<T> (Unity 2021.3+): every loaded, active T.
    internal static T[] FindAll<T>() where T : UnityEngine.Object
    {
        var found = UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<T>());
        if (found is null)
            return Array.Empty<T>();
        var result = new List<T>(found.Length);
        foreach (var item in found)
        {
            var typed = item is null ? null : item.TryCast<T>();
            if (typed is not null)
                result.Add(typed);
        }
        return result.ToArray();
    }

    // The first game keeps the prefab on each equipment kind, not on the base.
    internal static UnityEngine.AddressableAssets.AssetReferenceGameObject? PrefabOf(Il2CppPWS.BaseEquipmentData data)
    {
        if (data is null)
            return null;
        var nozzle = data.TryCast<Il2CppPWS.NozzleData>();
        if (nozzle is not null)
            return nozzle.Prefab;
        var extension = data.TryCast<Il2CppPWS.ExtensionData>();
        if (extension is not null)
            return extension.Prefab;
        var washer = data.TryCast<Il2CppPWS.PowerWasherData>();
        return washer?.Prefab;
    }

    // The first game keeps the washer's compatible attachments in dictionaries.
    internal static Il2CppSystem.Collections.Generic.List<Il2CppPWS.ExtensionData> CompatibleExtensions(this Il2CppPWS.WasherConfiguration configuration)
    {
        var sorted = new List<Il2CppPWS.ExtensionData>();
        var all = configuration.m_compatibleExtensions;
        if (all is not null)
        {
            foreach (var entry in all)
            {
                if (entry.Value is not null)
                    sorted.Add(entry.Value);
            }
        }
        sorted.Sort((a, b) => a.UniqueId.CompareTo(b.UniqueId));
        return ToIl2Cpp(sorted);
    }

    internal static Il2CppSystem.Collections.Generic.List<Il2CppPWS.NozzleData> CompatibleNozzles(this Il2CppPWS.WasherConfiguration configuration)
    {
        var sorted = new List<Il2CppPWS.NozzleData>();
        var all = configuration.m_compatibleNozzles;
        if (all is not null)
        {
            foreach (var entry in all)
            {
                if (entry.Value is not null)
                    sorted.Add(entry.Value);
            }
        }
        sorted.Sort((a, b) => a.UniqueId.CompareTo(b.UniqueId));
        return ToIl2Cpp(sorted);
    }

    // Owned (bought or unlocked) equipment, as the first game's shop knows it.
    internal static bool IsOwned(this Il2CppPWS.ConfigurationManager configuration, Il2CppPWS.BaseEquipmentData data)
    {
        var manager = Il2CppPWS.GameStateManager.Instance;
        return manager is null || manager == null || manager.IsEquipmentUnlocked(data);
    }

    // The second game's names were LocalizedStrings; the first game's are text.
    internal static string GetLocalizedString(this string text) => text;

    private static Il2CppSystem.Collections.Generic.List<T> ToIl2Cpp<T>(List<T> items) where T : Il2CppSystem.Object
    {
        var list = new Il2CppSystem.Collections.Generic.List<T>();
        foreach (var item in items)
            list.Add(item);
        return list;
    }
}
