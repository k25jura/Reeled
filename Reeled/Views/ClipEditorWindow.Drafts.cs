using Microsoft.UI.Xaml;
using Reeled.Helpers;
using Reeled.Models.Editing;
using Reeled.Services.Editing;
using Reeled.ViewModels;

namespace Reeled.Views;

/// <summary>Keeps a copy of unsaved work on the disk, so a crash costs seconds and not the whole edit.</summary>
public sealed partial class ClipEditorWindow
{
    private readonly DispatcherTimer draftTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly SemaphoreSlim draftGate = new(1);
    private string? draftPath;
    private EditSequence? draftSequence;
    private DateTime? projectModifiedUtc;
    private bool draftsStopped;

    /// <summary>The draft this window keeps or was opened from.</summary>
    internal string? DraftPath => draftPath ?? initialDraft;

    private void StartDrafts()
    {
        // The sequence is replaced on every edit, so comparing references is all a check costs
        draftTimer.Tick += (_, _) => _ = SyncDraftAsync();
        draftTimer.Start();
    }

    private async Task SyncDraftAsync()
    {
        if (closed || draftsStopped || loading || draftGate.CurrentCount == 0) return;
        await draftGate.WaitAsync();
        try
        {
            if (closed || draftsStopped) return;
            if (!HasUnsavedProject)
            {
                await RemoveDraftFileAsync();
                return;
            }
            var sequence = document.Sequence;
            if (ReferenceEquals(sequence, draftSequence)) return;
            draftPath ??= EditorDrafts.NewPath();
            await EditorDrafts.WriteAsync(draftPath, new DraftFile(1, projectPath, projectModifiedUtc, sequence));
            draftSequence = sequence;
        }
        catch (Exception ex) { Log.Error("Editor SyncDraft", ex); }
        finally { draftGate.Release(); }
    }

    private async Task RemoveDraftFileAsync()
    {
        if (draftPath is not { } path) return;
        await EditorDrafts.DeleteAsync(path);
        draftPath = null;
        draftSequence = null;
    }

    /// <summary>The work was saved or discarded: no more drafts, and the one on the disk goes.</summary>
    private async Task EndDraftsAsync()
    {
        draftsStopped = true;
        draftTimer.Stop();
        await draftGate.WaitAsync();
        try { await RemoveDraftFileAsync(); }
        finally { draftGate.Release(); }
    }

    private async Task ReadDraftAsync(string path)
    {
        projectDialogOpen = true;
        try
        {
            if (await EditorDrafts.ReadAsync(path) is not { Version: 1, Sequence: { } sequence } draft)
                throw new InvalidDataException(L("InvalidProject"));
            var project = draft.ProjectPath;
            bool changed = false;
            if (project != null)
            {
                // Saving goes over the project, so it has to be the one this work was based on
                changed = EditorLauncher.IsOpenElsewhere(project, this) ||
                    await EditorDrafts.ModifiedAsync(project) != draft.ProjectModifiedUtc;
                if (changed) project = null;
            }
            if (closed) return;
            LoadProject(PrepareSequence(sequence), project);
            // Not what is in the project file, whatever that is
            cleanSequence = new EditSequence([]);
            projectModifiedUtc = project == null ? null : draft.ProjectModifiedUtc;
            draftPath = path;
            draftSequence = document.Sequence;
            Status.Text = changed ? L("DraftProjectChanged") : "";
        }
        catch (Exception ex) { if (!closed) Status.Text = ex.Message; }
        finally { projectDialogOpen = false; }
    }
}
