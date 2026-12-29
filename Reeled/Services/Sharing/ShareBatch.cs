using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Reeled.Models;

namespace Reeled.Services.Sharing;

public enum ShareItemState { Waiting, Running, Done, Failed, Cancelled }

/// <summary>One clip of a batch and how it went.</summary>
public sealed partial class ShareBatchItem(ShareRequest request) : ObservableObject
{
    public ShareRequest Request { get; } = request;
    public GameClip Clip => Request.Clip;
    [ObservableProperty] private ShareItemState _state;
    /// <summary>Its latest run; null until its turn.</summary>
    public ShareJob? Job { get; internal set; }
    public string? Link => State == ShareItemState.Done ? Job?.Link : null;
}

/// <summary>
/// Several clips shared one after another, each with its own link. Lives and reports on the UI thread, like
/// <see cref="ShareJob"/>. A clip that fails doesn't stop the others.
/// </summary>
public sealed partial class ShareBatch : ObservableObject
{
    /// <summary>So that a stray "select all" doesn't upload a whole library.</summary>
    public const int MaxClips = 50;

    public IReadOnlyList<ShareBatchItem> Items { get; }

    [ObservableProperty] private bool _isRunning;
    /// <summary>0..1 across the clips of this run.</summary>
    [ObservableProperty] private double _progress;
    /// <summary>The clip being worked on, and its place in this run.</summary>
    [ObservableProperty] private ShareBatchItem? _current;
    public int Position { get; private set; }
    public int RunCount { get; private set; }
    /// <summary>All links, or all videos, went to the clipboard at the end.</summary>
    public bool Copied { get; private set; }

    internal CancellationTokenSource Cancellation { get; private set; } = new();

    public ShareBatch(IEnumerable<ShareRequest> requests) => Items = requests.Select(r => new ShareBatchItem(r)).ToList();

    public int DoneCount => Items.Count(i => i.State == ShareItemState.Done);
    public bool HasUnfinished => Items.Any(i => i.State is ShareItemState.Failed or ShareItemState.Cancelled);
    public bool FilesOnly => Items[0].Request.Destination == ShareDestination.FileOnly;
    public IReadOnlyList<string> Links => Items.Where(i => !string.IsNullOrEmpty(i.Link)).Select(i => i.Link!).ToList();
    public IReadOnlyList<string> Files => Items.Where(i => i.State == ShareItemState.Done && i.Job?.OutputPath != null).Select(i => i.Job!.OutputPath!).ToList();

    /// <summary>One link per line and nothing else: chats only turn a few links into previews as it is.</summary>
    public bool CopyLinks() => Links.Count > 0 && ShareService.CopyText(string.Join(Environment.NewLine, Links));
    public Task<bool> CopyFilesAsync() => ShareService.CopyFilesAsync(Files);

    /// <summary>Works through everything that isn't done yet. <paramref name="run"/> never throws; it reports on the job.</summary>
    internal async Task RunAsync(Func<ShareBatchItem, Task> run, bool copyLinks)
    {
        Cancellation = new CancellationTokenSource();
        var token = Cancellation.Token;
        var todo = Items.Where(i => i.State != ShareItemState.Done).ToList();
        foreach (var item in todo) item.State = ShareItemState.Waiting;
        Copied = false;
        Position = 0;
        RunCount = todo.Count;
        Progress = 0;
        IsRunning = true;
        try
        {
            foreach (var item in todo)
            {
                if (token.IsCancellationRequested) break;
                Position++;
                item.State = ShareItemState.Running;
                Current = item;
                await run(item);
                item.State = item.Job?.Stage switch
                {
                    ShareStage.Done => ShareItemState.Done,
                    ShareStage.Cancelled => ShareItemState.Cancelled,
                    _ => ShareItemState.Failed
                };
                Progress = (double)Position / RunCount;
            }
            // After a cancel the clipboard is left alone: the user moved on to something else
            if (!token.IsCancellationRequested && DoneCount > 0)
                Copied = FilesOnly ? await CopyFilesAsync() : copyLinks && CopyLinks();
        }
        finally
        {
            foreach (var item in todo.Where(i => i.State is ShareItemState.Waiting or ShareItemState.Running)) item.State = ShareItemState.Cancelled;
            Current = null;
            IsRunning = false;
        }
    }

    /// <summary>Progress of the running clip, folded into the whole.</summary>
    internal void Report(ShareJob job)
    {
        if (!IsRunning || !ReferenceEquals(Current?.Job, job) || !job.IsRunning) return;
        Progress = (Position - 1 + Math.Clamp(job.Progress, 0, 1)) / RunCount;
        OnPropertyChanged(nameof(Current)); // its status text
    }
}
