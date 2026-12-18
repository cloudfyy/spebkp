using System.Text.Json;
using static SpeBackup.MetadataColumn;

namespace SpeBackup;

internal sealed record RestoredFile(string SourceItemId, string TargetItemId);
internal sealed record RestoreCompletion(string TargetContainer, RestoreSummary Summary, RestoredFile[] Verified);

internal sealed record FileMetadataRestoreResult(
    string Checkpoint, string RestoreRunId, bool Applied, int FilesInRun, int FilesWithChanges, int FieldChanges, int SkippedFields);

internal sealed class FileMetadataRestore(GraphDrive target)
{
    private static readonly string[] Types = ["text", "boolean", "number", "choice"];
    private sealed record ColumnPolicy(string Type, JsonElement Definition);
    private sealed record FilePatch(string Id, string ETag, Dictionary<string, JsonElement> Fields);

    public async Task<FileMetadataRestoreResult> RunAsync(
        Snapshot snapshot, FileMetadataReport report, RestoreCompletion audit, string runId, bool apply, CancellationToken ct)
    {
        ValidateAudit(snapshot, audit, target.ContainerId, runId);
        if (audit.Verified.Length == 0)
            return new FileMetadataRestoreResult(snapshot.Point.Id, runId, apply, 0, 0, 0, 0);

        var columns = await target.ReadColumnDefinitionsAsync(ct);
        var policies = new Dictionary<string, ColumnPolicy>(StringComparer.Ordinal);
        foreach (var (name, source) in report.Columns)
        {
            if (columns.TryGetValue(name, out var destination) && CompatibleColumn(name, source, destination) is { } policy)
                policies.Add(name, policy);
        }

        var patches = new List<FilePatch>();
        var skipped = 0;
        foreach (var pair in audit.Verified)
        {
            var entry = snapshot.Entries[pair.SourceItemId];
            var saved = report.Files[pair.SourceItemId];
            var candidates = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (name, value) in saved.Fields)
            {
                if (policies.TryGetValue(name, out var policy) && Accepts(policy, value))
                    candidates.Add(name, value);
                else
                    skipped++;
            }
            if (candidates.Count == 0)
                continue;

            var current = await target.ReadItemFieldsAsync(pair.TargetItemId, ItemKind.File, ct);
            var changes = candidates.Where(field => !current.Matches(field.Key, field.Value))
                .ToDictionary(field => field.Key, field => field.Value, StringComparer.Ordinal);
            if (changes.Count == 0)
                continue;
            var etag = current.RequireConditionalETag();
            if (current.Item.Size != entry.Size || await target.HashFileAsync(pair.TargetItemId, ct) != entry.Sha256)
                throw new ToolException("A restore target no longer matches the backed-up file. No metadata changes were made.");
            patches.Add(new FilePatch(pair.TargetItemId, etag, changes));
        }

        if (apply)
        {
            foreach (var patch in patches)
            {
                await target.PatchItemFieldsAsync(patch.Id, patch.ETag, patch.Fields, ct);
                var observed = await target.ReadItemFieldsAsync(patch.Id, ItemKind.File, ct);
                if (patch.Fields.Any(field => !observed.Matches(field.Key, field.Value)))
                    throw new ToolException("The file metadata update could not be verified. Some updates may have applied; preview again before retrying.");
            }
        }
        return new FileMetadataRestoreResult(snapshot.Point.Id, runId, apply, audit.Verified.Length, patches.Count,
            patches.Sum(patch => patch.Fields.Count), skipped);
    }

    private static void ValidateAudit(Snapshot snapshot, RestoreCompletion audit, string target, string runId)
    {
        if (!Format.IsCheckpoint(runId) || audit.TargetContainer != target || audit.Summary is not { Applied: true } summary ||
            summary.RunId != runId || summary.Checkpoint != snapshot.Point.Id || audit.Verified is null ||
            summary.FilesVerified != audit.Verified.Length || summary.FilesCreated < 0 || summary.FilesRenamed < 0 ||
            summary.FilesReplaced < 0 || (long)summary.FilesCreated + summary.FilesRenamed + summary.FilesReplaced != summary.FilesVerified)
            throw new ToolException("The completed restore run does not match the requested checkpoint and target.");
        var sources = new HashSet<string>(StringComparer.Ordinal);
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in audit.Verified)
        {
            if (pair is null || !Format.IsId(pair.SourceItemId) || !Format.IsId(pair.TargetItemId) ||
                !sources.Add(pair.SourceItemId) || !targets.Add(pair.TargetItemId) ||
                !snapshot.Entries.TryGetValue(pair.SourceItemId, out var entry) || entry.Kind != ItemKind.File)
                throw new ToolException("The completed restore audit contains an invalid or ambiguous file mapping.");
        }
    }

    private static ColumnPolicy? CompatibleColumn(string name, JsonElement source, JsonElement target)
    {
        if (!IsWritable(name, target) || Field(source, "hidden").ValueKind == JsonValueKind.True)
            return null;
        var sourceTypes = Types.Where(type => Field(source, type).ValueKind == JsonValueKind.Object).ToArray();
        var targetTypes = Types.Where(type => Field(target, type).ValueKind == JsonValueKind.Object).ToArray();
        if (sourceTypes is not [var kind] || targetTypes is not [var targetKind] || kind != targetKind)
            return null;
        var before = Field(source, kind);
        var after = Field(target, kind);
        if ((kind == "text" && (!IsPlainText(before) || !IsPlainText(after))) ||
            (kind == "choice" && (!SingleChoice(before) || !SingleChoice(after))))
            return null;
        return new ColumnPolicy(kind, after);
    }

    private static bool Accepts(ColumnPolicy column, JsonElement value) => column.Type switch
    {
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "number" => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) &&
            Bound(column.Definition, "minimum", bound => number >= bound) && Bound(column.Definition, "maximum", bound => number <= bound),
        "text" => value.ValueKind == JsonValueKind.String && value.GetString() is { } text &&
            AcceptsText(column.Definition, text),
        "choice" => value.ValueKind == JsonValueKind.String &&
            (Field(column.Definition, "allowTextEntry").ValueKind == JsonValueKind.True ||
                (Field(column.Definition, "choices") is { ValueKind: JsonValueKind.Array } choices &&
                    choices.EnumerateArray().Any(option => option.ValueKind == JsonValueKind.String && JsonElement.DeepEquals(option, value)))),
        _ => false
    };

    private static bool Bound(JsonElement definition, string name, Func<double, bool> matches) => Field(definition, name) switch
    {
        { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => true,
        { ValueKind: JsonValueKind.Number } value when value.TryGetDouble(out var limit) && double.IsFinite(limit) => matches(limit),
        _ => false
    };

    private static bool SingleChoice(JsonElement definition) => Text(definition, "displayAs") is "dropDownMenu" or "radioButtons";
}
