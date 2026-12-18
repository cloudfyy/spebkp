using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using Azure;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace SpeBackup;

internal sealed class AzureObjects(BlobContainerClient state, BlobContainerClient archive) : IObjectStore
{
    public static (IObjectStore Objects, BlobContainerClient? Logs) Connect(Cloud cloud, TokenCredential identity)
    {
        var url = Cloud.ServiceOrigin(AzureServices.Required("SPE_BLOB_URL"), cloud.StorageSuffix, "SPE_BLOB_URL");
        var state = ContainerName("SPE_STATE_CONTAINER");
        var archive = ContainerName("SPE_ARCHIVE_CONTAINER");
        if (state == archive)
            throw new ToolException("Use separate state and archive Blob containers.");
        var logs = Environment.GetEnvironmentVariable("SPE_LOG_CONTAINER") is null ? null : ContainerName("SPE_LOG_CONTAINER");
        if (logs == state || logs == archive)
            throw new ToolException("SPE_LOG_CONTAINER must be separate from the state and archive Blob containers.");
        var options = new BlobClientOptions(BlobClientOptions.ServiceVersion.V2023_11_03)
        {
            Audience = new BlobAudience(url.GetLeftPart(UriPartial.Authority))
        };
        var service = new BlobServiceClient(url, identity, options);
        return (
            new AzureObjects(service.GetBlobContainerClient(state), service.GetBlobContainerClient(archive)),
            logs is null ? null : service.GetBlobContainerClient(logs));
    }

    public async Task<BlobRead?> OpenAsync(Area area, string key, CancellationToken ct)
    {
        try
        {
            var value = (await Container(area).GetBlobClient(key).DownloadStreamingAsync(cancellationToken: ct)).Value;
            return new BlobRead(value.Content, value.Details.ETag.ToString(), value.Details.ContentLength);
        }
        catch (RequestFailedException error) when (error.Status == 404 && error.ErrorCode == "BlobNotFound")
        {
            return null;
        }
    }

    public async Task<RangeSource> OpenRangesAsync(Area area, string key, CancellationToken ct)
    {
        var blob = Container(area).GetBlobClient(key);
        var properties = (await blob.GetPropertiesAsync(cancellationToken: ct)).Value;
        return new RangeSource(blob.Uri.AbsoluteUri, properties.ETag.ToString(), properties.ContentLength, async (offset, buffer, token) =>
        {
            var response = await blob.DownloadStreamingAsync(new BlobDownloadOptions
            {
                Range = new HttpRange(offset, buffer.Length),
                Conditions = new BlobRequestConditions { IfMatch = properties.ETag }
            }, token);
            await using var body = response.Value.Content;
            if (response.GetRawResponse().Status != 206 || response.Value.Details.ETag != properties.ETag ||
                !ContentRangeHeaderValue.TryParse(response.Value.Details.ContentRange, out var range))
                throw new ToolException("Azure Blob Storage did not return partial content from the expected version.");
            await RangeSource.ReadBodyAsync(body, range, offset, buffer, properties.ContentLength, token);
        });
    }

    public async Task<bool> PutAsync(Area area, string key, Stream body, string? ifMatch, CancellationToken ct)
    {
        var conditions = ifMatch is null
            ? new BlobRequestConditions { IfNoneMatch = ETag.All }
            : new BlobRequestConditions { IfMatch = new ETag(ifMatch) };
        try
        {
            await Container(area).GetBlobClient(key)
                .UploadAsync(body, new BlobUploadOptions { Conditions = conditions }, ct);
            return true;
        }
        catch (RequestFailedException error) when
            ((error.Status, error.ErrorCode) is (412, "ConditionNotMet") or (409, "BlobAlreadyExists"))
        {
            return false;
        }
    }

    public async IAsyncEnumerable<string> ListAsync(Area area, string prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var blob in Container(area).GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix, ct))
            yield return blob.Name;
    }

    private BlobContainerClient Container(Area area) => area == Area.State ? state : archive;

    private static string ContainerName(string name)
    {
        var value = AzureServices.Required(name);
        if (value.Length is < 3 or > 63 || value[0] == '-' || value[^1] == '-' ||
            value.Contains("--", StringComparison.Ordinal) ||
            !value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            throw new ToolException($"{name} must be a valid private Blob container name.");
        return value;
    }
}
