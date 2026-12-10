using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace ActivityService.Services;

internal interface IEditorialFileStorage
{
    Task Upload(string key, byte[] bytes, string mime, CancellationToken ct);
    Task<string> DownloadUrl(string key, CancellationToken ct);
    Task Delete(string key, CancellationToken ct);
}

internal sealed class EditorialFileStorage(IConfiguration config) : IEditorialFileStorage
{
    private string Bucket => config["Media:Editorial:R2:Bucket"] ?? "";

    private AmazonS3Client Client()
    {
        var endpoint = config["Media:Editorial:R2:Endpoint"];
        var accessKey = config["Media:Editorial:R2:AccessKeyId"];
        var secret = config["Media:Editorial:R2:SecretAccessKey"];
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || !uri.Host.EndsWith(".r2.cloudflarestorage.com", StringComparison.Ordinal) || uri.AbsolutePath != "/"
            || string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(Bucket))
            throw new HttpRequestException("Editorial R2 storage is unconfigured.");
        return new AmazonS3Client(new BasicAWSCredentials(accessKey, secret),
            new AmazonS3Config { ServiceURL = endpoint, ForcePathStyle = true, AuthenticationRegion = "auto" });
    }

    public async Task Upload(string key, byte[] bytes, string mime, CancellationToken ct)
    {
        using var client = Client();
        using var body = new MemoryStream(bytes, writable: false);
        try
        {
            await client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = Bucket, Key = key, InputStream = body, ContentType = mime,
                DisablePayloadSigning = true, DisableDefaultChecksumValidation = true,
            }, ct);
        }
        catch (AmazonS3Exception e) { throw new HttpRequestException("Editorial R2 upload failed.", e); }
    }

    public async Task<string> DownloadUrl(string key, CancellationToken ct)
    {
        using var client = Client();
        return await client.GetPreSignedURLAsync(new GetPreSignedUrlRequest
        {
            BucketName = Bucket, Key = key, Verb = HttpVerb.GET, Expires = DateTime.UtcNow.AddMinutes(2),
        });
    }

    public async Task Delete(string key, CancellationToken ct)
    {
        using var client = Client();
        try { await client.DeleteObjectAsync(Bucket, key, ct); }
        catch (AmazonS3Exception e) { throw new HttpRequestException("Editorial R2 cleanup failed.", e); }
    }
}
