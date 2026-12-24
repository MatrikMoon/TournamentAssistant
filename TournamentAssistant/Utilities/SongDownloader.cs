using SongCore;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using TournamentAssistant.Behaviors;
using TournamentAssistantShared;
using UnityEngine;
using UnityEngine.Networking;
using Logger = TournamentAssistantShared.Logger;

namespace TournamentAssistant.Utilities
{
    public class SongDownloader
    {
        // BeatSaver serves the same zips from both. One of them failing (an outage, a bad edge node) shouldn't fail the match
        private static readonly string[] beatSaverDownloadUrls = { "https://cdn.beatsaver.com/", "https://r2cdn.beatsaver.com/" };
        private static readonly float[] retryDelays = { 1f, 3f };

        private class DownloadAttempt
        {
            public byte[] data;
            public string error;
            public bool notFound;
        }

        public static void DownloadSong(string levelId, bool refreshWhenDownloaded = true, Action<string, bool> songDownloaded = null, Action<string, float> downloadProgressChanged = null, string customHostUrl = null)
        {
            DownloadSongs(new List<string> { levelId.Replace("custom_level_", "").ToLower() }, refreshWhenDownloaded, songDownloaded, downloadProgressChanged, customHostUrl);
        }

        public static void DownloadSongs(List<string> songHashes, bool refreshWhenDownloaded = true, Action<string, bool> songDownloaded = null, Action<string, float> downloadProgressChanged = null, string customHostUrl = null)
        {
            SharedCoroutineStarter.instance.StartCoroutine(DownloadSongs_internal(songHashes, refreshWhenDownloaded, songDownloaded, downloadProgressChanged, customHostUrl));
        }

        private static IEnumerator DownloadSongs_internal(List<string> songHashes, bool refreshWhenDownloaded = true, Action<string, bool> songDownloaded = null, Action<string, float> downloadProgressChanged = null, string customHostUrl = null)
        {
            var results = new List<(string levelId, bool succeeded)>();

            List<IEnumerator> downloadCoroutines = new List<IEnumerator>();
            songHashes.ForEach(x => downloadCoroutines.Add(DownloadSong_internal(x, (levelId, succeeded) => results.Add((levelId, succeeded)), downloadProgressChanged, customHostUrl)));
            yield return SharedCoroutineStarter.instance.StartCoroutine(new ParallelCoroutine().ExecuteCoroutines(downloadCoroutines.ToArray()));

            // Refresh SongCore once for the whole batch rather than once per song. Overlapping refreshes make
            // SongCore fail with "Collection was modified", which leaves new songs out of the level list
            if (refreshWhenDownloaded && results.Any(x => x.succeeded))
            {
                var refreshed = false;
#if BS_1_39_1_OR_NEWER
                Action<Loader, ConcurrentDictionary<string, BeatmapLevel>> songsLoaded = (_, __) => refreshed = true;
#else
                Action<Loader, ConcurrentDictionary<string, CustomPreviewBeatmapLevel>> songsLoaded = (_, __) => refreshed = true;
#endif

                Loader.SongsLoadedEvent += songsLoaded;
                Loader.Instance.RefreshSongs(false);

                // Don't wait forever if the refresh fails, or the player would be stuck "downloading"
                var refreshStartTime = Time.time;
                yield return new WaitUntil(() => refreshed || Time.time - refreshStartTime > 30f);

                Loader.SongsLoadedEvent -= songsLoaded;
            }

            results.ForEach(x => songDownloaded?.Invoke(x.levelId, x.succeeded));
        }

        private static IEnumerator DownloadSong_internal(string hash, Action<string, bool> songDownloaded, Action<string, float> downloadProgressChanged, string customHostUrl)
        {
            var levelId = $"custom_level_{hash.ToUpper()}";
            var customSongPath = Path.Combine(CustomLevelPathHelper.customLevelsDirectoryPath, hash);

            // If an earlier download already extracted this song, SongCore just hasn't loaded it yet.
            // Skip the download and let the refresh pick it up
            if (!IsSongOnDisk(customSongPath))
            {
                byte[] zipData = null;
                foreach (var songUrl in CandidateUrls(hash, customHostUrl))
                {
                    for (var attempt = 0; attempt <= retryDelays.Length && zipData == null; attempt++)
                    {
                        if (attempt > 0) yield return new WaitForSecondsRealtime(retryDelays[attempt - 1]);

                        var download = new DownloadAttempt();
                        yield return SharedCoroutineStarter.instance.StartCoroutine(DownloadZip(songUrl, levelId, downloadProgressChanged, download));
                        if (download.data != null)
                        {
                            zipData = download.data;
                            break;
                        }

                        Logger.Warning($"Downloading song {hash} from {songUrl} failed: {download.error}");

                        // The map isn't on this host, trying again won't change that
                        if (download.notFound) break;
                    }

                    if (zipData != null) break;
                }

                if (zipData == null)
                {
                    Logger.Error($"Error downloading song {hash} from every host");
                    songDownloaded?.Invoke(levelId, false);
                    yield break;
                }

                // extract off the main thread to avoid freezing the game
                var extractTask = Task.Run(() => ExtractSong(zipData, customSongPath));
                yield return new WaitUntil(() => extractTask.IsCompleted);

                if (!extractTask.Result)
                {
                    songDownloaded?.Invoke(levelId, false);
                    yield break;
                }

                Logger.Success($"Downloaded!");
            }

            songDownloaded?.Invoke(levelId, true);
        }

        private static IEnumerable<string> CandidateUrls(string hash, string customHostUrl)
        {
            if (!string.IsNullOrEmpty(customHostUrl)) yield return $"{customHostUrl}{hash.ToUpper()}.zip";
            foreach (var host in beatSaverDownloadUrls) yield return $"{host}{hash}.zip";
        }

        private static IEnumerator DownloadZip(string songUrl, string levelId, Action<string, float> downloadProgressChanged, DownloadAttempt download)
        {
            using (var www = UnityWebRequest.Get(songUrl))
            {
                www.SetRequestHeader("user-agent", Constants.NAME);
                var asyncRequest = www.SendWebRequest();

                var timeout = false;
                var timeSinceProgress = 0f;
                var lastProgress = 0f;

                while (!asyncRequest.isDone)
                {
                    yield return null;

                    if (lastProgress != asyncRequest.progress)
                    {
                        lastProgress = asyncRequest.progress;
                        timeSinceProgress = 0f;
                        downloadProgressChanged?.Invoke(levelId, asyncRequest.progress);
                    }
                    else
                    {
                        timeSinceProgress += Time.deltaTime;
                        if (timeSinceProgress >= 15f)
                        {
                            www.Abort();
                            timeout = true;
                            break;
                        }
                    }
                }

                if (timeout)
                {
                    download.error = "timed out";
                    yield break;
                }

#if BS_1_34_2_OR_NEWER
                if (www.result != UnityWebRequest.Result.Success)
#else
                if (www.isNetworkError || www.isHttpError)
#endif
                {
                    download.error = www.error;
                    download.notFound = www.responseCode == 404;
                    yield break;
                }

                // A captive portal or an error page can answer 200 with HTML
                var data = www.downloadHandler.data;
                if (data == null || data.Length < 4 || data[0] != 'P' || data[1] != 'K' || data[2] != 3 || data[3] != 4)
                {
                    download.error = "the answer wasn't a zip";
                    yield break;
                }

                download.data = data;
            }
        }

        private static bool IsSongOnDisk(string customSongPath)
        {
            return File.Exists(Path.Combine(customSongPath, "Info.dat")) || File.Exists(Path.Combine(customSongPath, "info.dat"));
        }

        // file I/O only, safe to run off the main thread
        private static bool ExtractSong(byte[] zipData, string customSongPath)
        {
            var zipPath = Path.Combine(customSongPath, Path.GetFileName(customSongPath) + ".zip");

            try
            {
                // Always extract into an empty folder. ExtractToDirectory won't overwrite files, so anything
                // left over from an earlier, unfinished download would make it fail with "File already exists"
                if (Directory.Exists(customSongPath))
                {
                    Directory.Delete(customSongPath, true);
                }
                Directory.CreateDirectory(customSongPath);

                File.WriteAllBytes(zipPath, zipData);
                ZipFile.ExtractToDirectory(zipPath, customSongPath);
            }
            catch (Exception e)
            {
                Logger.Error($"Unable to extract song! Exception: {e}");

                // A half-extracted folder can already hold Info.dat, and then the next download would skip it
                try
                {
                    if (Directory.Exists(customSongPath)) Directory.Delete(customSongPath, true);
                }
                catch (Exception cleanupError)
                {
                    Logger.Warning($"Unable to clean up the failed extraction! Exception: {cleanupError}");
                }
                return false;
            }

            // The song is ready at this point, so failing to clean up the zip shouldn't fail the download
            try
            {
                File.Delete(zipPath);
            }
            catch (IOException e)
            {
                Logger.Warning($"Unable to delete zip! Exception: {e}");
            }

            return true;
        }
    }
}
