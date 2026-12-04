using System.Globalization;
using System.Reflection;
using System.Text;
using Il2CppPWS;
using MelonLoader;
using UnityEngine;

namespace PowerWashVR.Game;

// VR's graphics and gameplay settings, kept apart from your own (flat) ones.
//
// PowerWash Simulator keeps its settings in one object (PwsSettings: the
// graphics in SavedGraphicsSettings, the gameplay in GameSettings) that
// PwsSettings.Save writes to one PlayerPrefs entry. While VR runs:
//
//   - your own values are copied aside when VR starts (and to FlatSettings.txt,
//     so a crash cannot lose them) and VR's own values are put in place
//     (VrVideoSettings.txt / VrGameplaySettings.txt; Medium-ish defaults the
//     first time);
//   - every save writes VR's values to the mod's files, and the game's entry
//     gets your own values (Patches: before PwsSettings.Save your values go in,
//     after it VR's come back);
//   - when VR stops or the game closes, your own values go back in place.
//
// A marker file is kept while VR's values are in the game's memory; if it is
// still there at the next start (a crash), your own values are put back.
internal sealed class VrSettings
{
    private const string VideoHeader = "# PowerWash VR video settings v1 (PowerWash Simulator)";
    private const string GameplayHeader = "# PowerWash VR gameplay settings v1 (PowerWash Simulator)";
    private const string SoundHeader = "# PowerWash VR sound settings v1 (PowerWash Simulator)";

    internal static VrSettings? Current { get; private set; }
    internal static bool Applying;
    internal static bool Quitting { get; private set; }

    // Kept for the second game's code paths that ask.
    internal static bool UnfilteredOptions;
    internal static bool KeepsGameFileClosed => false;

    private readonly MelonLogger.Instance log;
    private readonly string directory;
    private readonly string videoPath, gameplayPath, flatPath, markerPath, soundPath, backupPath;
    private Dictionary<string, string> flatSound = new();
    private string? gameEntry;

    private bool active;
    private bool flatRecovered;
    private float nextTry;
    private int failures;
    private float nextPoll;
    private int loggedResolutionSkips;
    private float loggedRenderScale = -1f;
    private string lastPipeline = "";

    // Your own values, as text, captured when VR started.
    private Dictionary<string, string> flatVideo = new(), flatGameplay = new();
    private PwsSettings? settings;

    // Property names never copied (identity, derived or object references).
    private static readonly HashSet<string> Skip = new(StringComparer.Ordinal)
    {
        "Name", "PlatformConditional", "InspectorTitle", "URPAssetCount", "MinResolutionWidth", "MinResolutionHeight",
        "DefaultMipmapMemoryBudget", "m_previousScreenDisplayIndex", "Language", "DefaultDirtHighlightDuration",
    };

    // Window and screen choices stay your own: they mean nothing in the headset.
    private static readonly HashSet<string> FlatOnly = new(StringComparer.Ordinal)
    {
        "Resolution", "DisplayScreenIndex", "m_fullScreenMode", "FullScreenMode", "MaxFrameRate", "VSyncCount",
    };

    private int capLogs;

    internal VrSettings(MelonLogger.Instance log)
    {
        this.log = log;
        directory = Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "PowerWashVR");
        videoPath = Path.Combine(directory, "VrVideoSettings.txt");
        gameplayPath = Path.Combine(directory, "VrGameplaySettings.txt");
        flatPath = Path.Combine(directory, "FlatSettings.txt");
        markerPath = Path.Combine(directory, "vr-settings.marker");
        soundPath = Path.Combine(directory, "VrSoundSettings.txt");
        backupPath = Path.Combine(directory, "GameSettingsBackup.txt");
    }

    internal bool Active => active;

    private static PwsSettings? Live()
    {
        try
        {
            if (!SaveManager.HasInstance)
                return null;
            var manager = SaveManager.Instance;
            if (manager is null || manager == null || !manager.Initialized)
                return null;
            var live = manager.Settings;
            return live is null || live.GraphicalSettings is null || live.GameplaySettings is null ? null : live;
        }
        catch
        {
            return null;
        }
    }

    internal void Update(GameState state, Settings modSettings, bool vr)
    {
        if (!vr)
        {
            if (active)
                End(save: true);
            return;
        }

        var now = Time.unscaledTime;
        if (!active)
        {
            if (now >= nextTry && failures < 30)
            {
                nextTry = now + 1f;
                Begin();
            }

            return;
        }

        if (now >= nextPoll)
        {
            nextPoll = now + 0.25f;
            ReadVibration();
            if (Patches.ResolutionSkips != loggedResolutionSkips)
            {
                loggedResolutionSkips = Patches.ResolutionSkips;
                if (loggedResolutionSkips <= 10)
                    log.Msg($"settings: the game set the window resolution; left alone in VR ({loggedResolutionSkips} so far)");
            }

            if (Patches.DeferredRenderScale >= 0f && Patches.DeferredRenderScale != loggedRenderScale)
            {
                loggedRenderScale = Patches.DeferredRenderScale;
                log.Msg($"settings: render scale {loggedRenderScale:0.##} kept for the next start (changing it in VR crashes the game)");
            }

            if (Patches.PipelineApplied != lastPipeline)
            {
                lastPipeline = Patches.PipelineApplied;
                log.Msg($"settings: graphics applied in place (no pipeline swap in VR): {lastPipeline}");
            }

            if (QualitySettings.vSyncCount != 0)
                QualitySettings.vSyncCount = 0;
            // The game's own frame cap (your flat Max Frame Rate) is set again
            // by the game at times; in the headset the runtime paces frames,
            // so any cap is cleared (the user felt a cap, 2026-11-30).
            if (Application.targetFrameRate != -1)
            {
                if (capLogs++ < 3)
                    log.Msg($"settings: the game capped the frame rate at {Application.targetFrameRate}; cleared in VR");
                Application.targetFrameRate = -1;
            }
        }
    }

    // Before the XR session starts: VR's values go in and the game applies
    // them its own way (pipeline asset, render scale, anti-aliasing), which is
    // only safe while no headset is rendering. Done once the task finishes.
    private Il2CppSystem.Threading.Tasks.Task? prepareTask;
    private float prepareDeadline;

    internal bool Prepare()
    {
        if (active)
            return true;
        Begin(full: true);
        prepareDeadline = Time.unscaledTime + 15f;
        return active;
    }

    internal bool PrepareDone
    {
        get
        {
            if (!active)
                return true;
            try
            {
                if (prepareTask is null || prepareTask.IsCompleted)
                    return true;
            }
            catch
            {
                return true;
            }
            return Time.unscaledTime > prepareDeadline;
        }
    }

    private void Begin(bool full = false)
    {
        var live = Live();
        if (live is null)
            return;

        try
        {
            settings = live;
            Directory.CreateDirectory(directory);
            GuardGameEntry(live);
            flatVideo = Read(live.GraphicalSettings);
            flatGameplay = Read(live.GameplaySettings);
            flatSound = Read(live.SoundSettings);
            WriteFile(flatPath, "# PowerWash VR - your own (non-VR) settings, put back after VR", flatVideo, flatGameplay);
            File.WriteAllText(markerPath, DateTime.Now.ToString("O"));

            var video = ReadFile(videoPath, out var videoFound);
            var gameplay = ReadFile(gameplayPath, out var gameplayFound);
            if (!videoFound)
            {
                video = new Dictionary<string, string>(flatVideo);
                FirstRunDefaults(video);
                log.Msg("settings: first VR run, Medium defaults for VR's graphics");
            }
            // The game's own ambient occlusion: always off in VR, whatever
            // was saved (a quality preset could turn it back on).
            video["AmbientOcclusionEnabled"] = "False";
            if (!gameplayFound)
                gameplay = new Dictionary<string, string>(flatGameplay);
            var sound = ReadFile(soundPath, out var soundFound);
            if (!soundFound)
                sound = new Dictionary<string, string>(flatSound);
            Write(live.SoundSettings, sound, vrSide: true);
            try
            {
                live.ApplySettings(false, true, false);
            }
            catch
            {
                // Sound as it was then.
            }

            var applied = Write(live.GraphicalSettings, video, vrSide: true) + Write(live.GameplaySettings, gameplay, vrSide: true);
            live.GameplaySettings.Apply();
            if (full)
                prepareTask = live.GraphicalSettings.Apply(new Il2CppSystem.Threading.CancellationToken());
            else
                ApplyGraphicsInPlace(live.GraphicalSettings);
            log.Msg($"settings: VR settings active ({applied} VR setting(s) loaded; your own kept apart from the game's)");

            active = true;
            Current = this;
            ReadVibration();
        }
        catch (Exception exception)
        {
            failures++;
            log.Warning($"settings: VR settings not set up ({exception.GetType().Name}: {exception.Message})");
        }
    }

    // Medium-like values for the headset: it renders twice at a high resolution.
    private static void FirstRunDefaults(Dictionary<string, string> video)
    {
        video["AmbientOcclusionEnabled"] = "False";
        video["BloomEnabled"] = "True";
        video["URPCustom_ShadowDistance"] = "60";
        video["URPCustom_AAQuality"] = "2";
        video["URPCustom_RenderScale"] = "1";
        video["HasCustomOverrides"] = "True";
    }

    // VR's graphics without the game's Apply: it swaps the render pipeline
    // asset and changes the render scale and anti-aliasing, and any of those
    // under a running XR session re-creates the eye buffers and crashes Unity.
    // What can change in place is applied; the rest takes effect from the
    // next start (the game applies its settings before VR starts).
    internal static string ApplyGraphicsInPlace(SavedGraphicsSettings graphics)
    {
        try
        {
            var asset = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline
                ?.TryCast<UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset>();
            if (asset is not null && asset != null && graphics.HasCustomOverrides && graphics.URPCustom_ShadowDistance > 0f)
                asset.shadowDistance = graphics.URPCustom_ShadowDistance;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            return asset is null ? "no pipeline asset" : $"shadow distance {asset.shadowDistance:0} on \"{asset.name}\"";
        }
        catch (Exception exception)
        {
            return $"failed ({exception.GetType().Name})";
        }
    }

    // Before the game saves: VR's values to the mod's files, your own values
    // into the object the game is about to write.
    internal void BeforeGameSave(PwsSettings live)
    {
        if (!active || live is null)
            return;
        try
        {
            var video = Read(live.GraphicalSettings);
            var gameplay = Read(live.GameplaySettings);
            WriteFile(videoPath, VideoHeader, video, null);
            WriteFile(gameplayPath, GameplayHeader, gameplay, null);
            var sound = Read(live.SoundSettings);
            WriteFile(soundPath, SoundHeader, sound, null);
            pendingVideo = video;
            pendingGameplay = gameplay;
            pendingSound = sound;
            Write(live.SoundSettings, flatSound, vrSide: false);
            Write(live.GraphicalSettings, flatVideo, vrSide: false);
            Write(live.GameplaySettings, flatGameplay, vrSide: false);
        }
        catch (Exception exception)
        {
            log.Warning($"settings: save split failed ({exception.GetType().Name}: {exception.Message})");
        }
    }

    private Dictionary<string, string>? pendingVideo, pendingGameplay, pendingSound;

    // After it saved: VR's values back in memory (unless VR is ending).
    internal void AfterGameSave(PwsSettings live)
    {
        if (!active || live is null || Quitting)
            return;
        try
        {
            if (pendingVideo is not null)
                Write(live.GraphicalSettings, pendingVideo, vrSide: true);
            if (pendingGameplay is not null)
                Write(live.GameplaySettings, pendingGameplay, vrSide: true);
            if (pendingSound is not null)
                Write(live.SoundSettings, pendingSound, vrSide: true);
            // Whatever the game wrote, its own entry goes back exactly as it
            // was before VR: VR's settings live only in the mod's files.
            RestoreGameEntry();
            log.Msg("settings: the game saved its settings; your own settings left untouched, VR's kept in the mod's files");
        }
        finally
        {
            pendingVideo = pendingGameplay = pendingSound = null;
        }
    }

    internal void SaveVr()
    {
        var live = settings;
        if (!active || live is null)
            return;
        WriteFile(videoPath, VideoHeader, Read(live.GraphicalSettings), null);
        WriteFile(gameplayPath, GameplayHeader, Read(live.GameplaySettings), null);
        WriteFile(soundPath, SoundHeader, Read(live.SoundSettings), null);
    }

    internal void Shutdown()
    {
        Quitting = true;
        if (active)
            End(save: true);
    }

    private void End(bool save)
    {
        active = false;
        Current = null;
        var live = settings;
        if (live is null)
            return;
        try
        {
            SaveVr();
            Write(live.GraphicalSettings, flatVideo, vrSide: false);
            Write(live.GameplaySettings, flatGameplay, vrSide: false);
            Write(live.SoundSettings, flatSound, vrSide: false);
            try
            {
                live.ApplySettings(false, true, false);
            }
            catch
            {
            }

            if (save)
                live.Save();
            RestoreGameEntry();
            DeleteMarker();
            DeleteBackup();
            log.Msg("settings: VR stopped; your own settings are back in place");
        }
        catch (Exception exception)
        {
            log.Warning($"settings: flat settings not restored ({exception.GetType().Name}: {exception.Message}); a flat start will try again");
        }
    }

    // Without VR: after a VR session that never finished, your own values
    // come back from FlatSettings.txt (once).
    internal bool RecoverFlat()
    {
        if (flatRecovered)
            return true;
        if (!File.Exists(markerPath))
        {
            flatRecovered = true;
            return true;
        }

        var live = Live();
        if (live is null)
            return false;

        flatRecovered = true;
        try
        {
            var all = ReadFile(flatPath, out var found);
            if (!found)
            {
                DeleteMarker();
                return true;
            }

            var restored = Write(live.GraphicalSettings, all, vrSide: false) + Write(live.GameplaySettings, all, vrSide: false);
            live.ApplySettings(true, false, true);
            live.Save();
            if (File.Exists(backupPath))
            {
                gameEntry = File.ReadAllText(backupPath);
                RestoreGameEntry();
                DeleteBackup();
            }

            DeleteMarker();
            log.Msg($"settings: the last VR session did not finish; {restored} of your own setting(s) put back from {Path.GetFileName(flatPath)}");
        }
        catch (Exception exception)
        {
            log.Warning($"settings: your own settings not recovered ({exception.GetType().Name}: {exception.Message})");
        }

        return true;
    }

    // The in-game vibration choice scales the controllers' rumble.
    private void ReadVibration()
    {
        try
        {
            var gameplay = settings?.GameplaySettings;
            if (gameplay is null)
                return;
            Haptics.UserScale = gameplay.VibrationEnabled ? Mathf.Clamp01(gameplay.ControllerVibrationStrength) : 0f;
        }
        catch
        {
        }
    }

    // The mod's own settings have no rows in this game's menus.
    internal bool Click(GameObject target) => false;

    // ---- The game's own settings entry, kept exactly as it was ----
    // Its saved settings string is copied to GameSettingsBackup.txt when VR
    // starts. Every time the game saves during VR, and when VR stops, the
    // entry is put back to that copy, so the game's own settings are never
    // changed by VR. After a crash the copy is still there and is put back
    // on the next start, before anything else.
    private static string Key()
    {
        try
        {
            var key = PwsSettings.PlayerPrefsKey;
            return string.IsNullOrEmpty(key) ? "" : key;
        }
        catch
        {
            return "";
        }
    }

    private void GuardGameEntry(PwsSettings live)
    {
        var key = Key();
        if (key.Length == 0)
            return;
        try
        {
            if (File.Exists(backupPath))
            {
                // The last VR session did not finish: its copy is the truth.
                gameEntry = File.ReadAllText(backupPath);
                RestoreGameEntry();
                try
                {
                    live.Load();
                }
                catch
                {
                    // In memory as it was; the entry itself is right.
                }

                log.Msg("settings: your own settings put back from the last unfinished VR session");
                return;
            }

            if (!PlayerPrefs.HasKey(key))
                return;
            gameEntry = PlayerPrefs.GetString(key);
            File.WriteAllText(backupPath, gameEntry);
        }
        catch (Exception exception)
        {
            log.Warning($"settings: the game's settings entry not backed up ({exception.GetType().Name})");
        }
    }

    private void RestoreGameEntry()
    {
        var key = Key();
        if (key.Length == 0 || gameEntry is null)
            return;
        try
        {
            if (PlayerPrefs.GetString(key) != gameEntry)
            {
                PlayerPrefs.SetString(key, gameEntry);
                PlayerPrefs.Save();
            }
        }
        catch
        {
            // Next save.
        }
    }

    private void DeleteBackup()
    {
        gameEntry = null;
        try
        {
            if (File.Exists(backupPath))
                File.Delete(backupPath);
        }
        catch
        {
        }
    }

    private void DeleteMarker()
    {
        try
        {
            if (File.Exists(markerPath))
                File.Delete(markerPath);
        }
        catch
        {
        }
    }

    // ---- value copying through the interop properties --------------------

    private static IEnumerable<PropertyInfo> Copyable(Type type)
    {
        foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
        {
            if (!property.CanRead || !property.CanWrite || property.GetIndexParameters().Length > 0)
                continue;
            if (Skip.Contains(property.Name))
                continue;
            var kind = property.PropertyType;
            if (kind == typeof(bool) || kind == typeof(int) || kind == typeof(float) || kind == typeof(string) || kind.IsEnum)
                yield return property;
        }
    }

    private static Dictionary<string, string> Read(Il2CppSystem.Object target)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in Copyable(target.GetType()))
        {
            try
            {
                var value = property.GetValue(target);
                if (value is not null)
                    values[property.Name] = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            }
            catch
            {
            }
        }

        return values;
    }

    private static int Write(Il2CppSystem.Object target, Dictionary<string, string> values, bool vrSide)
    {
        // HDR is always off in VR (the eye buffers are not HDR targets).
        if (vrSide)
        {
            values["URPCustom_HDREnabled"] = "False";
            // Nobody looks at the window in VR: the mouse is never locked to it.
            values["LockCursor"] = "False";
        }
        var count = 0;
        foreach (var property in Copyable(target.GetType()))
        {
            if (vrSide && FlatOnly.Contains(property.Name))
                continue;
            if (!values.TryGetValue(property.Name, out var text))
                continue;
            try
            {
                object value;
                var kind = property.PropertyType;
                if (kind.IsEnum)
                    value = Enum.Parse(kind, text);
                else if (kind == typeof(string))
                    value = text;
                else
                    value = Convert.ChangeType(text, kind, CultureInfo.InvariantCulture);
                property.SetValue(target, value);
                count++;
            }
            catch
            {
            }
        }

        return count;
    }

    private static void WriteFile(string path, string header, Dictionary<string, string> first, Dictionary<string, string>? second)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var text = new StringBuilder();
            text.AppendLine(header);
            foreach (var (key, value) in first)
                text.Append(key).Append('=').AppendLine(value);
            if (second is not null)
            {
                foreach (var (key, value) in second)
                    text.Append(key).Append('=').AppendLine(value);
            }

            File.WriteAllText(path, text.ToString());
        }
        catch
        {
        }
    }

    private static Dictionary<string, string> ReadFile(string path, out bool found)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        found = false;
        try
        {
            if (!File.Exists(path))
                return values;
            foreach (var line in File.ReadAllLines(path))
            {
                if (line.StartsWith('#'))
                    continue;
                var split = line.IndexOf('=');
                if (split <= 0)
                    continue;
                values[line[..split]] = line[(split + 1)..];
            }

            found = values.Count > 0;
        }
        catch
        {
        }

        return values;
    }
}
