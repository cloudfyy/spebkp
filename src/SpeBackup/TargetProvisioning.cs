namespace SpeBackup;

internal sealed record TargetProvisioning(string DisplayName, Guid ContainerTypeId, bool Apply)
{
    public static TargetProvisioning Parse(string? name, string? type, bool apply)
    {
        if (name is null || name.Any(char.IsControl) || name.Trim() is not { Length: > 0 and <= 255 } displayName)
            throw new ToolException("--name requires a display name of 1 to 255 characters without control characters.");
        if (!Guid.TryParseExact(type, "D", out var typeId) || typeId == Guid.Empty)
            throw new ToolException("--container-type-id requires the GUID of an existing registered SPE container type.");
        return new TargetProvisioning(displayName, typeId, apply);
    }

    public async Task<ProvisioningResult> RunAsync(
        Cloud cloud, Func<CancellationToken, Task<GraphDrive>> connect, TextWriter diagnostics, CancellationToken ct)
    {
        if (!Apply)
            return Result(applied: false, null, null);

        var graph = await connect(ct);
        var target = await graph.CreateTargetAsync(DisplayName, ContainerTypeId, ct);
        await diagnostics.WriteLineAsync($"Recovery target created: {target.Id}. Save this ID; repeating create-target may create another container.");
        if (target.Status == "inactive")
            await graph.ActivateTargetAsync(target.Id, ct);
        return Result(applied: true, target.Id, "active");

        ProvisioningResult Result(bool applied, string? id, string? status) =>
            new(applied, cloud == Cloud.China ? "china" : "global", DisplayName, ContainerTypeId, id, status);
    }
}

internal sealed record ProvisioningResult(
    bool Applied, string Cloud, string DisplayName, Guid ContainerTypeId, string? TargetContainerId, string? Status);
