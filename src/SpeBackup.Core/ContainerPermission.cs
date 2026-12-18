using System.Text.Json;

namespace SpeBackup;

internal enum ContainerRole { Owner, Manager, Writer, Reader, PrincipalOwner }
internal enum TargetUserState { ActiveMember, Disabled, Guest, NotFound, UnsupportedUserType }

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
