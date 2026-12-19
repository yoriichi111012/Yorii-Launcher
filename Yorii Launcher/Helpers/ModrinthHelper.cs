using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Yorii_Launcher.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Yorii_Launcher.Helpers
{
    public enum ModrinthProjectKind
    {
        Mod,
        ResourcePack,
        Modpack
    }

    public enum InstallOutcome
    {
        Installed,
        NoCompatibleVersion,
        Failed
    }

    public static class ModrinthHelper
    {
        private static readonly Dictionary<string, string> responseCache = [];
        private static readonly List<string> cacheOrder = [];
        private const int MaxCacheSize = 100;
        private const int ManagedFileIconSize = 40;

        public static string GetProjectType(ModrinthProjectKind kind) => kind switch
        {
            ModrinthProjectKind.Mod => "mod",
            ModrinthProjectKind.ResourcePack => "resourcepack",
            ModrinthProjectKind.Modpack => "modpack",
            _ => "mod"
        };

        public static string GetModrinthPath(ModrinthProjectKind kind) => kind switch
        {
            ModrinthProjectKind.Mod => "mod",
            ModrinthProjectKind.ResourcePack => "resourcepack",
            ModrinthProjectKind.Modpack => "modpack",
            _ => "mod"
        };

        public static string GetInstallFolder(ModrinthProjectKind kind)
        {
            var minecraftPath = SettingsManager.Current.GetActiveMinecraftPath();
            var folderName = kind switch
            {
                ModrinthProjectKind.Mod => "mods",
                ModrinthProjectKind.ResourcePack => "resourcepacks",
                ModrinthProjectKind.Modpack => "modpacks",
                _ => "mods"
            };

            return Path.Combine(minecraftPath, folderName);
        }

        public static string GetExpectedExtension(ModrinthProjectKind kind) => kind switch
        {
            ModrinthProjectKind.Mod => ".jar",
            ModrinthProjectKind.ResourcePack => ".zip",
            ModrinthProjectKind.Modpack => ".mrpack",
            _ => ".jar"
        };

        public static string? GetLoader(ModrinthProjectKind kind) => kind switch
        {
            ModrinthProjectKind.Mod => GetActiveModLoader(),
            ModrinthProjectKind.ResourcePack => "minecraft",
            _ => null
        };

        // the loader of the currently selected version. version names carry the
        // loader prefix ("neoforge 1.21.1", "forge 1.20.1", "fabric 1.20.4")
        // vanilla/snapshot versions have no loader so fall back to fabric
        private static string GetActiveModLoader()
        {
            var selected = SettingsManager.Current.GetEffectiveSelectedVersion();
            if (selected.StartsWith("NeoForge ", StringComparison.Ordinal))
                return "neoforge";
            if (selected.StartsWith("Forge ", StringComparison.Ordinal))
                return "forge";
            if (selected.StartsWith("Fabric ", StringComparison.Ordinal))
                return "fabric";
            return "fabric";
        }

        public static async Task<List<OnlineModItem>> SearchProjectsAsync(ModrinthProjectKind kind, string query, int limit = 30)
        {
            var projectType = GetProjectType(kind);
            var minecraftVersion = SettingsManager.Current.GetCleanSelectedVersion();
            var facets = new List<string>
            {
                $"[\"project_type:{projectType}\"]"
            };

            if (kind != ModrinthProjectKind.ResourcePack || !SettingsManager.Current.ExperimentalResourcePackAnyVersion)
                facets.Add($"[\"versions:{minecraftVersion}\"]");

            var loader = GetLoader(kind);
            if (!string.IsNullOrWhiteSpace(loader))
                facets.Add($"[\"categories:{loader}\"]");

            var url =
                "https://api.modrinth.com/v2/search" +
                $"?query={Uri.EscapeDataString(query)}" +
                $"&facets=[{string.Join(",", facets)}]" +
                $"&limit={limit}";

            var json = await GetCachedStringAsync(url);
            using var doc = JsonDocument.Parse(json);
            var hits = doc.RootElement.GetProperty("hits");

            var projects = new List<OnlineModItem>();

            foreach (var hit in hits.EnumerateArray())
            {
                var iconUrl = hit.TryGetProperty("icon_url", out var iconProp)
                    ? iconProp.GetString() ?? ""
                    : "";

                projects.Add(new OnlineModItem
                {
                    Title = hit.GetProperty("title").GetString() ?? "",
                    Description = hit.GetProperty("description").GetString() ?? "",
                    Slug = hit.GetProperty("slug").GetString() ?? "",
                    Icon = CreateRemoteIcon(iconUrl)
                });
            }

            return projects;
        }

        public static async Task<List<OnlineModItem>> GetVersionsAsync(ModrinthProjectKind kind, string slug, int limit = 15)
        {
            var url = BuildVersionsUrl(kind, slug);
            var json = await GetCachedStringAsync(url);
            using var doc = JsonDocument.Parse(json);

            var versions = new List<OnlineModItem>();
            var extension = GetExpectedExtension(kind);

            foreach (var version in doc.RootElement.EnumerateArray())
            {
                if (!version.TryGetProperty("files", out var files))
                    continue;

                if (!files.EnumerateArray().Any(file => IsMatchingFile(file, extension)))
                    continue;

                var versionName = version.GetProperty("name").GetString() ?? "";
                if (versionName.Length > 60)
                    versionName = versionName[..60] + "...";

                versions.Add(new OnlineModItem
                {
                    VersionName = versionName,
                    VersionId = version.GetProperty("id").GetString() ?? "",
                    Slug = slug
                });
            }

            return versions.Take(limit).ToList();
        }

        // checks whether a file matching the project's slug already exists in
        // the install folder, without any network call; used to detect
        // re-downloads of an already-installed pack before hitting modrinth
        public static bool IsAlreadyInstalled(ModrinthProjectKind kind, string slug)
        {
            var folder = GetInstallFolder(kind);
            if (string.IsNullOrWhiteSpace(slug) || !Directory.Exists(folder))
                return false;

            var slugLower = slug.ToLowerInvariant();
            var separators = new[] { "-", "_", " ", ".", "+" };

            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();

                if (name.EndsWith(".disabled", StringComparison.Ordinal))
                    name = name[..^".disabled".Length];

                if (name.Equals(slugLower, StringComparison.Ordinal))
                    return true;

                foreach (var sep in separators)
                {
                    if (name.StartsWith(slugLower + sep, StringComparison.Ordinal))
                        return true;
                }
            }

            return false;
        }

        public static Task<InstallOutcome> InstallLatestProjectAsync(ModrinthProjectKind kind, string slug, string? displayName = null, ImageSource? icon = null)
        {
            return InstallLatestProjectAsync(kind, slug, [], displayName, icon, anyVersion: false);
        }

        public static Task<InstallOutcome> InstallLatestProjectAnyVersionAsync(ModrinthProjectKind kind, string slug, string? displayName = null, ImageSource? icon = null)
        {
            return InstallLatestProjectAsync(kind, slug, [], displayName, icon, anyVersion: true);
        }

        private static async Task<InstallOutcome> InstallLatestProjectAsync(ModrinthProjectKind kind, string slug, HashSet<string> installed, string? displayName = null, ImageSource? icon = null, bool anyVersion = false)
        {
            var key = $"{kind}:{slug}";
            if (!installed.Add(key))
                return InstallOutcome.Installed;

            var url = anyVersion
                ? $"https://api.modrinth.com/v2/project/{slug}/version"
                : BuildVersionsUrl(kind, slug);
            var json = await GetCachedStringAsync(url);
            using var doc = JsonDocument.Parse(json);

            var versions = doc.RootElement;
            if (versions.GetArrayLength() == 0)
                return InstallOutcome.NoCompatibleVersion;

            JsonElement? selectedVersion = null;
            if (!anyVersion)
            {
                foreach (var version in versions.EnumerateArray())
                {
                    if (IsVersionCompatible(kind, version) && TrySelectFile(kind, version, out _))
                    {
                        selectedVersion = version;
                        break;
                    }
                }

                // fallback: if no version matches the current mc version, grab the
                // latest one that has files (resource packs often work fine across versions)
                if (selectedVersion == null &&
                    kind == ModrinthProjectKind.ResourcePack &&
                    SettingsManager.Current.ExperimentalResourcePackAnyVersion)
                {
                    foreach (var version in versions.EnumerateArray())
                    {
                        if (TrySelectFile(kind, version, out _))
                        {
                            selectedVersion = version;
                            break;
                        }
                    }
                }
            }
            else
            {
                foreach (var version in versions.EnumerateArray())
                {
                    if (TrySelectFile(kind, version, out _))
                    {
                        selectedVersion = version;
                        break;
                    }
                }
            }

            if (selectedVersion == null)
                return InstallOutcome.NoCompatibleVersion;

            if (kind == ModrinthProjectKind.Mod)
                await InstallRequiredDependenciesAsync(selectedVersion.Value, installed);

            var installedOk = await InstallVersionElementAsync(kind, selectedVersion.Value, displayName, icon);
            return installedOk ? InstallOutcome.Installed : InstallOutcome.Failed;
        }

        public static async Task InstallVersionAsync(ModrinthProjectKind kind, string versionId, string? displayName = null, ImageSource? icon = null)
        {
            await InstallVersionAsync(kind, versionId, [], displayName, icon);
        }

        private static async Task InstallVersionAsync(ModrinthProjectKind kind, string versionId, HashSet<string> installed, string? displayName = null, ImageSource? icon = null)
        {
            var json = await GetCachedStringAsync($"https://api.modrinth.com/v2/version/{versionId}");
            using var doc = JsonDocument.Parse(json);

            if (kind == ModrinthProjectKind.Mod)
                await InstallRequiredDependenciesAsync(doc.RootElement, installed);

            await InstallVersionElementAsync(kind, doc.RootElement, displayName, icon);
        }

        private static async Task InstallRequiredDependenciesAsync(JsonElement version, HashSet<string> installed)
        {
            if (!version.TryGetProperty("dependencies", out var dependencies))
                return;

            foreach (var dependency in dependencies.EnumerateArray())
            {
                if (!dependency.TryGetProperty("dependency_type", out var typeProp))
                    continue;

                if (typeProp.GetString() != "required")
                    continue;

                if (dependency.TryGetProperty("version_id", out var versionProp))
                {
                    var versionId = versionProp.GetString();
                    if (!string.IsNullOrWhiteSpace(versionId))
                    {
                        var key = $"version:{versionId}";
                        if (installed.Add(key))
                            await InstallVersionAsync(ModrinthProjectKind.Mod, versionId, installed);
                    }
                    continue;
                }

                if (!dependency.TryGetProperty("project_id", out var projectProp))
                    continue;

                var projectId = projectProp.GetString();
                if (string.IsNullOrWhiteSpace(projectId))
                    continue;

                try
                {
                    var projectJson = await GetCachedStringAsync($"https://api.modrinth.com/v2/project/{projectId}");
                    using var projectDoc = JsonDocument.Parse(projectJson);
                    var dependencySlug = projectDoc.RootElement.GetProperty("slug").GetString();

                    if (!string.IsNullOrWhiteSpace(dependencySlug))
                        await InstallLatestProjectAsync(ModrinthProjectKind.Mod, dependencySlug, installed);
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Dependency install failed: {ex.Message}");
                }
            }
        }

        private static async Task<bool> InstallVersionElementAsync(ModrinthProjectKind kind, JsonElement version, string? displayName = null, ImageSource? icon = null, string? replacePath = null)
        {
            if (!TrySelectFile(kind, version, out var file))
                return false;

            var downloadUrl = file.GetProperty("url").GetString();
            var fileName = file.GetProperty("filename").GetString();

            if (string.IsNullOrWhiteSpace(downloadUrl) || string.IsNullOrWhiteSpace(fileName))
                return false;

            var folder = GetInstallFolder(kind);
            Directory.CreateDirectory(folder);

            var destination = Path.Combine(folder, fileName);
            var keepDisabled = replacePath?.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) == true;
            var finalDestination = keepDisabled ? destination + ".disabled" : destination;

            if (replacePath == null && File.Exists(destination))
                return true;

            var downloadKind = kind switch
            {
                ModrinthProjectKind.Mod => DownloadKind.Mod,
                ModrinthProjectKind.ResourcePack => DownloadKind.ResourcePack,
                _ => DownloadKind.Modpack
            };

            // download to a temp name first, then atomic-move into place. writing
            // straight to the final .jar lets the installed-mods watcher (and
            // its zip-inspecting LoadMods) open the half-written file, which
            // collides with this exclusive writer -> "used by another process".
            // the temp name deliberately contains no ".jar", so watcher filters
            // (*.jar*) and the .jar/.jar.disabled loader scan skip it entirely.
            var tempName = fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                ? fileName[..^".jar".Length] + ".part"
                : Guid.NewGuid().ToString("N") + ".part";
            var tempPath = Path.Combine(folder, tempName);
            TryDelete(tempPath); // stale partial from a crashed/cancelled run

            var item = DownloadManager.Add(displayName ?? fileName, downloadKind, icon);
            var label = displayName ?? fileName;

            const int maxAttempts = 3;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    Logger.Info($"Mod install start ({label}): {downloadUrl} -> {destination} (attempt {attempt}/{maxAttempts})");
                    var sw = Stopwatch.StartNew();

                    using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
                    using var response = await HttpService.DownloadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, item.Token).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

                    var totalBytes = response.Content.Headers.ContentLength ?? 0L;
                    await using var contentStream = await response.Content.ReadAsStreamAsync(item.Token).ConfigureAwait(false);
                    await using var fileStream = File.Create(tempPath, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

                    var buffer = new byte[81920];
                    long progressedBytes = 0;

                    while (true)
                    {
                        var bytesRead = await contentStream.ReadAsync(buffer, item.Token).ConfigureAwait(false);
                        if (bytesRead <= 0)
                            break;

                        await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), item.Token).ConfigureAwait(false);
                        progressedBytes += bytesRead;

                        // downloaditem throttles the raises internally, so report every
                        // chunk; this also records the size for downloads that have no
                        // content-length header (otherwise they'd show "0 b")
                        item.SetByteProgress(progressedBytes, totalBytes);
                    }

                    await fileStream.FlushAsync(item.Token).ConfigureAwait(false);
                    await fileStream.DisposeAsync().ConfigureAwait(false);

                    var expectedSha1 = file.TryGetProperty("hashes", out var hashes) &&
                                       hashes.TryGetProperty("sha1", out var sha1Prop)
                        ? sha1Prop.GetString()
                        : null;

                    if (!string.IsNullOrWhiteSpace(expectedSha1))
                    {
                        var actualSha1 = await ModHelper.ComputeSha1Async(tempPath).ConfigureAwait(false);
                        if (!string.Equals(actualSha1, expectedSha1, StringComparison.OrdinalIgnoreCase))
                        {
                            TryDelete(tempPath);
                            item.Fail("Downloaded file failed integrity check");
                            Logger.Error($"Mod install hash mismatch ({label}): expected {expectedSha1}, got {actualSha1}");
                            return false;
                        }
                    }

                    // a concurrent install of the same file won while we downloaded
                    if (replacePath == null && File.Exists(finalDestination))
                    {
                        TryDelete(tempPath);
                        item.SetByteProgress(progressedBytes, totalBytes);
                        item.Complete();
                        return true;
                    }

                    if (replacePath != null &&
                        File.Exists(replacePath) &&
                        !string.Equals(replacePath, finalDestination, StringComparison.OrdinalIgnoreCase))
                        TryDelete(replacePath);

                    File.Move(tempPath, finalDestination, true);
                    sw.Stop();
                    Logger.Info($"Mod install done ({label}): {progressedBytes} bytes in {sw.Elapsed.TotalSeconds:F1}s -> {finalDestination}");
                    item.SetByteProgress(progressedBytes, totalBytes);
                    item.Complete();
                    return true;
                }
                catch (OperationCanceledException)
                {
                    TryDelete(tempPath);
                    item.Cancel();
                    throw;
                }
                catch (IOException ex) when (attempt < maxAttempts)
                {
                    // transient locks (Defender/indexer grabbing the fresh file)
                    Logger.Warn($"Mod install retry ({label}) attempt {attempt}/{maxAttempts}: {ex.Message}");
                    TryDelete(tempPath);
                    await Task.Delay(300 * attempt, item.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    TryDelete(tempPath);
                    item.Fail(ex.Message);
                    Logger.Error($"Mod install failed ({label}): {ex.GetType().Name}: {ex.Message} url={downloadUrl} dest={destination}");
                    throw;
                }
            }
        }

        public static async Task<string> DescribeIncompatibilityAsync(ModrinthProjectKind kind, string slug, string displayName)
        {
            var mcVersion = SettingsManager.Current.GetCleanSelectedVersion();
            var loader = GetLoader(kind);

            var json = await GetCachedStringAsync($"https://api.modrinth.com/v2/project/{slug}/version");
            using var doc = JsonDocument.Parse(json);

            var anyUsable = false;
            var loaderGameVersions = new List<string>();
            var mcLoaders = new List<string>();

            foreach (var version in doc.RootElement.EnumerateArray())
            {
                if (!TrySelectFile(kind, version, out _))
                    continue;

                anyUsable = true;

                var loaders = version.TryGetProperty("loaders", out var loadersProp) && loadersProp.ValueKind == JsonValueKind.Array
                    ? loadersProp.EnumerateArray().Select(l => l.GetString() ?? "").ToList()
                    : [];

                var gameVersions = version.TryGetProperty("game_versions", out var gameVersionsProp) && gameVersionsProp.ValueKind == JsonValueKind.Array
                    ? gameVersionsProp.EnumerateArray().Select(g => g.GetString() ?? "").ToList()
                    : [];

                var loaderOk = string.IsNullOrWhiteSpace(loader) ||
                               loaders.Any(l => string.Equals(l, loader, StringComparison.OrdinalIgnoreCase));
                var mcOk = gameVersions.Any(g => string.Equals(g, mcVersion, StringComparison.Ordinal));

                if (loaderOk && !mcOk)
                {
                    foreach (var gameVersion in gameVersions)
                    {
                        if (!string.IsNullOrWhiteSpace(gameVersion) && !loaderGameVersions.Contains(gameVersion))
                            loaderGameVersions.Add(gameVersion);
                    }
                }

                if (mcOk && !loaderOk)
                {
                    foreach (var versionLoader in loaders)
                    {
                        if (!string.IsNullOrWhiteSpace(versionLoader) && !mcLoaders.Contains(versionLoader))
                            mcLoaders.Add(versionLoader);
                    }
                }
            }

            if (!anyUsable)
                return $"'{displayName}' has no downloadable versions on Modrinth.";

            if (loaderGameVersions.Count == 0 && mcLoaders.Count > 0 && !string.IsNullOrWhiteSpace(loader))
                return $"'{displayName}' has no version for Minecraft {mcVersion} with {Capitalize(loader)}. Version(s) for Minecraft {mcVersion}: {string.Join(", ", mcLoaders.Select(Capitalize))}.";

            if (loaderGameVersions.Count > 0)
            {
                var loaderText = string.IsNullOrWhiteSpace(loader) ? "" : $" ({Capitalize(loader)})";
                return $"'{displayName}' has no version for Minecraft {mcVersion}{loaderText}. Versions for your loader support Minecraft: {string.Join(", ", loaderGameVersions.Take(5))}.";
            }

            return $"'{displayName}' has no version that supports Minecraft {mcVersion}.";
        }

        public static async Task CheckForModUpdatesAsync(IReadOnlyList<ModItem> mods)
        {
            var targets = mods.Where(m => !string.IsNullOrWhiteSpace(m.Sha1) && !IsLauncherManagedMod(m)).ToList();
            if (targets.Count == 0)
                return;

            var loader = GetActiveModLoader();
            var mcVersion = SettingsManager.Current.GetCleanSelectedVersion();

            const int chunkSize = 100;
            for (var start = 0; start < targets.Count; start += chunkSize)
            {
                var chunk = targets.Skip(start).Take(chunkSize).ToList();
                var hashes = chunk.Select(m => m.Sha1!).ToList();

                var currentPayload = JsonSerializer.Serialize(
                    new ModrinthHashListPayload(hashes, "sha1"),
                    LauncherJsonContext.Default.ModrinthHashListPayload);
                var current = await PostVersionMapAsync("https://api.modrinth.com/v2/version_files", currentPayload);

                var latestPayload = JsonSerializer.Serialize(
                    new ModrinthLatestFromHashesPayload(hashes, "sha1", [loader], [mcVersion], ["release"]),
                    LauncherJsonContext.Default.ModrinthLatestFromHashesPayload);
                var latest = await PostVersionMapAsync("https://api.modrinth.com/v2/version_files/update", latestPayload);

                foreach (var mod in chunk)
                {
                    if (!current.TryGetValue(mod.Sha1!, out var currentVersion))
                        continue;

                    mod.ProjectId = currentVersion.TryGetProperty("project_id", out var projectProp) ? projectProp.GetString() : null;
                    mod.VersionId = currentVersion.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;

                    var currentId = mod.VersionId;
                    if (latest.TryGetValue(mod.Sha1!, out var latestVersion) &&
                        latestVersion.TryGetProperty("id", out var latestIdProp) &&
                        latestIdProp.GetString() is { } latestId &&
                        !string.Equals(latestId, currentId, StringComparison.Ordinal))
                    {
                        mod.LatestVersionId = latestId;
                        mod.LatestVersion = latestVersion.TryGetProperty("version_number", out var numberProp)
                            ? numberProp.GetString()
                            : latestId;
                        mod.HasUpdate = true;
                    }
                    else
                    {
                        mod.LatestVersionId = null;
                        mod.LatestVersion = null;
                        mod.HasUpdate = false;
                    }
                }
            }
        }

        public static async Task<bool> UpdateInstalledModAsync(ModItem mod)
        {
            if (string.IsNullOrWhiteSpace(mod.LatestVersionId) || string.IsNullOrWhiteSpace(mod.FilePath))
                return false;

            var json = await GetCachedStringAsync($"https://api.modrinth.com/v2/version/{mod.LatestVersionId}");
            using var doc = JsonDocument.Parse(json);

            await InstallRequiredDependenciesAsync(doc.RootElement, []);

            return await InstallVersionElementAsync(ModrinthProjectKind.Mod, doc.RootElement, mod.Name, mod.Icon, mod.FilePath);
        }

        private static bool IsLauncherManagedMod(ModItem mod)
        {
            if (string.Equals(mod.ModId, "yoriskinsloader", StringComparison.OrdinalIgnoreCase))
                return true;

            var fileName = Path.GetFileName(mod.FilePath ?? "");
            return fileName.Contains("yoriiSkinsLoader", StringComparison.OrdinalIgnoreCase);
        }

        private static string Capitalize(string value) =>
            string.IsNullOrWhiteSpace(value) ? value : char.ToUpperInvariant(value[0]) + value[1..];

        private static async Task<Dictionary<string, JsonElement>> PostVersionMapAsync(string url, string contentJson)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.UserAgent.ParseAdd("YoriiLauncher/1.0");
            request.Content = new StringContent(contentJson, Encoding.UTF8, "application/json");

            using var response = await HttpService.Client.SendAsync(request);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);

            var map = new Dictionary<string, JsonElement>();
            foreach (var prop in doc.RootElement.EnumerateObject())
                map[prop.Name] = prop.Value.Clone();

            return map;
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }

        private static string BuildVersionsUrl(ModrinthProjectKind kind, string slug)
        {
            var minecraftVersion = SettingsManager.Current.GetCleanSelectedVersion();
            var url = $"https://api.modrinth.com/v2/project/{slug}/version";

            if (kind != ModrinthProjectKind.ResourcePack || !SettingsManager.Current.ExperimentalResourcePackAnyVersion)
            {
                var gameVersions = Uri.EscapeDataString($"[\"{minecraftVersion}\"]");
                url += $"?game_versions={gameVersions}";
            }

            var loader = GetLoader(kind);
            if (!string.IsNullOrWhiteSpace(loader))
                url += (url.Contains('?') ? "&" : "?") + $"loaders={Uri.EscapeDataString($"[\"{loader}\"]")}";

            return url;
        }

        private static bool IsVersionCompatible(ModrinthProjectKind kind, JsonElement version)
        {
            var currentMcVersion = SettingsManager.Current.GetCleanSelectedVersion();

            if (version.TryGetProperty("game_versions", out var gameVersions) &&
                !gameVersions.EnumerateArray().Any(v => v.GetString() == currentMcVersion))
            {
                return false;
            }

            var loader = GetLoader(kind);
            if (!string.IsNullOrWhiteSpace(loader) &&
                version.TryGetProperty("loaders", out var loaders) &&
                !loaders.EnumerateArray().Any(l => string.Equals(l.GetString(), loader, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            return true;
        }

        private static bool TrySelectFile(ModrinthProjectKind kind, JsonElement version, out JsonElement file)
        {
            file = default;

            if (!version.TryGetProperty("files", out var files) || files.GetArrayLength() == 0)
                return false;

            var extension = GetExpectedExtension(kind);

            foreach (var candidate in files.EnumerateArray())
            {
                if (candidate.TryGetProperty("primary", out var primaryProp) &&
                    primaryProp.GetBoolean() &&
                    IsMatchingFile(candidate, extension))
                {
                    file = candidate;
                    return true;
                }
            }

            foreach (var candidate in files.EnumerateArray())
            {
                if (IsMatchingFile(candidate, extension))
                {
                    file = candidate;
                    return true;
                }
            }

            return false;
        }

        private static bool IsMatchingFile(JsonElement file, string extension)
        {
            var fileName = file.GetProperty("filename").GetString();
            return fileName?.EndsWith(extension, StringComparison.OrdinalIgnoreCase) == true;
        }

        public static BitmapImage? CreateRemoteIcon(string iconUrl)
        {
            if (string.IsNullOrWhiteSpace(iconUrl))
                return null;

            return Uri.TryCreate(iconUrl, UriKind.Absolute, out var uri)
                ? new BitmapImage(uri)
                : null;
        }

        public static async Task<ManagedFileItem> ReadManagedFileAsync(string file, ModrinthProjectKind kind)
        {
            var item = new ManagedFileItem
            {
                Name = Path.GetFileNameWithoutExtension(file.Replace(".disabled", "")),
                Version = Path.GetExtension(file).Equals(".disabled", StringComparison.OrdinalIgnoreCase)
                    ? "Disabled"
                    : "Installed",
                FilePath = file,
                ProjectType = GetProjectType(kind),
                IsEnabled = !file.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
            };

            if (kind == ModrinthProjectKind.ResourcePack)
            {
                item.Icon = await ReadZipIcon(file, "pack.png");
                return item;
            }

            if (kind != ModrinthProjectKind.Modpack)
                return item;

            try
            {
                using var archive = ZipFile.OpenRead(file);
                var indexEntry = archive.GetEntry("modrinth.index.json");
                if (indexEntry == null)
                    return item;

                using var stream = indexEntry.Open();
                using var reader = new StreamReader(stream);
                var json = await reader.ReadToEndAsync();
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.TryGetProperty("name", out var nameProp))
                    item.Name = nameProp.GetString() ?? item.Name;

                if (root.TryGetProperty("versionId", out var versionProp))
                    item.Version = versionProp.GetString() ?? item.Version;
            }
            catch
            {
            }

            return item;
        }

        // lru cache with max 100 entries, keeps repeated api calls fast
        private static async Task<string> GetCachedStringAsync(string url)
        {
            if (responseCache.TryGetValue(url, out var cached))
            {
                // move to back so we know it was recently used
                cacheOrder.Remove(url);
                cacheOrder.Add(url);
                return cached;
            }

            var json = await HttpService.Client.GetStringAsync(url);

            // evict oldest entry when cache is full
            if (responseCache.Count >= MaxCacheSize)
            {
                var oldest = cacheOrder[0];
                cacheOrder.RemoveAt(0);
                responseCache.Remove(oldest);
            }

            responseCache[url] = json;
            cacheOrder.Add(url);
            return json;
        }

        private static async Task<ImageSource?> ReadZipIcon(string file, string iconName)
        {
            try
            {
                using var archive = ZipFile.OpenRead(file);
                var iconEntry = archive.Entries.FirstOrDefault(entry =>
                    entry.FullName.Equals(iconName, StringComparison.OrdinalIgnoreCase));

                if (iconEntry == null)
                    return null;

                using var iconStream = iconEntry.Open();
                using var memory = new MemoryStream();

                await iconStream.CopyToAsync(memory);
                memory.Position = 0;

                return await CreateManagedFileIconAsync(memory);
            }
            catch
            {
                return null;
            }
        }

        private static async Task<ImageSource> CreateManagedFileIconAsync(MemoryStream memory)
        {
            var randomAccessStream = memory.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(randomAccessStream);

            if (decoder.PixelWidth <= ManagedFileIconSize || decoder.PixelHeight <= ManagedFileIconSize)
                return await CreateNearestNeighborIconAsync(decoder);

            memory.Position = 0;
            randomAccessStream = memory.AsRandomAccessStream();
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(randomAccessStream);
            return bitmap;
        }

        private static async Task<WriteableBitmap> CreateNearestNeighborIconAsync(BitmapDecoder decoder)
        {
            var sourceWidth = (int)decoder.PixelWidth;
            var sourceHeight = (int)decoder.PixelHeight;
            var pixelData = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);

            var sourcePixels = pixelData.DetachPixelData();
            var targetPixels = new byte[ManagedFileIconSize * ManagedFileIconSize * 4];
            var scale = Math.Max(
                ManagedFileIconSize / (double)sourceWidth,
                ManagedFileIconSize / (double)sourceHeight);
            var scaledWidth = sourceWidth * scale;
            var scaledHeight = sourceHeight * scale;
            var offsetX = (scaledWidth - ManagedFileIconSize) / 2;
            var offsetY = (scaledHeight - ManagedFileIconSize) / 2;

            for (var y = 0; y < ManagedFileIconSize; y++)
            {
                var sourceY = Math.Clamp((int)((y + offsetY) / scale), 0, sourceHeight - 1);

                for (var x = 0; x < ManagedFileIconSize; x++)
                {
                    var sourceX = Math.Clamp((int)((x + offsetX) / scale), 0, sourceWidth - 1);
                    var sourceIndex = ((sourceY * sourceWidth) + sourceX) * 4;
                    var targetIndex = ((y * ManagedFileIconSize) + x) * 4;

                    targetPixels[targetIndex] = sourcePixels[sourceIndex];
                    targetPixels[targetIndex + 1] = sourcePixels[sourceIndex + 1];
                    targetPixels[targetIndex + 2] = sourcePixels[sourceIndex + 2];
                    targetPixels[targetIndex + 3] = sourcePixels[sourceIndex + 3];
                }
            }

            var bitmap = new WriteableBitmap(ManagedFileIconSize, ManagedFileIconSize);

            using (var pixelStream = bitmap.PixelBuffer.AsStream())
            {
                await pixelStream.WriteAsync(targetPixels);
            }

            return bitmap;
        }
    }
}