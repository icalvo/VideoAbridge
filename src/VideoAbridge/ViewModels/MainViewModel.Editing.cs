using CommunityToolkit.Mvvm.Input;
using VideoAbridge.Services;

namespace VideoAbridge.ViewModels;

internal sealed partial class MainViewModel
{
    [RelayCommand(CanExecute = nameof(CanAddMarkerAtPlayhead))]
    private void AddMarkerAtPlayhead() => _edits.AddMarkerAtPlayhead();

    private bool CanAddMarkerAtPlayhead() => _edits.GetAddMarkerBlockReason() is null;

    public string? AddMarkerToolTip => _edits.GetAddMarkerBlockReason();

    public void ToggleMarkerSelection(MarkerId markerId, bool extendSelection = false) =>
        _edits.ToggleMarkerSelection(markerId, extendSelection);

    [RelayCommand(CanExecute = nameof(CanMoveMarkerToPlayhead))]
    private void MoveMarkerToPlayhead() => _edits.MoveMarkerToPlayhead();

    private bool CanMoveMarkerToPlayhead() => _edits.GetMoveMarkerToPlayheadBlockReason() is null;

    public string? MoveMarkerToPlayheadToolTip => _edits.GetMoveMarkerToPlayheadBlockReason();

    [RelayCommand(CanExecute = nameof(CanDeleteMarker))]
    private void DeleteMarker() => _edits.DeleteMarker();

    private bool CanDeleteMarker() => _edits.GetDeleteMarkerBlockReason() is null;

    public string? DeleteMarkerToolTip => _edits.GetDeleteMarkerBlockReason();

    [RelayCommand(CanExecute = nameof(CanDropSection))]
    private void DropSection() => _edits.DropSection();

    private bool CanDropSection() => _edits.GetDropSectionBlockReason() is null;

    public string? DropSectionToolTip => _edits.GetDropSectionBlockReason();

    [RelayCommand(CanExecute = nameof(CanRestoreSection))]
    private void RestoreSection() => _edits.RestoreSection();

    private bool CanRestoreSection() => _edits.GetRestoreSectionBlockReason() is null;

    public string? RestoreSectionToolTip => _edits.GetRestoreSectionBlockReason();

    [RelayCommand(CanExecute = nameof(CanDropSectionFromStart))]
    private void DropSectionFromStart() => _edits.DropSectionFromStart();

    private bool CanDropSectionFromStart() => _edits.GetDropSectionFromStartBlockReason() is null;

    public string? DropSectionFromStartToolTip => _edits.GetDropSectionFromStartBlockReason();

    [RelayCommand(CanExecute = nameof(CanDropSectionToEnd))]
    private void DropSectionToEnd() => _edits.DropSectionToEnd();

    private bool CanDropSectionToEnd() => _edits.GetDropSectionToEndBlockReason() is null;

    public string? DropSectionToEndToolTip => _edits.GetDropSectionToEndBlockReason();

    [RelayCommand(CanExecute = nameof(CanRestoreSectionFromStart))]
    private void RestoreSectionFromStart() => _edits.RestoreSectionFromStart();

    private bool CanRestoreSectionFromStart() => _edits.GetRestoreSectionFromStartBlockReason() is null;

    public string? RestoreSectionFromStartToolTip => _edits.GetRestoreSectionFromStartBlockReason();

    [RelayCommand(CanExecute = nameof(CanRestoreSectionToEnd))]
    private void RestoreSectionToEnd() => _edits.RestoreSectionToEnd();

    private bool CanRestoreSectionToEnd() => _edits.GetRestoreSectionToEndBlockReason() is null;

    public string? RestoreSectionToEndToolTip => _edits.GetRestoreSectionToEndBlockReason();

    private bool TryGetOrderedSelectedMarkerIds(out MarkerId left, out MarkerId right) =>
        _edits.TryGetOrderedSelectedMarkerIds(out left, out right);

    [RelayCommand]
    private void SelectDeletedRun(DeletedRunId runId) => _edits.SelectDeletedRun(runId);

    void ITimelineEditActionsHost.ApplyTimelineEdit(Result<Timeline> result) => Apply(result);

    void ITimelineEditActionsHost.ClearMarkerSelection() => ClearMarkerSelection();

    void ITimelineEditActionsHost.SyncFocusFromPlayhead() => SyncFocusFromPlayhead();

    void ITimelineEditActionsHost.RefreshSelectionFromTimeline() => RefreshSelectionFromTimeline();

    void ITimelineEditActionsHost.SeekPlayheadToMarker(MarkerId markerId) =>
        _playheadNav.SeekPlayheadToMarker(markerId);
}
