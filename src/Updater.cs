using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MelonLoader;

namespace PowerWashVR;

// Mod auto-updates (on unless "Mod Auto-Updates" is switched off in the VR
// settings). At game start, in the background, the newest release of the mod's
// GitHub repository is looked up. When its tag is a higher version than the
// one running, its "Update-Files.zip" is downloaded and its files are put into
// the game folder; they are used from the next game start.
//
// Update-Files.zip holds files at their place in the game folder, e.g.
// "Mods/PowerWashVR.dll". Only files under Mods\ and UserLibs\ are written.
// A loaded DLL can't be overwritten, but it can be renamed: the running one is
// moved aside as "<name>.old" (deleted at the next start) and the new one put
// in its place. If even that fails, a small script finishes the copy once the
// game has closed.
//
// Nothing about the player is sent: one request to GitHub's public API with a
// generic client name, and the download. While the repository is private,
// GitHub answers "not found" and nothing happens.
internal static class Updater
{
    private const string Repository = "Minibattle/PowerWash-Simulator-PCVR-Mod";
    private const string AssetName = "Update-Files.zip";
    private static readonly string[] AllowedFolders = { "Mods", "UserLibs" };

    internal static void Start(Settings settings, MelonLogger.Instance log)
    {
        CleanUp(log);
        if (!settings.ModAutoUpdates)
        {
            log.Msg("update: Mod Auto-Updates is off; not checking for a newer version");
            return;
        }

        Task.Run(async () =>
        {
            try
            {
                await Check(log);
            }
            catch (Exception exception)
            {
                log.Warning($"update: check failed ({exception.GetType().Name}: {exception.Message}); the mod runs as it is");
            }
        });
    }

    private static string GameFolder => MelonLoader.Utils.MelonEnvironment.GameRootDirectory;

    // "<file>.old" left by the last update.
    private static void CleanUp(MelonLogger.Instance log)
    {
        foreach (var folder in AllowedFolders)
        {
            var path = Path.Combine(GameFolder, folder);
            if (!Directory.Exists(path))
                continue;
            foreach (var old in Directory.GetFiles(path, "*.old"))
            {
                try
                {
                    File.Delete(old);
                }
                catch
                {
                    // Next start.
                }
            }
        }
    }

    // "v1.2", "1.2.3", "V1.2-beta": the numbers, as far as they go.
    internal static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        text = text.Trim();
        if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            text = text.Substring(1);
        var end = 0;
        while (end < text.Length && (char.IsDigit(text[end]) || text[end] == '.'))
            end++;
        var parts = text.Substring(0, end).Split('.', StringSplitOptions.RemoveEmptyEntries).Take(4).ToList();
        if (parts.Count == 0)
            return null;
        while (parts.Count < 2)
            parts.Add("0");
        return Version.TryParse(string.Join(".", parts), out var version) ? version : null;
    }

    // Missing parts count as 0, so 1.0 and 1.0.0 are the same version.
    private static Version Normal(Version version) =>
        new(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));

    private static async Task Check(MelonLogger.Instance log)
    {
        var running = ParseVersion(Mod.Version);
        if (running is null)
        {
            log.Warning($"update: the running version \"{Mod.Version}\" is not a version number; not checking");
            return;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PowerWashVR-Updater");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        using var response = await http.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest");
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            log.Msg("update: no published release found (none yet, or the repository is private)");
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            log.Msg($"update: GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}; not updating this time");
            return;
        }

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var release = json.RootElement;
        var tag = release.TryGetProperty("tag_name", out var tagValue) ? tagValue.GetString() : null;
        var newest = ParseVersion(tag);
        if (newest is null)
        {
            log.Msg($"update: the newest release's tag \"{tag}\" is not a version number; not updating");
            return;
        }

        if (Normal(newest) <= Normal(running))
        {
            log.Msg($"update: up to date (running {Mod.Version}, newest release {tag})");
            return;
        }

        string? url = null;
        string? digest = null;
        if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nameValue) ? nameValue.GetString() : null;
                if (!string.Equals(name, AssetName, StringComparison.OrdinalIgnoreCase))
                    continue;
                url = asset.TryGetProperty("browser_download_url", out var urlValue) ? urlValue.GetString() : null;
                // GitHub lists a SHA-256 for release files; checked when present.
                digest = asset.TryGetProperty("digest", out var digestValue) && digestValue.ValueKind == JsonValueKind.String
                    ? digestValue.GetString() : null;
                break;
            }
        }

        if (url is null)
        {
            log.Warning($"update: release {tag} is newer than {Mod.Version} but has no {AssetName}; not updating");
            return;
        }

        log.Msg($"update: release {tag} is newer than the running {Mod.Version}; downloading {AssetName}");
        var bytes = await http.GetByteArrayAsync(url);
        if (digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            var actual = Convert.ToHexString(SHA256.HashData(bytes));
            if (!string.Equals(actual, digest.Substring(7), StringComparison.OrdinalIgnoreCase))
            {
                log.Warning($"update: {AssetName} does not match GitHub's checksum; nothing was changed");
                return;
            }
        }

        Install(bytes, tag!, log);
    }

    private static void Install(byte[] bytes, string tag, MelonLogger.Instance log)
    {
        var game = Path.GetFullPath(GameFolder);
        var staged = new List<(string Target, string New)>();
        using (var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
        {
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                    continue;
                var relative = Relative(entry.FullName);
                if (relative is null)
                {
                    log.Warning($"update: skipped \"{entry.FullName}\" (only files under Mods or UserLibs are installed)");
                    continue;
                }

                var target = Path.GetFullPath(Path.Combine(game, relative));
                if (!target.StartsWith(game + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    log.Warning($"update: skipped \"{entry.FullName}\" (outside the game folder)");
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var fresh = target + ".new";
                entry.ExtractToFile(fresh, true);
                staged.Add((target, fresh));
            }
        }

        if (staged.Count == 0)
        {
            log.Warning($"update: {AssetName} of {tag} had no files to install; nothing was changed");
            return;
        }

        // Every file is in place next to its target before any is swapped.
        var later = new List<(string Target, string New)>();
        foreach (var (target, fresh) in staged)
        {
            try
            {
                if (File.Exists(target))
                    File.Move(target, target + ".old", true);
                File.Move(fresh, target, true);
            }
            catch (Exception exception)
            {
                log.Msg($"update: \"{Path.GetFileName(target)}\" is in use ({exception.GetType().Name}); finished once the game closes");
                later.Add((target, fresh));
            }
        }

        if (later.Count > 0)
            FinishAfterExit(later, log);

        log.Msg($"update: PowerWash VR {tag} installed ({staged.Count} file(s)); it is used from the next game start");
    }

    // A zip path to a game-folder path: "Mods/PowerWashVR.dll", also inside
    // one wrapping folder ("Update-Files/Mods/..."). Null when not allowed.
    private static string? Relative(string path)
    {
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Any(part => part == ".." || part == "." || part.Contains(':')))
            return null;
        if (parts.Count > 2 && !AllowedFolders.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
            parts.RemoveAt(0);
        if (parts.Count < 2 || !AllowedFolders.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
            return null;
        return Path.Combine(parts.ToArray());
    }

    // A hidden script that waits for the game to close, then moves the new
    // files into place.
    private static void FinishAfterExit(List<(string Target, string New)> files, MelonLogger.Instance log)
    {
        try
        {
            var script = Path.Combine(Path.GetTempPath(), $"PowerWashVR-update-{Guid.NewGuid():N}.cmd");
            var lines = new List<string>
            {
                "@echo off",
                ":wait",
                "tasklist /FI \"IMAGENAME eq PowerWashSimulator.exe\" | find /I \"PowerWashSimulator.exe\" >nul && (timeout /t 2 /nobreak >nul & goto wait)",
            };
            foreach (var (target, fresh) in files)
                lines.Add($"move /Y \"{fresh}\" \"{target}\" >nul");
            lines.Add("del \"%~f0\"");
            File.WriteAllLines(script, lines);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c \"{script}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            });
        }
        catch (Exception exception)
        {
            log.Warning($"update: could not set up finishing after the game closes ({exception.GetType().Name}); the update is left as .new files");
        }
    }
}
