using System.Text.Json;

namespace SpeBackup;

internal sealed record ArchivedContainerAccess(
    string Checkpoint, string SourceContainer, ContainerPermission[] Permissions, Guid? ContainerTypeId = null)
{
    public static ArchivedContainerAccess FromAudit(string checkpoint, string scope, AccessAudit audit)
    {
        if (audit.Container.ValueKind != JsonValueKind.Object ||
            !audit.Container.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { } container || !Format.IsContainer(container) || Format.ScopeKey(container) != scope ||
            audit.Permissions is null)
            throw new ToolException("The container access report is invalid or does not match the backup source.");

        var typeId = audit.Container.TryGetProperty("containerTypeId", out var rawType) &&
            rawType.ValueKind == JsonValueKind.String && rawType.TryGetGuid(out var type) && type != Guid.Empty
            ? type : (Guid?)null;
        return new ArchivedContainerAccess(checkpoint, container, audit.Permissions.Select(ContainerPermission.Read).ToArray(), typeId);
    }
}

internal sealed record ContainerAccessSummary(
    string Checkpoint, int PermissionRecords, int Owners, int Managers, int Writers, int Readers,
    int PrincipalOwners, int UnclassifiedRoleRecords, int EntraUserIdRecords)
{
    public static ContainerAccessSummary FromAccess(ArchivedContainerAccess access)
    {
        var roles = access.Permissions.ToLookup(permission => permission.Role);
        return new ContainerAccessSummary(access.Checkpoint, access.Permissions.Length, roles[ContainerRole.Owner].Count(),
            roles[ContainerRole.Manager].Count(), roles[ContainerRole.Writer].Count(), roles[ContainerRole.Reader].Count(),
            roles[ContainerRole.PrincipalOwner].Count(), roles[null].Count(), access.Permissions.Count(permission => permission.UserId is not null));
    }
}
