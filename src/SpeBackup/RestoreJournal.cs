using System.Globalization;
using System.Text.Json.Serialization;

namespace SpeBackup;

internal sealed record RestoreVersionBinding(string VersionId, string ReportHash);

internal sealed record RestoreRequest(
    string Checkpoint, string ManifestHash, string TargetContainer, string RootId, string? Path, string? Into, ConflictMode Mode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RestoreVersionBinding? HistoricalVersion = null);

internal sealed record RestorePlan(int Schema, RestoreRequest Request, List<RestoreStep> Steps);

internal sealed record RestoreProgress(string ParentId, TargetItem? Written = null, bool Verified = false, UploadSessionState? Upload = null);

internal sealed class RestoreJournal : IAsyncDisposable
{
    private const int ContentSchema = 1;
    private const int HistoricalSchema = 2;
    private readonly string directory;
    private readonly FileStream guard;

    public RestoreJournal(ScratchDisk scratch, string runId, bool resume)
    {
        if (!Format.IsCheckpoint(runId))
            throw new ToolException("The restore run ID is invalid.");
        directory = scratch.PrepareWorkspace(Path.Combine("restore-jobs", runId), mustExist: resume);
        guard = ScratchDisk.Open(Path.Combine(directory, "run.lock"), FileMode.OpenOrCreate);
    }

    public Task SavePlanAsync(RestoreRequest request, List<RestoreStep> steps, CancellationToken ct) =>
        ScratchDisk.WriteJsonAsync(Path.Combine(directory, "plan.json"), new RestorePlan(SchemaFor(request), request, steps), ct);

    public async Task<List<RestoreStep>> ReadPlanAsync(RestoreRequest request, CancellationToken ct)
    {
        var plan = await ScratchDisk.ReadJsonAsync<RestorePlan>(Path.Combine(directory, "plan.json"), ct);
        if (plan is null || plan.Schema != SchemaFor(request) || plan.Request != request || plan.Steps is null)
            throw new ToolException("The restore journal does not match the checkpoint, target or restore options. Resume with the original settings.");
        return plan.Steps;
    }

    public Task<RestoreProgress?> ReadAsync(int step, CancellationToken ct) =>
        ScratchDisk.ReadJsonAsync<RestoreProgress>(StepPath(step), ct);

    public Task SaveAsync(int step, RestoreProgress progress, CancellationToken ct) =>
        ScratchDisk.WriteJsonAsync(StepPath(step), progress, ct);

    public ValueTask DisposeAsync() => guard.DisposeAsync();

    private static int SchemaFor(RestoreRequest request) =>
        request.HistoricalVersion is null ? ContentSchema : HistoricalSchema;

    private string StepPath(int step) => Path.Combine(directory, $"step-{step.ToString(CultureInfo.InvariantCulture)}.json");
}
