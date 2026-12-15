using System.Security.Cryptography;
using System.Text.Json;

namespace SpeBackup;

internal sealed record ContainerGrantPlanRow(int Row, ContainerRole Role, bool Add);

internal sealed record ContainerGrantSummary(
    string Checkpoint, string ApprovalDigest, bool Applied, int Added, int AlreadyMatches, ContainerGrantPlanRow[] Users,
    string? RunId = null);

internal sealed class ContainerAccessRestore(Archive archive, GraphDrive target, GraphDrive operatorDirectory, TextWriter diagnostics)
{
    private sealed record PendingGrant(int Row, Guid UserId, ContainerRole Role, string Principal);

    public async Task<ContainerGrantSummary> RunAsync(ArchivedContainerAccess access, ContainerIdentityMap approval,
        Guid tenantId, bool apply, string? confirmation, CancellationToken ct)
    {
        approval.Validate(access, target.ContainerId);
        if (tenantId == Guid.Empty || approval.TargetTenantId != tenantId ||
            approval.Users.Any(user => !ContainerPermission.IsRestorableRole(user.ApprovedRole)))
            throw new ToolException("Grant recovery requires the target tenant and one explicitly approved ordinary role for every mapped user.");
        if (apply ? !Format.IsHash(confirmation) : confirmation is not null)
            throw new ToolException("Use --confirm-plan with the preview's approval digest only when applying container grants.");
        if (access.ContainerTypeId is not { } expectedType || await target.ReadAccessTargetTypeAsync(ct) != expectedType)
            throw new ToolException("Grant recovery requires an active target of the backed-up container type.");

        var current = await ContainerAccessComparison.CompareAsync(access, target, approval, ct);
        var rows = new ContainerGrantPlanRow[current.Users.Length];
        for (var index = 0; index < rows.Length; index++)
        {
            var observed = current.Users[index];
            var approved = approval.Users[index].ApprovedRole;
            if (approved is not { } role || observed.SourceRole != role ||
                observed.Status is ContainerAccessMatchStatus.SourceNotListed or ContainerAccessMatchStatus.UnsupportedSource)
                throw new ToolException($"An approved role does not match an unambiguous archived direct grant (map row {observed.Row}).");
            if (observed.Status == ContainerAccessMatchStatus.TargetRoleConflict)
                throw new ToolException($"An existing target grant conflicts with the approved role (map row {observed.Row}). No roles were changed.");
            rows[index] = new ContainerGrantPlanRow(observed.Row, role, observed.Status == ContainerAccessMatchStatus.NotListedInTarget);
        }

        var pending = new List<PendingGrant>();
        foreach (var row in rows.Where(row => row.Add))
        {
            var user = approval.Users[row.Row - 1];
            var principal = await operatorDirectory.ReadActiveTargetPrincipalNameAsync(user.TargetObjectId, ct);
            pending.Add(new PendingGrant(row.Row, user.TargetObjectId, row.Role, principal));
        }
        var digest = Format.Hash(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = 1, tenantId, expectedType, access.Checkpoint, access.SourceContainer, target.ContainerId,
            approval.Users, rows, pending
        }, Format.Json)));
        var summary = new ContainerGrantSummary(access.Checkpoint, digest, apply, 0, rows.Length - pending.Count, rows);
        if (!apply)
            return summary;
        if (confirmation != digest)
            throw new ToolException("The approved container grant plan changed. Preview it again before applying.");
        if (pending.Count == 0)
            return summary;

        var runId = Format.NewId();
        if (!await archive.WriteRestoreAuditAsync($"access-{runId}-started", new
            {
                targetContainer = target.ContainerId, startedAt = DateTimeOffset.UtcNow, plan = summary with { Applied = false, RunId = runId }
            }, ct))
            throw new ToolException("Could not start the container grant audit; no grants were added.");
        await diagnostics.WriteLineAsync($"Container grant run {runId} started. If interrupted, inspect the target and preview again.");

        foreach (var grant in pending)
        {
            var principal = await operatorDirectory.ReadActiveTargetPrincipalNameAsync(grant.UserId, ct);
            if (!string.Equals(grant.Principal, principal, StringComparison.OrdinalIgnoreCase))
                throw new ToolException($"An approved target UPN changed (map row {grant.Row}). Earlier additions may have applied; preview again.");
            await target.AddContainerGrantAsync(grant.UserId, principal, grant.Role, ct);
        }
        var readback = await ContainerAccessComparison.CompareAsync(access, target, approval, ct);
        if (readback.Users.Any(row => row.Status != ContainerAccessMatchStatus.AlreadyMatches))
            throw new ToolException("Container grant readback did not match the approved roles. Inspect the target before retrying.");
        summary = summary with { Added = pending.Count, RunId = runId };
        if (!await archive.WriteRestoreAuditAsync($"access-{runId}-completed", new
            {
                targetContainer = target.ContainerId, completedAt = DateTimeOffset.UtcNow, summary
            }, ct))
            throw new ToolException("The container grants were verified, but the completion audit could not be written.");
        return summary;
    }
}
