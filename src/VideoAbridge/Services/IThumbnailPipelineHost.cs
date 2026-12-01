using System.Collections.ObjectModel;
using System.Windows.Media;
using VideoAbridge.Core.Editing;
using VideoAbridge.ViewModels;

namespace VideoAbridge.Services;

/// <summary>Hooks <see cref="ThumbnailPipeline"/> needs from <see cref="MainViewModel"/>.</summary>
internal interface IThumbnailPipelineHost
{
    Timeline? Timeline { get; }
    string? VideoPath { get; }
    bool IsPreviewMode { get; }
    bool HasSelectionPreview { get; set; }
    ImageSource? SelectionPreviewLeftImage { get; set; }
    ImageSource? SelectionPreviewRightImage { get; set; }
    DeletedRunId? SelectedDeletedRunId { get; }
    ObservableCollection<MarkerId> SelectedMarkerIds { get; }
    ObservableCollection<MarkerThumbViewModel> MarkerThumbs { get; }
    bool TryGetOrderedSelectedMarkerIds(out MarkerId left, out MarkerId right);
    void PauseIfPlaying();
    void SeekPlayhead(TimeSpan time);
}
