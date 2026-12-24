using IPA.Utilities;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using TournamentAssistantShared.Sabers;
using TournamentAssistantShared.SimpleJSON;
using Logger = TournamentAssistantShared.Logger;

/**
 * Sharing the player's custom sabers with their replays
 *
 * The player answers once whether they want to share them, that answer becomes the default of the
 * "Share Custom Sabers" modifier, and the modifier can be switched at any time after. Both are kept in
 * UserData/TournamentAssistant/SaberSharing.json, the same fields TournamentAssistantStandalone keeps on Quest.
 *
 * When sharing is on, the saber the player has selected is uploaded to the server before the song starts and
 * only its guid goes into the replay. The selection is read from CustomSabersLite (1.x and 0.x) or the old
 * CustomSabers plugin, whichever is installed, by reflection, so nothing here depends on their assemblies
 */

namespace TournamentAssistant.Utilities
{
    internal static class SaberSharing
    {
        // Raise to ask again, if what is shared ever changes
        private const int ConsentVersion = 1;

        private static readonly object _lock = new object();
        private static bool _loaded;
        private static bool _consentAnswered;
        private static int _consentVersion;
        private static bool _defaultShare;
        private static bool _share;

        // Raised on the thread that made the change
        public static event Action Changed;

        private static string SettingsPath => Path.Combine(UnityGame.UserDataPath ?? "UserData", "TournamentAssistant", "SaberSharing.json");
        private static string CustomSabersPath => Path.Combine(UnityGame.InstallPath ?? ".", "CustomSabers");

        public static bool ConsentNeeded
        {
            get
            {
                Load();
                lock (_lock) return !_consentAnswered || _consentVersion < ConsentVersion;
            }
        }

        public static bool Enabled
        {
            get
            {
                Load();
                lock (_lock) return _consentAnswered && _share;
            }
            set
            {
                Load();
                lock (_lock)
                {
                    if (_share == value) return;
                    _share = value;
                    Save();
                }
                Logger.Info($"Share Custom Sabers is now {(value ? "on" : "off")}");
                Changed?.Invoke();
            }
        }

        public static void AnswerConsent(bool share)
        {
            Load();
            lock (_lock)
            {
                _consentAnswered = true;
                _consentVersion = ConsentVersion;
                _defaultShare = share;
                _share = share;
                Save();
            }
            Logger.Info($"Answered the saber sharing question: {(share ? "share" : "keep private")}");
            Changed?.Invoke();
        }

        private static void Load()
        {
            lock (_lock)
            {
                if (_loaded) return;
                _loaded = true;

                try
                {
                    if (!File.Exists(SettingsPath)) return;

                    var json = JSON.Parse(File.ReadAllText(SettingsPath));
                    if (json == null) return;

                    _consentAnswered = json["consentAnswered"].AsBool;
                    _consentVersion = json["consentVersion"].AsInt;
                    _defaultShare = json["defaultShareCustomSabers"].AsBool;
                    _share = Has(json, "shareCustomSabers") ? json["shareCustomSabers"].AsBool : _defaultShare;
                }
                catch (Exception e)
                {
                    // A broken file asks again, which is the safe side
                    Logger.Warning($"Failed to read {SettingsPath}: {e.Message}");
                    _consentAnswered = false;
                }
            }
        }

        private static bool Has(JSONNode json, string key) => json is JSONObject && json.Linq.Any(x => x.Key == key);

        // Called with _lock held
        private static void Save()
        {
            try
            {
                var json = new JSONObject();
                json["consentAnswered"] = _consentAnswered;
                json["consentVersion"] = _consentVersion;
                json["defaultShareCustomSabers"] = _defaultShare;
                json["shareCustomSabers"] = _share;

                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath));
                var temporary = SettingsPath + ".tmp";
                File.WriteAllText(temporary, json.ToString(2));
                if (File.Exists(SettingsPath)) File.Delete(SettingsPath);
                File.Move(temporary, SettingsPath);
            }
            catch (Exception e)
            {
                Logger.Error($"Failed to save {SettingsPath}: {e.Message}");
            }
        }

        // ---- Finding the selected saber ----

        // Reads the saber mods' live state, so call it on the main thread
        public static string CurrentSaberFile()
        {
            try
            {
                var plugins = new HashSet<string>(Plugin.GetPluginList());

                if (plugins.Contains("CustomSabersLite"))
                {
                    var file = FromCustomSabersLite();
                    if (file != null) return file;
                }
                if (plugins.Contains("Custom Sabers"))
                {
                    return FromCustomSaberPlugin();
                }
            }
            catch (Exception e)
            {
                Logger.Warning($"Could not find the selected custom saber: {e.Message}");
            }
            return null;
        }

        // What the saber mods have selected, without looking for its file, so it can be checked every few seconds to
        // notice another saber being picked. Main thread only, like CurrentSaberFile
        public static string SelectionKey()
        {
            try
            {
                var plugins = new HashSet<string>(Plugin.GetPluginList());
                var lite = plugins.Contains("CustomSabersLite") ? SelectionFromCustomSabersLite() : null;
                var classic = plugins.Contains("Custom Sabers") ? SelectionFromCustomSaberPlugin() : null;
                return $"{lite}|{classic}";
            }
            catch (Exception e)
            {
                Logger.Warning($"Could not read the selected custom saber: {e.Message}");
                return null;
            }
        }

        private static string FromCustomSabersLite() => FileForSelection(SelectionFromCustomSabersLite());

        private static string SelectionFromCustomSabersLite()
        {
            // 1.x keeps a SaberValue: SaberHash(Hash) for a custom saber, or a default/trail value
            var config = ResolveFromProjectContext("CustomSabersLite.Configuration.PluginConfig");
            if (config != null)
            {
                if (!(Property(config, "Enabled") is bool enabled1) || !enabled1) return null;

                var selected = Property(config, "CurrentlySelectedSaber");
                if (selected == null || selected.GetType().Name != "SaberHash") return null;
                return Property(selected, "Hash") as string;
            }

            // 0.x keeps the path relative to CustomSabers, saved as soon as it changes
            config = ResolveFromProjectContext("CustomSabersLite.Configuration.CSLConfig");
            if (config != null)
            {
                if (Property(config, "Enabled") is bool enabled0 && !enabled0) return null;
                return Property(config, "CurrentlySelectedSaber") as string;
            }

            // Not bound (yet), fall back to the saved file. 1.x only saves it when the game closes, so this is the last session's choice
            var path = Path.Combine(UnityGame.UserDataPath ?? "UserData", "CustomSabersLite.json");
            if (!File.Exists(path)) return null;
            var json = JSON.Parse(File.ReadAllText(path));
            if (json == null || (Has(json, "Enabled") && !json["Enabled"].AsBool)) return null;
            return json["CurrentlySelectedSaber"].Value;
        }

        private static string FromCustomSaberPlugin() => FileForSelection(SelectionFromCustomSaberPlugin());

        private static string SelectionFromCustomSaberPlugin()
        {
            var configuration = FindType("CustomSaber.Settings.Configuration");
            var selected = configuration?.GetProperty("CurrentlySelectedSaber", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as string;

            if (selected == null)
            {
                var path = Path.Combine(UnityGame.UserDataPath ?? "UserData", "Custom Sabers.json");
                if (File.Exists(path)) selected = JSON.Parse(File.ReadAllText(path))?["lastSaber"].Value;
            }

            if (string.IsNullOrEmpty(selected) || selected == "DefaultSabers") return null;
            return selected;
        }

        // A selection is either a CustomSabersLite hash (the MD5 of the file) or a path relative to CustomSabers
        private static string FileForSelection(string selection)
        {
            if (string.IsNullOrWhiteSpace(selection)) return null;
            if (selection == "Default" || selection == "DefaultSabers" || selection == "defaultSaber" || selection == "customTrail" || selection == "noTrail") return null;

            if (selection.Length == 32 && selection.All(Uri.IsHexDigit))
            {
                return FileForMd5(selection.ToLowerInvariant());
            }

            var relative = selection.Replace('\\', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            var root = Path.GetFullPath(CustomSabersPath);
            var file = Path.GetFullPath(Path.Combine(root, relative));
            if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            return File.Exists(file) && SaberFiles.HasSaberExtension(file) ? file : null;
        }

        private static readonly Dictionary<string, string> _md5ByFile = new Dictionary<string, string>();

        // The same search CustomSabersLite makes: .saber and .whacker files anywhere under CustomSabers
        private static string FileForMd5(string md5)
        {
            if (!Directory.Exists(CustomSabersPath)) return null;

            var files = new[] { "*.saber", "*.whacker" }.SelectMany(x => Directory.EnumerateFiles(CustomSabersPath, x, SearchOption.AllDirectories));
            foreach (var file in files)
            {
                var info = new FileInfo(file);
                if (info.Length == 0) continue;

                var key = $"{file}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
                string hash;
                lock (_md5ByFile)
                {
                    _md5ByFile.TryGetValue(key, out hash);
                }
                if (hash == null)
                {
                    using (var md5Algorithm = MD5.Create())
                    using (var stream = File.OpenRead(file))
                    {
                        hash = string.Concat(md5Algorithm.ComputeHash(stream).Select(x => x.ToString("x2")));
                    }
                    lock (_md5ByFile)
                    {
                        _md5ByFile[key] = hash;
                    }
                }
                if (hash == md5) return file;
            }
            return null;
        }

        private static Type FindType(string fullName)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var type = assembly.GetType(fullName, false);
                    if (type != null) return type;
                }
                catch
                {
                    // Some dynamic assemblies refuse, they aren't the ones we're after
                }
            }
            return null;
        }

        private static object Property(object target, string name)
        {
            return target?.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(target);
        }

        // Zenject is reached by reflection too, its version differs between game versions
        private static object ResolveFromProjectContext(string typeName)
        {
            var type = FindType(typeName);
            var projectContext = FindType("Zenject.ProjectContext");
            if (type == null || projectContext == null) return null;

            // Asking for Instance would create a ProjectContext if there were none
            var flags = BindingFlags.Public | BindingFlags.Static;
            if (!(projectContext.GetProperty("HasInstance", flags)?.GetValue(null) is bool hasInstance) || !hasInstance) return null;

            var instance = projectContext.GetProperty("Instance", flags)?.GetValue(null);
            var container = Property(instance, "Container");
            var tryResolve = container?.GetType().GetMethod("TryResolve", new[] { typeof(Type) });
            return tryResolve?.Invoke(container, new object[] { type });
        }

        // ---- Uploading ----

        private class Preparation
        {
            public string Key;
            public Task<SaberReference> Upload;
        }

        private static Preparation _preparation;

        // Starts uploading the selected saber if sharing is on, so it's ready by the end of the song. Call on the main thread
        public static void Prepare(PluginClient client)
        {
            if (client?.Connected != true) return;
            ReferenceForReplay(client);
        }

        // The reference of the selected saber once it's on the server (its guid and where to fetch the file), or
        // null when there's nothing to share. Call on the main thread: the selection is read now, the hashing and
        // upload happen in the background. The same unchanged file reuses its upload, another selection or a
        // replaced file starts again
        public static Task<SaberReference> ReferenceForReplay(PluginClient client)
        {
            if (!Enabled || client == null) return Task.FromResult<SaberReference>(null);

            var file = CurrentSaberFile();
            if (file == null) return Task.FromResult<SaberReference>(null);

            FileInfo info;
            try
            {
                info = new FileInfo(file);
                if (!info.Exists) return Task.FromResult<SaberReference>(null);
            }
            catch
            {
                return Task.FromResult<SaberReference>(null);
            }

            var key = $"{file}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            lock (_lock)
            {
                if (_preparation != null && _preparation.Key == key)
                {
                    var upload = _preparation.Upload;
                    var failed = upload.IsFaulted || upload.IsCanceled || (upload.Status == TaskStatus.RanToCompletion && upload.Result == null);
                    if (!failed) return upload;
                }

                _preparation = new Preparation { Key = key, Upload = Task.Run(() => Upload(client, file)) };
                return _preparation.Upload;
            }
        }

        // The completed reference if the current preparation already finished successfully, else null. Never blocks,
        // so the live stream's start packet can include the saber when it's ready and simply skip it when it isn't yet
        public static SaberReference CompletedReference(PluginClient client)
        {
            Task<SaberReference> upload;
            lock (_lock) upload = _preparation?.Upload;
            if (upload == null || upload.Status != TaskStatus.RanToCompletion) return null;
            var reference = upload.Result;
            return reference != null && reference.HasGuid ? reference : null;
        }

        private static async Task<SaberReference> Upload(PluginClient client, string file)
        {
            try
            {
                var fileName = Path.GetFileName(file);
                var size = new FileInfo(file).Length;
                if (size <= 0 || size > SaberFiles.MaxSize)
                {
                    Logger.Warning($"Not sharing {fileName}, it is {size / 1024 / 1024} MB and at most {SaberFiles.MaxSize / 1024 / 1024} MB can be shared");
                    return null;
                }

                var data = File.ReadAllBytes(file);
                if (!SaberFiles.LooksLikeSaber(fileName, data))
                {
                    Logger.Warning($"Not sharing {fileName}, it doesn't look like a saber file");
                    return null;
                }

                var guid = SaberGuid.FromData(data);
                if (client.Connected != true)
                {
                    Logger.Warning($"Not sharing {fileName}, not connected to the server");
                    return null;
                }

                var response = await client.SubmitSaber(guid, fileName, data);
                if (response?.submit_saber?.Complete == true)
                {
                    var url = response.submit_saber.DownloadUrl;
                    Logger.Info($"Shared custom saber {fileName} as {guid}");
                    return new SaberReference
                    {
                        Guid = guid,
                        FileName = fileName,
                        Url = string.IsNullOrWhiteSpace(url) ? null : url,
                        Endpoint = SaberReference.EndpointFromUrl(url),
                    };
                }

                Logger.Warning($"Failed to share custom saber {fileName}: {response?.submit_saber?.Message ?? "no response"}");
                return null;
            }
            catch (Exception e)
            {
                Logger.Error($"Failed to share custom saber {file}: {e.Message}");
                return null;
            }
        }
    }
}
