using System.Text.Json;

namespace SpeBackup;

internal enum ContainerRole { Owner, Manager, Writer, Reader, PrincipalOwner }

internal sealed record ContainerPermission(ContainerRole? Role, Guid? UserId, bool DirectUser)
{
    public static bool IsRestorableRole(ContainerRole? role) =>
        role is ContainerRole.Owner or ContainerRole.Manager or ContainerRole.Writer or ContainerRole.Reader;

    public static ContainerPermission Read(JsonElement permission)
    {
        if (permission.ValueKind != JsonValueKind.Object)
            throw new ToolException("A container permission record is invalid.");

        ContainerRole? role = null;
        if (permission.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array &&
            roles.GetArrayLength() == 1 && roles[0].ValueKind == JsonValueKind.String)
            role = roles[0].GetString() switch
            {
                "owner" => ContainerRole.Owner,
                "manager" => ContainerRole.Manager,
                "writer" => ContainerRole.Writer,
                "reader" => ContainerRole.Reader,
                "principalOwner" => ContainerRole.PrincipalOwner,
                _ => null
            };

        if (!permission.TryGetProperty("grantedToV2", out var principal) || principal.ValueKind != JsonValueKind.Object ||
            !principal.TryGetProperty("user", out var user) || user.ValueKind != JsonValueKind.Object ||
            !user.TryGetProperty("id", out var userId) || userId.ValueKind != JsonValueKind.String ||
            !userId.TryGetGuid(out var objectId) || objectId == Guid.Empty)
            return new ContainerPermission(role, null, false);

        var directUser = !HasValue(permission, "link") && !HasValue(permission, "inheritedFrom") &&
            !HasValue(principal, "group") && !HasValue(principal, "application") &&
            !HasValue(principal, "siteGroup") && !HasValue(principal, "sharePointGroup");
        return new ContainerPermission(role, objectId, directUser);
    }

    private static bool HasValue(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;
}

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
