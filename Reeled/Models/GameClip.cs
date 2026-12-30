using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Reeled.Models;

public partial class GameClip : ObservableObject
{
    [ObservableProperty]
    private string _filePath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string _fileName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string? _customTitle;

    public string DisplayName => !string.IsNullOrWhiteSpace(CustomTitle) ? CustomTitle : FileName;

    /// <summary>What screen readers say for the clip's card or row.</summary>
    public override string ToString() => DisplayName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FolderName))]
    private string _directoryPath = string.Empty;

    /// <summary>The containing folder (usually the game, for Shadowplay / OBS style libraries).</summary>
    public string FolderName => Path.GetFileName(DirectoryPath.TrimEnd('\\', '/'));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedDuration))]
    private TimeSpan _duration = TimeSpan.Zero;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedFileSize))]
    private long _fileSizeBytes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedDate))]
    [NotifyPropertyChangedFor(nameof(EffectiveDate))]
    private DateTime _createdDate = DateTime.MinValue;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedDate))]
    [NotifyPropertyChangedFor(nameof(EffectiveDate))]
    private DateTime _modifiedDate = DateTime.MinValue;

    public DateTime EffectiveDate => ModifiedDate != DateTime.MinValue ? ModifiedDate : CreatedDate;

    [ObservableProperty]
    private uint _videoWidth;

    [ObservableProperty]
    private uint _videoHeight;

    [ObservableProperty]
    private double _framerate;

    [ObservableProperty]
    private string _codec = string.Empty;

    [ObservableProperty]
    private BitmapImage? _thumbnail;

    [ObservableProperty]
    private string? _thumbnailCachePath;

    [ObservableProperty]
    private bool _isFavorite;

    [ObservableProperty]
    private bool _isActive;

    /// <summary>Part of the library's multi-selection (Ctrl/Shift+click).</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>Cut to the clipboard and waiting to be pasted: shown dimmed until then.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ContentOpacity))]
    private bool _isCut;

    public double ContentOpacity => IsCut ? 0.45 : 1.0;

    /// <summary>User tags (sorted as in the tag library).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTags))]
    [NotifyPropertyChangedFor(nameof(TagsPreview))]
    private IReadOnlyList<string> _tags = Array.Empty<string>();

    public bool HasTags => Tags.Count > 0;

    /// <summary>Up to two tags, then "+N", for the small pills on cards and rows.</summary>
    public IReadOnlyList<string> TagsPreview => Tags.Count <= 2 ? Tags : new[] { Tags[0], Tags[1], $"+{Tags.Count - 2}" };

    public ObservableCollection<ClipBookmark> Bookmarks { get; set; } = new();

    public static GameClip FromFileInfo(FileInfo fileInfo) => new()
    {
        FilePath = fileInfo.FullName,
        FileName = fileInfo.Name,
        DirectoryPath = fileInfo.DirectoryName ?? string.Empty,
        ModifiedDate = fileInfo.LastWriteTimeUtc,
        CreatedDate = fileInfo.CreationTimeUtc,
        FileSizeBytes = fileInfo.Length
    };

    public GameClip()
    {
        Bookmarks.CollectionChanged += (s, e) =>
        {
            OnPropertyChanged(nameof(BookmarkCount));
            OnPropertyChanged(nameof(HasBookmarks));
            OnPropertyChanged(nameof(ShowBookmarkBadge));
            OnPropertyChanged(nameof(FormattedBookmarkCount));
        };
    }

    public int BookmarkCount => Bookmarks.Count;
    public bool HasBookmarks => Bookmarks.Count > 0;
    public bool ShowBookmarkBadge
    {
        get
        {
            try
            {
                var storage = App.GetService<Services.ILocalStorageService>();
                bool enabled = storage?.CurrentSettings?.ShowMomentsBadges ?? true;
                return HasBookmarks && enabled;
            }
            catch
            {
                return HasBookmarks;
            }
        }
    }
    public string FormattedBookmarkCount
    {
        get
        {
            try
            {
                var loc = App.GetService<Services.ILocalizationService>();
                if (loc != null)
                {
                    return $"{Bookmarks.Count} {loc.FormatPlural("Plural_Moment", Bookmarks.Count)}";
                }
            }
            catch { }
            return $"{Bookmarks.Count} {(Bookmarks.Count == 1 ? "moment" : "moments")}";
        }
    }

    private string? _cachedFormattedDuration;
    private string? _cachedFormattedFileSize;

    partial void OnDurationChanged(TimeSpan value) => _cachedFormattedDuration = null;
    partial void OnFileSizeBytesChanged(long value) => _cachedFormattedFileSize = null;

    public void RefreshFormattedStrings()
    {
        _cachedFormattedFileSize = null;
        OnPropertyChanged(nameof(FormattedDate));
        OnPropertyChanged(nameof(FormattedBookmarkCount));
        OnPropertyChanged(nameof(ShowBookmarkBadge));
        OnPropertyChanged(nameof(FormattedFileSize));
        OnPropertyChanged(nameof(ShareTip));
    }

    public void NotifyMomentsBadgeChanged() => OnPropertyChanged(nameof(ShowBookmarkBadge));

    /// <summary>How many times this clip was shared (links and copies kept in the share history).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShared))]
    [NotifyPropertyChangedFor(nameof(ShareTip))]
    private int _shareCount;

    public bool IsShared => ShareCount > 0;

    /// <summary>Tooltip and screen reader name of the badge, which itself only shows the number.</summary>
    public string ShareTip => $"{App.GetService<Services.ILocalizationService>()["Nav_Shared"]}: {ShareCount}";

    public string FormattedDuration => _cachedFormattedDuration ??=
        Duration.Hours > 0
            ? Duration.ToString(@"hh\:mm\:ss")
            : Duration.ToString(@"mm\:ss");

    public string FormattedFileSize
    {
        get
        {
            if (_cachedFormattedFileSize != null) return _cachedFormattedFileSize;
            var loc = App.GetService<Services.ILocalizationService>();
            string bUnit = loc?["Unit_Byte"] ?? "B";
            string kbUnit = loc?["Unit_KB"] ?? "KB";
            string mbUnit = loc?["Unit_MB"] ?? "MB";
            string gbUnit = loc?["Unit_GB"] ?? "GB";
            var culture = loc?.CurrentCulture ?? System.Globalization.CultureInfo.InvariantCulture;

            string formatted;
            if (FileSizeBytes < 1024) formatted = string.Format(culture, "{0} {1}", FileSizeBytes, bUnit);
            else
            {
                double kb = FileSizeBytes / 1024.0;
                if (kb < 1024) formatted = string.Format(culture, "{0:F1} {1}", kb, kbUnit);
                else
                {
                    double mb = kb / 1024.0;
                    if (mb < 1024) formatted = string.Format(culture, "{0:F1} {1}", mb, mbUnit);
                    else formatted = string.Format(culture, "{0:F2} {1}", mb / 1024.0, gbUnit);
                }
            }
            return _cachedFormattedFileSize = formatted;
        }
    }

    public string FormattedDate => FormatDate(EffectiveDate);

    /// <summary>Today and yesterday by name, this week by weekday, older ones by date.</summary>
    internal static string FormatDate(DateTime dt)
    {
        if (dt == DateTime.MinValue) return string.Empty;

        var local = dt.ToLocalTime();
        var diff = DateTime.Now.Date - local.Date;

        try
        {
            var loc = App.GetService<Services.ILocalizationService>();
            if (loc != null)
            {
                var culture = loc.CurrentCulture;
                string todayStr = loc.GetString("Date_Today");
                string yesterdayStr = loc.GetString("Date_Yesterday");

                if (diff.TotalDays == 0)
                    return $"{todayStr} {local:HH:mm}";
                if (diff.TotalDays == 1)
                    return $"{yesterdayStr} {local:HH:mm}";
                if (diff.TotalDays < 7)
                    return local.ToString("ddd HH:mm", culture);

                return local.ToString(loc.DateTimeFormat, culture);
            }
        }
        catch { }

        if (diff.TotalDays == 0)
            return $"Today {local:HH:mm}";
        if (diff.TotalDays == 1)
            return $"Yesterday {local:HH:mm}";
        if (diff.TotalDays < 7)
            return $"{local:ddd HH:mm}";

        return local.ToString("yyyy-MM-dd HH:mm");
    }

    public string FormattedQuality
    {
        get
        {
            if (VideoWidth == 0 || VideoHeight == 0)
                return Path.GetExtension(FilePath).TrimStart('.').ToUpperInvariant();

            string res = VideoHeight switch
            {
                >= 2160 => "4K",
                >= 1440 => "1440p",
                >= 1080 => "1080p",
                >= 720 => "720p",
                _ => $"{VideoHeight}p"
            };

            if (Framerate >= 55)
            {
                return $"{res} {Math.Round(Framerate)}fps";
            }

            return res;
        }
    }

    public override bool Equals(object? obj) =>
        obj is GameClip other && string.Equals(FilePath, other.FilePath, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() =>
        string.IsNullOrEmpty(FilePath) ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(FilePath);
}
