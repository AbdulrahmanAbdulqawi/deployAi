using Amazon.S3;
using Amazon.S3.Model;
using DeployAI.Core.Uploads;
using DeployAI.Infrastructure.Uploads;
using Microsoft.Extensions.Options;

namespace DeployAI.Providers.HetznerStorage;

/// <summary>Uploaded projects in DeployAt's own S3-compatible bucket (<see cref="UploadStorageOptions"/>).</summary>
public sealed class S3UploadBlobStore : IUploadBlobStore, IDisposable
{
    private readonly string _bucket;
    private readonly AmazonS3Client? _client;

    /// <param name="options">The bucket and its keys; unset means uploads are off.</param>
    /// <param name="httpClientFactory">Test seam only; null in production.</param>
    public S3UploadBlobStore(IOptions<UploadStorageOptions> options, Amazon.Runtime.HttpClientFactory? httpClientFactory = null)
    {
        var settings = options.Value;
        _bucket = settings.Bucket?.Trim() ?? string.Empty;
        if (!settings.UsesBucket)
        {
            return;
        }

        // The same settings HetznerStorageProvider.CreateClient needs for any call to succeed there.
        var config = new AmazonS3Config
        {
            ServiceURL = settings.Endpoint!.Trim(),
            ForcePathStyle = true,
            AuthenticationRegion = settings.Region!.Trim(),
            RequestChecksumCalculation = Amazon.Runtime.RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = Amazon.Runtime.ResponseChecksumValidation.WHEN_REQUIRED,
        };
        if (httpClientFactory is not null)
        {
            config.HttpClientFactory = httpClientFactory;
        }

        _client = new AmazonS3Client(settings.AccessKey!.Trim(), settings.SecretKey!.Trim(), config);
    }

    public bool IsConfigured => _client is not null;

    private AmazonS3Client Client => _client ?? throw new InvalidOperationException("Upload storage is not configured.");

    public Task WriteAsync(string key, Stream content, CancellationToken cancellationToken) =>
        Client.PutObjectAsync(
            new PutObjectRequest { BucketName = _bucket, Key = key, InputStream = content, AutoCloseStream = false },
            cancellationToken);

    public async Task<Stream> OpenAsync(string key, long offset, long? length, CancellationToken cancellationToken)
    {
        var request = new GetObjectRequest { BucketName = _bucket, Key = key };
        if (length is { } count)
        {
            request.ByteRange = new ByteRange(offset, offset + count - 1);
        }
        else if (offset > 0)
        {
            request.ByteRange = new ByteRange($"bytes={offset}-");
        }

        return (await Client.GetObjectAsync(request, cancellationToken)).ResponseStream;
    }

    public async Task DeletePrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        while (true)
        {
            var page = await Client.ListObjectsV2Async(
                new ListObjectsV2Request { BucketName = _bucket, Prefix = prefix }, cancellationToken);
            if (page.S3Objects is not { Count: > 0 } found)
            {
                return;
            }

            // Throws when any key fails, so the caller keeps its record and the next run tries again.
            await Client.DeleteObjectsAsync(
                new DeleteObjectsRequest
                {
                    BucketName = _bucket,
                    Objects = found.Select(o => new KeyVersion { Key = o.Key }).ToList(),
                },
                cancellationToken);
        }
    }

    public void Dispose() => _client?.Dispose();
}
