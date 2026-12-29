using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Reeled.ViewModels;

/// <summary>A project on the projects page.</summary>
public sealed partial class ProjectCard : ObservableObject
{
    internal string Path { get; init; } = string.Empty;
    /// <summary>Unsaved work left behind by a crash; <see cref="Path"/> is the draft then.</summary>
    internal bool IsDraft { get; init; }
    internal string? ThumbnailSource { get; set; }

    [ObservableProperty] private string _name = string.Empty;

    /// <summary>Length and last edit.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetail))]
    private string _detail = string.Empty;

    /// <summary>Something is wrong with the project or its clips; empty when all is well.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarning))]
    private string _warning = string.Empty;

    /// <summary>The project file itself is gone.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ContentOpacity))]
    private bool _isMissing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumbnail))]
    private BitmapImage? _thumbnail;

    [ObservableProperty] private string _locateLabel = string.Empty;
    [ObservableProperty] private string _removeLabel = string.Empty;

    public bool HasDetail => Detail.Length > 0;
    public bool HasWarning => Warning.Length > 0;
    public bool HasThumbnail => Thumbnail != null;
    public double ContentOpacity => IsMissing ? .5 : 1;

    /// <summary>What a screen reader says for the card.</summary>
    public override string ToString() =>
        string.Join(", ", new[] { Name, Detail, Warning }.Where(part => part.Length > 0));
}
