using System.Text.Json;
using NarravoStudio.Domain;

namespace NarravoStudio.Application;

public sealed record EditRevision(string Id, string? ParentId, DateTimeOffset CreatedUtc, Story Story, Timeline Timeline,
    string Description, CaptionTextOverride[]? CaptionOverrides = null);
public sealed record EditHistory(string SchemaVersion, Guid ProjectId, Guid JobId, int CurrentIndex, EditRevision[] Revisions)
{
    public EditRevision Current => Revisions[CurrentIndex];
    public bool CanUndo => CurrentIndex > 0;
    public bool CanRedo => CurrentIndex + 1 < Revisions.Length;
}

/// <summary>Stores immutable editor snapshots beside a render. Each write is atomic and bounded.</summary>
public static class RevisionHistory
{
    public static string PathFor(string projectDirectory, Guid jobId) =>
        Artifacts.Under(Artifacts.Under(projectDirectory, Studio.Revision(jobId)), "edit-history.json");

    public static async Task<EditHistory> OpenAsync(string projectDirectory, Guid projectId, Guid jobId, Story story,
        Timeline timeline, CancellationToken ct)
    {
        var path = PathFor(projectDirectory, jobId);
        if (File.Exists(path))
        {
            try
            {
                var saved = await Artifacts.ReadAsync<EditHistory>(path, ct);
                Validate(saved, projectId, jobId);
                return saved;
            }
            catch (JsonException) { }
        }
        var initial = new EditRevision(Guid.NewGuid().ToString("N"), null, DateTimeOffset.UtcNow, story, timeline,
            "Generated version");
        var history = new EditHistory("1.0", projectId, jobId, 0, [initial]);
        await Artifacts.WriteAsync(path, history, ct);
        return history;
    }

    public static async Task<EditHistory> CommitAsync(string projectDirectory, EditHistory history, Story story,
        Timeline timeline, string description, CancellationToken ct, CaptionTextOverride[]? captionOverrides = null)
    {
        Validate(history, history.ProjectId, history.JobId);
        if (history.Revisions.Length >= 100) throw new StudioException(Failure.Busy, "This edit history reached its 100 revision limit.");
        var kept = history.Revisions.Take(history.CurrentIndex + 1).ToArray();
        var revision = new EditRevision(Guid.NewGuid().ToString("N"), history.Current.Id, DateTimeOffset.UtcNow,
            story, timeline, string.IsNullOrWhiteSpace(description) ? "Edit" : description.Trim(), captionOverrides);
        var next = history with { CurrentIndex = kept.Length, Revisions = [.. kept, revision] };
        await Artifacts.WriteAsync(PathFor(projectDirectory, history.JobId), next, ct);
        return next;
    }

    public static async Task<EditHistory> UndoAsync(string projectDirectory, EditHistory history, CancellationToken ct) =>
        await MoveAsync(projectDirectory, history, -1, ct);

    public static async Task<EditHistory> RedoAsync(string projectDirectory, EditHistory history, CancellationToken ct) =>
        await MoveAsync(projectDirectory, history, 1, ct);

    static async Task<EditHistory> MoveAsync(string projectDirectory, EditHistory history, int delta, CancellationToken ct)
    {
        Validate(history, history.ProjectId, history.JobId);
        var index = history.CurrentIndex + delta;
        if (index < 0 || index >= history.Revisions.Length)
            throw new StudioException(Failure.InvalidInput, delta < 0 ? "There is no earlier revision." : "There is no later revision.");
        var next = history with { CurrentIndex = index };
        await Artifacts.WriteAsync(PathFor(projectDirectory, history.JobId), next, ct);
        return next;
    }

    static void Validate(EditHistory history, Guid projectId, Guid jobId)
    {
        if (history.SchemaVersion != "1.0" || history.ProjectId != projectId || history.JobId != jobId ||
            history.Revisions.Length is < 1 or > 100 || history.CurrentIndex < 0 || history.CurrentIndex >= history.Revisions.Length ||
            history.Revisions.Any(r => r.Story is null || r.Timeline is null || r.Timeline.Segments is null))
            throw new StudioException(Failure.InvalidInput, "The saved edit history is invalid or belongs to another render.");
    }
}
