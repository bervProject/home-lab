using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace BackupManager.Core.Storage;

/// <summary>AWS SDK for .NET implementation of <see cref="IS3Client"/>.</summary>
public sealed class AwsS3Client(IAmazonS3 s3, string bucket) : IS3Client, IS3ObjectReader, IS3ObjectStore
{
    public async Task<IReadOnlyList<S3ObjectInfo>> ListObjectsAsync(string prefix, CancellationToken ct)
    {
        var result = new List<S3ObjectInfo>();
        string? token = null;
        do
        {
            var page = await Call(() => s3.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = bucket, Prefix = prefix, ContinuationToken = token,
            }, ct));
            foreach (var o in page.S3Objects ?? [])
                result.Add(new S3ObjectInfo(o.Key, o.Size ?? 0, DateTime.SpecifyKind(o.LastModified ?? default, DateTimeKind.Utc)));
            token = page.IsTruncated == true ? page.NextContinuationToken : null;
        } while (token is not null);
        return result;
    }

    public async Task DeleteObjectAsync(string key, CancellationToken ct)
        => await Call(() => s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = key }, ct));

    public async Task<Stream> GetObjectAsync(string key, CancellationToken ct)
    {
        try
        {
            var response = await Call(() => s3.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key }, ct));
            return new ResponseStream(response);
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode == "NoSuchKey" || ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new S3ObjectNotFoundException($"Object '{key}' was not found.", ex);
        }
    }

    /// <summary>Stream wrapper that disposes the GetObject response together with its stream.</summary>
    private sealed class ResponseStream(GetObjectResponse response) : Stream
    {
        private readonly Stream _inner = response.ResponseStream;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => _inner.ReadAsync(buffer, ct);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => _inner.ReadAsync(buffer, offset, count, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { _inner.Dispose(); response.Dispose(); }
            base.Dispose(disposing);
        }
    }

    private static readonly HashSet<string> CredentialCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "InvalidAccessKeyId", "SignatureDoesNotMatch", "ExpiredToken", "InvalidToken", "AccessDenied",
        "AuthFailure", "InvalidClientTokenId", "TokenRefreshRequired", "UnrecognizedClientException",
    };

    public async Task<string> InitiateMultipartAsync(string key, CancellationToken ct)
    {
        var response = await Call(() => s3.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest
        {
            BucketName = bucket,
            Key = key,
            StorageClass = S3StorageClass.Standard,
            ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256,
            ChecksumAlgorithm = ChecksumAlgorithm.SHA256,
        }, ct));
        return response.UploadId;
    }

    public async Task<string> UploadPartAsync(string key, string uploadId, int partNumber, Stream data, long length, string sha256Base64, CancellationToken ct)
    {
        var response = await Call(() => s3.UploadPartAsync(new UploadPartRequest
        {
            BucketName = bucket,
            Key = key,
            UploadId = uploadId,
            PartNumber = partNumber,
            InputStream = data,
            PartSize = length,
            ChecksumSHA256 = sha256Base64,
            DisablePayloadSigning = false,
        }, ct));
        return response.ETag;
    }

    public async Task<string?> CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<UploadedPart> parts, CancellationToken ct)
    {
        var response = await Call(() => s3.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
        {
            BucketName = bucket,
            Key = key,
            UploadId = uploadId,
            PartETags = parts.Select(p => new PartETag(p.PartNumber, p.ETag) { ChecksumSHA256 = p.ChecksumSha256 }).ToList(),
        }, ct));
        return response.VersionId;
    }

    public async Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct)
    {
        try
        {
            await Call(() => s3.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
            {
                BucketName = bucket, Key = key, UploadId = uploadId,
            }, ct));
        }
        catch (S3UploadNotFoundException)
        {
            // Already gone. Nothing to abort.
        }
    }

    public async Task<string?> PutObjectAsync(string key, Stream data, long length, string sha256Base64, CancellationToken ct)
    {
        var response = await Call(() => s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = key,
            InputStream = data,
            StorageClass = S3StorageClass.Standard,
            ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256,
            ChecksumSHA256 = sha256Base64,
        }, ct));
        return response.VersionId;
    }

    /// <summary>Runs an SDK call and maps SDK exceptions to the uploader's exception types.</summary>
    private static async Task<T> Call<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (AmazonS3Exception ex)
        {
            throw Map(ex);
        }
        catch (AmazonServiceException ex)
        {
            throw Map(ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException
                                       || (ex is TaskCanceledException))
        {
            // A TaskCanceledException here is an HTTP timeout. Real cancellation is rethrown by the caller's token check.
            if (ex is TaskCanceledException { CancellationToken.IsCancellationRequested: true }) throw;
            throw new S3TransientException(ex.Message, ex);
        }
    }

    private static Exception Map(AmazonServiceException ex)
    {
        var code = ex.ErrorCode ?? "";
        if (code is "NoSuchUpload") return new S3UploadNotFoundException(ex.Message, ex);
        if (code is "BadDigest" or "XAmzContentSHA256Mismatch" or "InvalidDigest"
            || (code == "InvalidRequest" && ex.Message.Contains("checksum", StringComparison.OrdinalIgnoreCase)))
            return new S3ChecksumMismatchException(ex.Message, ex);
        if (CredentialCodes.Contains(code) || ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new S3CredentialException($"AWS credential error ({code}): {ex.Message}", ex);
        if (ex.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)ex.StatusCode >= 500
            || code is "SlowDown" or "RequestTimeout" or "InternalError" or "ServiceUnavailable")
            return new S3TransientException(ex.Message, ex);
        if (ex.ErrorType == ErrorType.Unknown && ex.StatusCode == 0)
            return new S3TransientException(ex.Message, ex);
        return ex;
    }
}
