using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using SpanWall.Models;

namespace SpanWall.Models;

public sealed class FolderChipItem
{
    public required string FolderPath { get; init; }
    public string FolderName => Path.GetFileName(FolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } name
        ? name
        : FolderPath;
    public int ImageCount { get; init; }
}

public sealed class WallpaperTileItem : INotifyPropertyChanged
{
    private BitmapImage? _thumbnail;
    private bool _isFavorite;
    private bool _isActive;
    private bool _isSelectedForPreview;
    private string _activeBadgeText = "ACTIVE";
    private string _previewBadgeText = string.Empty;

    public required WallpaperItem Source { get; init; }
    public string FilePath => Source.FilePath;
    public string FileName => Source.FileName;
    public string ResolutionLabel => Source.ResolutionLabel;
    public string AspectLabel => Source.AspectLabel;
    public bool IsVideo => Source.IsVideo;
    public DateTime LastWriteUtc => Source.LastWriteUtc;

    public BitmapImage? Thumbnail
    {
        get => _thumbnail;
        set { _thumbnail = value; OnPropertyChanged(); }
    }

    public bool IsFavorite
    {
        get => _isFavorite;
        set { _isFavorite = value; Source.IsFavorite = value; OnPropertyChanged(); }
    }

    public bool IsActive
    {
        get => _isActive;
        set { _isActive = value; OnPropertyChanged(); }
    }

    public bool IsSelectedForPreview
    {
        get => _isSelectedForPreview;
        set { _isSelectedForPreview = value; OnPropertyChanged(); }
    }

    public string ActiveBadgeText
    {
        get => _activeBadgeText;
        set
        {
            if (_activeBadgeText != value)
            {
                _activeBadgeText = value;
                OnPropertyChanged();
            }
        }
    }

    public string PreviewBadgeText
    {
        get => _previewBadgeText;
        set
        {
            if (_previewBadgeText != value)
            {
                _previewBadgeText = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasPreviewBadge));
            }
        }
    }

    public bool HasPreviewBadge => !string.IsNullOrEmpty(_previewBadgeText);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class MonitorCalibrationItem : INotifyPropertyChanged
{
    private double _verticalOffsetMm;

    public required MonitorInfo Monitor { get; init; }
    public string DevicePath => Monitor.DevicePath;
    public string Title => $"Display {Monitor.Index + 1} · {Monitor.FriendlyName}";
    public string Specs => $"{Monitor.ResolutionLabel} · {Monitor.PhysicalSizeLabel}" + (Monitor.HasRealPhysicalSize ? " (EDID)" : " (Est)");
    public bool IsPrimary => Monitor.IsPrimary;

    public double VerticalOffsetMm
    {
        get => _verticalOffsetMm;
        set
        {
            if (Math.Abs(_verticalOffsetMm - value) > 0.05)
            {
                _verticalOffsetMm = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(OffsetLabel));
            }
        }
    }

    public string OffsetLabel => $"{VerticalOffsetMm:+0;-0;0} mm";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
