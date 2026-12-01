using System;
using IPA.Utilities.Async;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TournamentAssistantShared;
using UnityEngine;
using UnityEngine.Networking;

namespace TournamentAssistant.Utilities
{
    public static class ImageDownloadManager
    {
        private static readonly string CACHE_FOLDER = $"{Environment.CurrentDirectory}/UserData/{Constants.NAME}/";
        private static readonly SemaphoreSlim semaphore = new SemaphoreSlim(4);

        /// <summary>
        /// Enqueues a texture download. Limits concurrent downloads.
        /// </summary>
        public static async Task<Texture2D> DownloadTexture(string url, string cacheKey)
        {
            await semaphore.WaitAsync();
            try
            {
                // Both cached textures and Unity web requests must be created on the main thread.
                return await UnityMainThreadTaskScheduler.Factory.StartNew(async () =>
                    GetCached(cacheKey) ?? await LoadTexture(url, cacheKey)).Unwrap();
            }
            finally
            {
                semaphore.Release();
            }
        }

        private static async Task<Texture2D> LoadTexture(string url, string cacheKey)
        {
            using var request = UnityWebRequestTexture.GetTexture(url);
            var asyncOp = request.SendWebRequest();

            if (!asyncOp.isDone)
            {
                var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                asyncOp.completed += _ => completed.TrySetResult(true);
                await completed.Task;
            }

            var error = request.error;
            if (!string.IsNullOrEmpty(error))
            {
                Debug.LogError(error);
                return null;
            }

            var resultTexture = DownloadHandlerTexture.GetContent(request);
            if (resultTexture == null) return null;

            CacheTexture(cacheKey, resultTexture);

            return resultTexture;
        }

        private static void CacheTexture(string name, Texture2D texture)
        {
            // Make cache directory if it didn't exist
            Directory.CreateDirectory(CACHE_FOLDER);

            File.WriteAllBytes($"{CACHE_FOLDER}/{name}.png", texture.EncodeToPNG());
        }

        public static bool IsCached(string name)
        {
            return File.Exists($"{CACHE_FOLDER}/{name}.png");
        }

        public static Texture2D GetCached(string name)
        {
            var cached = IsCached(name);
            if (cached)
            {
                var rawData = System.IO.File.ReadAllBytes($"{CACHE_FOLDER}/{name}.png");
                var loaded = new Texture2D(2, 2);
                loaded.LoadImage(rawData);
                return loaded;
            }
            return null;
        }
    }
}
