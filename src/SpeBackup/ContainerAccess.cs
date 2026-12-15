using System.Text.Json;

namespace SpeBackup;

internal sealed record ContainerAccessSummary(
    string Checkpoint, int PermissionRecords, int Owners, int Managers, int Writers, int Readers,
    int PrincipalOwners, int UnclassifiedRoleRecords, int EntraUserIdRecords)
{
    public static ContainerAccessSummary FromAudit(string checkpoint, string scope, AccessAudit audit)
    {
        if (audit.Container.ValueKind != JsonValueKind.Object ||
            !audit.Container.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { } container || !Format.IsContainer(container) || Format.ScopeKey(container) != scope ||
            audit.Permissions is null)
            throw new ToolException("The container access report is invalid or does not match the backup source.");

        var counts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["owner"] = 0, ["manager"] = 0, ["writer"] = 0, ["reader"] = 0, ["principalOwner"] = 0
        };
        var unclassified = 0;
        var userIds = 0;
        foreach (var permission in audit.Permissions)
        {
            if (permission.ValueKind != JsonValueKind.Object)
                throw new ToolException("The container access report contains an invalid permission record.");
            if (permission.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array &&
                roles.GetArrayLength() == 1 && roles[0].ValueKind == JsonValueKind.String &&
                roles[0].GetString() is { } role && counts.TryGetValue(role, out var count))
                counts[role] = count + 1;
            else
                unclassified++;

            if (permission.TryGetProperty("grantedToV2", out var principal) && principal.ValueKind == JsonValueKind.Object &&
                principal.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object &&
                user.TryGetProperty("id", out var userId) && userId.ValueKind == JsonValueKind.String &&
                userId.TryGetGuid(out var objectId) && objectId != Guid.Empty)
                userIds++;
        }

        return new ContainerAccessSummary(checkpoint, audit.Permissions.Count, counts["owner"], counts["manager"],
            counts["writer"], counts["reader"], counts["principalOwner"], unclassified, userIds);
    }
}
