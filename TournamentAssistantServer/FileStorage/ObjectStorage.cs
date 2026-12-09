using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;

namespace TournamentAssistantServer.FileStorage
{
    // Where file contents live. Keys look like "images/<guid>", "sabers/<guid>.saber", "replays/<tournament>/<guid>.tarf" or "downloads/<category>/<name>"
    public interface IObjectStorage
    {
        // Shown in logs, like "s3://tournamentassistant at https://api.s3.beatkhana.com"
        string Description { get; }
        bool IsRemote { get; }

        Task Put(string key, byte[] data, string contentType);
        Task PutFile(string key, string path, string contentType);
        // Null when the object doesn't exist
        Task<Stream> Open(string key);
        // -1 when the object doesn't exist
        Task<long> Size(string key);
        Task Copy(string sourceKey, string targetKey);
        Task Delete(string key);
    }

    public class S3ObjectStorage : IObjectStorage
    {
        private readonly AmazonS3Client _client;
        private readonly string _bucket;

        public string Description { get; }
        public bool IsRemote => true;

        public S3ObjectStorage(string endpoint, string region, string bucket, string accessKey, string secretKey)
        {
            _bucket = bucket;
            Description = $"s3://{bucket} at {endpoint}";

            var config = new AmazonS3Config
            {
                ServiceURL = endpoint,
                AuthenticationRegion = region,
                // SeaweedFS and most self hosted S3 servers only understand bucket names in the path, not as subdomains
                ForcePathStyle = true,
                // Newer SDKs add CRC checksums to every request, which S3 compatible servers don't all support
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
                Timeout = TimeSpan.FromMinutes(5),
                MaxErrorRetry = 3,
            };
            _client = new AmazonS3Client(new BasicAWSCredentials(accessKey, secretKey), config);
        }

        public async Task Put(string key, byte[] data, string contentType)
        {
            using var stream = new MemoryStream(data, false);
            await Put(key, stream, contentType);
        }

        public async Task PutFile(string key, string path, string contentType)
        {
            using var stream = File.OpenRead(path);
            await Put(key, stream, contentType);
        }

        private async Task Put(string key, Stream stream, string contentType)
        {
            await _client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = _bucket,
                Key = key,
                InputStream = stream,
                AutoCloseStream = false,
                ContentType = contentType,
                // Signs the whole body instead of using aws-chunked uploads, which not every S3 compatible server accepts
                UseChunkEncoding = false,
            });
        }

        public async Task<Stream> Open(string key)
        {
            try
            {
                var response = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _bucket, Key = key });
                return response.ResponseStream;
            }
            catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }

        public async Task<long> Size(string key)
        {
            try
            {
                var response = await _client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _bucket, Key = key });
                return response.ContentLength;
            }
            catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                return -1;
            }
        }

        public async Task Copy(string sourceKey, string targetKey)
        {
            await _client.CopyObjectAsync(new CopyObjectRequest
            {
                SourceBucket = _bucket,
                SourceKey = sourceKey,
                DestinationBucket = _bucket,
                DestinationKey = targetKey,
            });
        }

        public async Task Delete(string key)
        {
            await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = key });
        }
    }

    // Used when no S3 bucket is configured. Keys become paths under the root folder
    public class LocalObjectStorage : IObjectStorage
    {
        private readonly string _root;

        public string Description => _root;
        public bool IsRemote => false;

        public LocalObjectStorage(string root)
        {
            _root = Path.GetFullPath(root);
            Directory.CreateDirectory(_root);
        }

        public async Task Put(string key, byte[] data, string contentType)
        {
            var path = PathFor(key);
            Directory.CreateDirectory(Path.GetDirectoryName(path));

            // Written next to the target first, so a crash never leaves half a file behind under the real name
            var temporaryPath = path + ".uploading";
            using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write))
            {
                await stream.WriteAsync(data, 0, data.Length);
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(temporaryPath, path);
        }

        public Task PutFile(string key, string path, string contentType)
        {
            var target = PathFor(key);
            if (string.Equals(Path.GetFullPath(path), target, StringComparison.Ordinal)) return Task.CompletedTask;

            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(path, target, true);
            return Task.CompletedTask;
        }

        public Task<Stream> Open(string key)
        {
            var path = PathFor(key);
            Stream stream = File.Exists(path) ? File.OpenRead(path) : null;
            return Task.FromResult(stream);
        }

        public Task<long> Size(string key)
        {
            var path = PathFor(key);
            return Task.FromResult(File.Exists(path) ? new FileInfo(path).Length : -1);
        }

        public Task Copy(string sourceKey, string targetKey)
        {
            var target = PathFor(targetKey);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(PathFor(sourceKey), target, true);
            return Task.CompletedTask;
        }

        public Task Delete(string key)
        {
            var path = PathFor(key);
            if (File.Exists(path)) File.Delete(path);
            return Task.CompletedTask;
        }

        private string PathFor(string key)
        {
            var path = Path.GetFullPath(Path.Combine(_root, key));
            if (!path.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new ArgumentException($"Invalid storage key: {key}");
            }
            return path;
        }
    }
}
