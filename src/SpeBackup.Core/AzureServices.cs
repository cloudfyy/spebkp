using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Azure.Core;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;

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

internal sealed class AzureServices
{
    private readonly Cloud cloud;
    private readonly Func<string, string?> readSetting;

    public AzureServices(Cloud cloud) : this(cloud, Environment.GetEnvironmentVariable) { }

    public AzureServices(Cloud cloud, Func<string, string?> readSetting)
    {
        this.cloud = cloud;
        this.readSetting = readSetting;
        Identity = CreateIdentity(readSetting("SPE_MI_CLIENT_ID"));
    }

    internal TokenCredential Identity { get; }

    public async Task<GraphDrive> DriveAsync(HttpClient http, string container, string role, CancellationToken ct) =>
        new(http, cloud, await GraphCredentialAsync(role, ct), container);

    public async Task<GraphDrive> DriveAsync(
        HttpClient http, string container, string role, GraphRetryOptions retryOptions, CancellationToken ct) =>
        new(http, cloud, await GraphCredentialAsync(role, ct), container, retryOptions);

    public Guid TenantId => Guid.Parse(GuidValue("SPE_TENANT_ID"));

    public Task<GraphDrive> AccessRecoveryDriveAsync(HttpClient http, string container, CancellationToken ct)
    {
        var accessApp = Guid.Parse(GuidValue("SPE_ACCESS_CLIENT_ID"));
        foreach (var role in new[] { "BACKUP", "RESTORE", "PROVISION" })
            if (Guid.TryParse(readSetting($"SPE_{role}_CLIENT_ID"), out var other) && other == accessApp)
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
            var thumbprint = readSetting(thumbprintSetting);
            if (readSetting(certificateSetting) is not null)
            {
                if (readSetting(secretSetting) is not null)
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

        var secretName = RequiredSetting(secretSetting);
        if (secretName.Length > 127 || !secretName.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw new ToolException($"{secretSetting} is not a valid Key Vault secret name.");
        var vaultUrl = Cloud.ServiceOrigin(RequiredSetting("SPE_VAULT_URL"), cloud.VaultSuffix, "SPE_VAULT_URL");
        var vault = new SecretClient(vaultUrl, Identity);
        var secret = (await vault.GetSecretAsync(secretName, cancellationToken: ct)).Value;
        if (string.IsNullOrEmpty(secret.Value))
            throw new ToolException("The configured Key Vault secret is empty.");
        return new ClientSecretCredential(tenant, app, secret.Value, new ClientSecretCredentialOptions
        {
            AuthorityHost = cloud.Authority
        });
    }

    private string WorkerCertificatePath(string setting)
    {
        var path = RequiredSetting(setting);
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

    public static ScratchDisk GetScratchDisk() => GetScratchDisk(Environment.GetEnvironmentVariable);

    public static ScratchDisk GetScratchDisk(Func<string, string?> readSetting)
    {
        var fullPath = ProtectedDirectory(RequiredValue("SPE_SCRATCH_DIR", readSetting("SPE_SCRATCH_DIR")), "SPE_SCRATCH_DIR");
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

    private static TokenCredential CreateIdentity(string? value) =>
        new ManagedIdentityCredential(value is not null
            ? ManagedIdentityId.FromUserAssignedClientId(RequireGuid(value, "SPE_MI_CLIENT_ID"))
            : ManagedIdentityId.SystemAssigned);

    internal static string Required(string name) =>
        RequiredValue(name, Environment.GetEnvironmentVariable(name));

    private string RequiredSetting(string name) => RequiredValue(name, readSetting(name));

    private static string RequiredValue(string name, string? value) =>
        !string.IsNullOrWhiteSpace(value) ? value.Trim() : throw new ToolException($"Set {name} in the runtime settings.");

    private string GuidValue(string name) => RequireGuid(RequiredSetting(name), name);

    private static string RequireGuid(string value, string name) =>
        Guid.TryParseExact(value, "D", out var guid) && guid != Guid.Empty
            ? guid.ToString("D") : throw new ToolException($"{name} must be a non-empty GUID.");
}
