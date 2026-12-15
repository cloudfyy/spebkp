using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Identity;

namespace SpeBackup;

internal sealed record ContainerUserMap(Guid SourceObjectId, Guid TargetObjectId);

internal sealed record ContainerIdentityMap(string Checkpoint, string SourceContainer, string TargetContainer, ContainerUserMap[] Users)
{
    private static readonly JsonSerializerOptions MapJson = new(Format.Json)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static async Task<ContainerIdentityMap> ReadAsync(string path, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ToolException("--identity-map must be an absolute path on protected storage.");
        var file = new FileInfo(path);
        AzureServices.ProtectedDirectory(file.DirectoryName ?? throw new ToolException("--identity-map must name a file."), "--identity-map");
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new ToolException("--identity-map must be an existing file outside Git and cannot be a link.");
        await using var stream = file.OpenRead();
        try
        {
            return await JsonSerializer.DeserializeAsync<ContainerIdentityMap>(stream, MapJson, ct)
                ?? throw new ToolException("The container identity map is empty.");
        }
        catch (JsonException)
        {
            throw new ToolException("The container identity map does not match the required JSON format.");
        }
    }

    public void Validate(ArchivedContainerAccess access, string target)
    {
        if (Checkpoint != access.Checkpoint || SourceContainer != access.SourceContainer || TargetContainer != target)
            throw new ToolException("The identity map does not match the resolved checkpoint, source and target.");
        if (Users is not { Length: > 0 })
            throw new ToolException("The identity map requires at least one source and target user pair.");
        var sources = new HashSet<Guid>();
        var targets = new HashSet<Guid>();
        foreach (var pair in Users)
            if (pair is null || pair.SourceObjectId == Guid.Empty || pair.TargetObjectId == Guid.Empty ||
                !sources.Add(pair.SourceObjectId) || !targets.Add(pair.TargetObjectId))
                throw new ToolException("The identity map requires unique, nonempty source and target Entra user IDs.");
    }
}

internal enum ContainerAccessMatchStatus
{
    SourceNotListed, UnsupportedSource, AlreadyMatches, NotListedInTarget, TargetRoleConflict
}

internal enum TargetUserState { ActiveMember, Disabled, Guest, NotFound, UnsupportedUserType }

internal sealed record ContainerAccessMatch(int Row, ContainerRole? SourceRole, ContainerRole? TargetRole, ContainerAccessMatchStatus Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TargetUserState? TargetIdentity = null);

internal sealed record ContainerAccessComparison(
    string Checkpoint, int SourcePermissionRecords, int TargetPermissionRecords, int UnmappedSourceRecords,
    ContainerAccessMatch[] Users)
{
    public static async Task<ContainerAccessComparison> CompareAsync(ArchivedContainerAccess access, GraphDrive target,
        ContainerIdentityMap map, CancellationToken ct, GraphDrive? operatorDirectory = null)
    {
        map.Validate(access, target.ContainerId);
        var permissions = await target.ReadContainerPermissionsAsync(ct);
        var sourceUsers = access.Permissions.ToLookup(permission => permission.UserId);
        var targetUsers = permissions.Select(ContainerPermission.Read).ToLookup(permission => permission.UserId);
        var matches = new ContainerAccessMatch[map.Users.Length];
        for (var index = 0; index < map.Users.Length; index++)
        {
            var pair = map.Users[index];
            var match = Compare(index + 1, sourceUsers[pair.SourceObjectId].ToArray(), targetUsers[pair.TargetObjectId].ToArray());
            if (operatorDirectory is not null && match.Status == ContainerAccessMatchStatus.NotListedInTarget)
            {
                try
                {
                    match = match with { TargetIdentity = await operatorDirectory.ReadTargetUserStateAsync(pair.TargetObjectId, ct) };
                }
                catch (AuthenticationFailedException)
                {
                    throw new ToolException("Operator directory authentication failed. Check the Azure CLI sign-in for the selected cloud and target tenant.");
                }
            }
            matches[index] = match;
        }
        var mapped = map.Users.Select(pair => pair.SourceObjectId).ToHashSet();
        var unmapped = access.Permissions.Count(permission => permission.UserId is not { } id || !mapped.Contains(id));
        return new ContainerAccessComparison(access.Checkpoint, access.Permissions.Length, permissions.Count, unmapped, matches);
    }

    private static ContainerAccessMatch Compare(int row, ContainerPermission[] source, ContainerPermission[] target)
    {
        var desired = SingleDirectRole(source);
        var observed = SingleDirectRole(target);
        var status = source.Length == 0 ? ContainerAccessMatchStatus.SourceNotListed :
            desired is null or ContainerRole.PrincipalOwner ? ContainerAccessMatchStatus.UnsupportedSource :
            target.Length == 0 ? ContainerAccessMatchStatus.NotListedInTarget :
            observed == desired ? ContainerAccessMatchStatus.AlreadyMatches : ContainerAccessMatchStatus.TargetRoleConflict;
        return new ContainerAccessMatch(row, desired, observed, status);
    }

    private static ContainerRole? SingleDirectRole(ContainerPermission[] records) =>
        records is [{ DirectUser: true } permission] ? permission.Role : null;
}
