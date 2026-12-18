using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace SpeBackup;

internal sealed record Cloud(Uri Graph, Uri Authority, string StorageSuffix, string VaultSuffix, string[] TransferSuffixes)
{
    public static readonly Cloud China = new(new Uri("https://microsoftgraph.chinacloudapi.cn/"), AzureAuthorityHosts.AzureChina,
        ".blob.core.chinacloudapi.cn", ".vault.azure.cn", [".sharepoint.cn"]);

    public static readonly Cloud Global = new(new Uri("https://graph.microsoft.com/"), AzureAuthorityHosts.AzurePublicCloud,
        ".blob.core.windows.net", ".vault.azure.net", [".sharepoint.com", ".1drv.com"]);

    public static Cloud ForSetting(string? setting) => setting?.Trim().ToLowerInvariant() switch
    {
        null or "china" => China,
        "global" => Global,
        _ => throw new ToolException("SPE_CLOUD must be china or global.")
    };

    public static bool IsSecure(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    public static Uri ServiceOrigin(string value, string suffix, string setting) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && IsSecure(uri) &&
        uri.IdnHost.EndsWith(suffix, StringComparison.Ordinal) && uri.AbsolutePath == "/" && uri.Query.Length == 0
            ? uri : throw new ToolException($"{setting} must be an HTTPS service origin in the selected cloud, without a path or SAS.");
}

internal sealed class AzureServices(Cloud cloud)
{
    private readonly TokenCredential identity = CreateIdentity();

    public (IObjectStore Objects, BlobContainerClient? Logs) Storage()
    {
        var url = Cloud.ServiceOrigin(Required("SPE_BLOB_URL"), cloud.StorageSuffix, "SPE_BLOB_URL");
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

    public async Task<GraphDrive> DriveAsync(HttpClient http, string container, string role, CancellationToken ct) =>
        new(http, cloud, await GraphCredentialAsync(role, ct), container);

    public Guid TenantId => Guid.Parse(GuidValue("SPE_TENANT_ID"));

    public Task<GraphDrive> AccessRecoveryDriveAsync(HttpClient http, string container, CancellationToken ct)
    {
        var accessApp = Guid.Parse(GuidValue("SPE_ACCESS_CLIENT_ID"));
        foreach (var role in new[] { "BACKUP", "RESTORE", "PROVISION" })
            if (Guid.TryParse(Environment.GetEnvironmentVariable($"SPE_{role}_CLIENT_ID"), out var other) && other == accessApp)
                throw new ToolException("Use a separate SPE access recovery application for container grants.");
        return DriveAsync(http, container, "ACCESS", ct);
    }

    public GraphDrive OperatorDirectory(HttpClient http) =>
        new(http, cloud, new AzureCliCredential(new AzureCliCredentialOptions { TenantId = GuidValue("SPE_TENANT_ID") }), container: null);

    public async Task<GraphDrive> ProvisioningClientAsync(HttpClient http, CancellationToken ct) =>
        new(http, cloud, await GraphCredentialAsync("PROVISION", ct), container: null);

    private async Task<TokenCredential> GraphCredentialAsync(string role, CancellationToken ct)
    {
        var tenant = GuidValue("SPE_TENANT_ID");
        var app = GuidValue($"SPE_{role}_CLIENT_ID");
        var secretSetting = $"SPE_{role}_SECRET_NAME";
        if (role is "BACKUP" or "RESTORE")
        {
            var certificateSetting = $"SPE_{role}_CERTIFICATE_PATH";
            var thumbprintSetting = $"SPE_{role}_CERTIFICATE_THUMBPRINT";
            var thumbprint = Environment.GetEnvironmentVariable(thumbprintSetting);
            if (Environment.GetEnvironmentVariable(certificateSetting) is not null)
            {
                if (Environment.GetEnvironmentVariable(secretSetting) is not null)
                    throw new ToolException($"Configure only one of {certificateSetting} and {secretSetting}.");
                var path = WorkerCertificatePath(certificateSetting);
                if (thumbprint is not null)
                    ValidateCertificateThumbprint(path, thumbprintSetting, thumbprint);
                return new ClientCertificateCredential(tenant, app, path,
                    new ClientCertificateCredentialOptions { AuthorityHost = cloud.Authority });
            }
            if (thumbprint is not null)
                throw new ToolException($"{thumbprintSetting} requires {certificateSetting}.");
        }

        var secretName = Required(secretSetting);
        if (secretName.Length > 127 || !secretName.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw new ToolException($"{secretSetting} is not a valid Key Vault secret name.");
        var vaultUrl = Cloud.ServiceOrigin(Required("SPE_VAULT_URL"), cloud.VaultSuffix, "SPE_VAULT_URL");
        var vault = new SecretClient(vaultUrl, identity);
        var secret = (await vault.GetSecretAsync(secretName, cancellationToken: ct)).Value;
        if (string.IsNullOrEmpty(secret.Value))
            throw new ToolException("The configured Key Vault secret is empty.");
        return new ClientSecretCredential(tenant, app, secret.Value, new ClientSecretCredentialOptions
        {
            AuthorityHost = cloud.Authority
        });
    }

    private static string WorkerCertificatePath(string setting)
    {
        var path = Required(setting);
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".pem", StringComparison.OrdinalIgnoreCase))
            throw new ToolException($"{setting} must be the absolute path to the Worker PEM certificate and private key.");
        var file = new FileInfo(path);
        _ = ProtectedDirectory(file.DirectoryName ?? throw new ToolException($"{setting} must name a PEM file."), setting);
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new ToolException($"{setting} must identify an existing PEM file and cannot be a symbolic link.");
        return file.FullName;
    }

    private static void ValidateCertificateThumbprint(string path, string setting, string thumbprint)
    {
        var expected = string.Concat(thumbprint.Where(c => c != ':' && !char.IsWhiteSpace(c)));
        if (expected.Length != 40 || !expected.All(Uri.IsHexDigit))
            throw new ToolException($"{setting} must be a SHA-1 certificate thumbprint (40 hexadecimal digits).");
        try
        {
            using var certificate = X509CertificateLoader.LoadCertificateFromFile(path);
            if (!certificate.Thumbprint.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new ToolException($"The Worker PEM certificate does not match {setting}.");
        }
        catch (Exception error) when (error is CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new ToolException($"Could not read the certificate in the Worker PEM to verify {setting}.");
        }
    }

    public static ScratchDisk GetScratchDisk()
    {
        var fullPath = ProtectedDirectory(Required("SPE_SCRATCH_DIR"), "SPE_SCRATCH_DIR");
        if (!Directory.Exists(fullPath))
            throw new ToolException("SPE_SCRATCH_DIR must be an existing directory on protected storage.");
        return new ScratchDisk(fullPath);
    }

    public static string ProtectedDirectory(string path, string setting)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ToolException($"{setting} must be an absolute path on protected storage.");
        var fullPath = Path.GetFullPath(path);
        for (var directory = new DirectoryInfo(fullPath); directory is not null; directory = directory.Parent)
        {
            if ((directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) ||
                Path.Exists(Path.Combine(directory.FullName, ".git")))
                throw new ToolException($"{setting} must be outside Git worktrees and cannot traverse a link.");
        }
        return fullPath;
    }

    private static TokenCredential CreateIdentity() =>
        new ManagedIdentityCredential(Environment.GetEnvironmentVariable("SPE_MI_CLIENT_ID") is { } value
            ? ManagedIdentityId.FromUserAssignedClientId(RequireGuid(value, "SPE_MI_CLIENT_ID"))
            : ManagedIdentityId.SystemAssigned);

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) is { } value && !string.IsNullOrWhiteSpace(value)
            ? value.Trim() : throw new ToolException($"Set {name} in the runtime environment.");

    private static string GuidValue(string name) => RequireGuid(Required(name), name);

    private static string RequireGuid(string value, string name) =>
        Guid.TryParseExact(value, "D", out var guid) && guid != Guid.Empty
            ? guid.ToString("D") : throw new ToolException($"{name} must be a non-empty GUID.");

    private static string ContainerName(string name)
    {
        var value = Required(name);
        if (value.Length is < 3 or > 63 || value[0] == '-' || value[^1] == '-' ||
            value.Contains("--", StringComparison.Ordinal) ||
            !value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            throw new ToolException($"{name} must be a valid private Blob container name.");
        return value;
    }
}

internal sealed class AzureObjects(BlobContainerClient state, BlobContainerClient archive) : IObjectStore
{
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
}
