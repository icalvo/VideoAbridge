using System.Collections.ObjectModel;
using System.Windows;
using VideoAbridge.Core.Editing;
using VideoAbridge.Core.Outcome;
using VideoAbridge.Core.Versions;
using VideoAbridge.ViewModels;
using NamePromptDialog = VideoAbridge.NamePromptDialog;

namespace VideoAbridge.Services;

/// <summary>Abridged version set + tab strip sync (create / rename / reorder / select / delete).</summary>
internal sealed class VersionWorkspace(IVersionWorkspaceHost host)
{
    private readonly IVersionWorkspaceHost _host = host;
    private AbridgedVersionSet? _set;
    private bool _committingRename;

    public ObservableCollection<VersionTabViewModel> Tabs { get; } = [];

    public AbridgedVersionSet? Set => _set;

    public bool HasSet => _set is not null;

    public void Clear()
    {
        _set = null;
        SyncTabs();
    }

    public void ReplaceSet(AbridgedVersionSet set, bool clearHistory = true)
    {
        ArgumentNullException.ThrowIfNull(set);
        _set = set;
        _host.SetActiveTimeline(set.ActiveTimeline);
        SyncTabs();
        _host.OnVersionSetApplied(clearHistory);
        _host.NotifyVersionChromeChanged();
    }

    /// <summary>Install a restored/default set during open without edit-side-effect fan-out.</summary>
    public void LoadSet(AbridgedVersionSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        _set = set;
        _host.SetActiveTimeline(set.ActiveTimeline);
        SyncTabs();
        _host.NotifyVersionChromeChanged();
    }

    public void ApplyResult(Result<AbridgedVersionSet> result) =>
        result.Match(
            set => ReplaceSet(set),
            error => _host.ReportError(error.Message));

    public bool TryReplaceActiveTimeline(Timeline timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        if (_set is null)
        {
            _host.SetActiveTimeline(timeline);
            return true;
        }

        var ok = false;
        _set.ReplaceActiveTimeline(timeline).Match(
            next =>
            {
                _set = next;
                _host.SetActiveTimeline(timeline);
                ok = true;
            },
            error => _host.ReportError(error.Message));
        return ok;
    }

    public void CreateFromScenes()
    {
        if (_set is null)
            return;

        if (!TryPromptName("New Version", "Name for the new version:", suggested: "", out var name))
            return;

        ApplyResult(_set.CreateVersionFromScenes(name));
    }

    public void DuplicateActive()
    {
        if (_set is null)
            return;

        var suggested = SuggestCopyName(_set.Active.Name);
        if (!TryPromptName("Duplicate Version", "Name for the duplicated version:", suggested, out var name))
            return;

        ApplyResult(_set.DuplicateActive(name));
    }

    public void BeginRenameActive()
    {
        if (_set is null || GetManageBlockReason() is not null)
            return;

        BeginInlineRename(_set.ActiveVersionId);
    }

    public void BeginInlineRename(VersionId versionId)
    {
        if (GetManageBlockReason() is not null)
            return;

        foreach (var tab in Tabs)
        {
            if (tab.Id == versionId)
                tab.BeginEdit();
            else if (tab.IsEditing)
                tab.CancelEdit();
        }
    }

    /// <summary>Returns true when editing ended (committed or cancelled).</summary>
    public bool CommitRename(VersionTabViewModel tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (_committingRename || !tab.IsEditing || _set is null)
            return !tab.IsEditing;

        var trimmed = tab.EditName.Trim();
        if (trimmed.Length == 0
            || string.Equals(trimmed, tab.Name, StringComparison.Ordinal))
        {
            tab.CancelEdit();
            return true;
        }

        _committingRename = true;
        try
        {
            var committed = false;
            _set.Rename(tab.Id, trimmed).Match(
                next =>
                {
                    _set = next;
                    tab.CancelEdit();
                    SyncTabs();
                    _host.PersistMarkerCache(force: true);
                    _host.RefreshStatusBar();
                    committed = true;
                },
                error =>
                {
                    tab.EditName = tab.Name;
                    _host.ReportError(error.Message);
                });
            return committed;
        }
        finally
        {
            _committingRename = false;
        }
    }

    public void Reorder(VersionId versionId, int newIndex)
    {
        if (_set is null || GetManageBlockReason() is not null)
            return;

        _set.Reorder(versionId, newIndex).Match(
            next =>
            {
                _set = next;
                SyncTabs();
                _host.PersistMarkerCache(force: true);
            },
            error => _host.ReportError(error.Message));
    }

    public void Select(VersionId versionId)
    {
        if (_set is null || versionId == _set.ActiveVersionId)
            return;

        foreach (var tab in Tabs.Where(t => t.IsEditing))
            tab.CancelEdit();

        _host.PersistMarkerCache(force: true);
        ApplyResult(_set.SetActive(versionId));
    }

    public void SelectNext() => Cycle(1);

    public void SelectPrevious() => Cycle(-1);

    public void Delete(VersionId versionId)
    {
        if (_set is null)
            return;

        var version = _set.Versions.FirstOrDefault(v => v.Id == versionId);
        if (version is null)
            return;

        var confirm = MessageBox.Show(
            $"Delete version \"{version.Name}\"?",
            "Delete Version",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        ApplyResult(_set.Remove(versionId));
    }

    public void DeleteActive()
    {
        if (_set is null)
            return;

        Delete(_set.ActiveVersionId);
    }

    public bool CanManage() => GetManageBlockReason() is null;

    public bool CanSelect() => _host.HasVideoLoaded && !_host.IsDetectingScenes;

    public bool CanCycle() => CanSelect() && Tabs.Count > 1;

    public bool CanDelete() => GetDeleteBlockReason() is null;

    public string? ManageToolTip => GetManageBlockReason();

    public string DeleteToolTip => GetDeleteBlockReason() ?? "Delete version";

    public void SyncTabs()
    {
        if (_set is null)
        {
            Tabs.Clear();
            _host.NotifyVersionChromeChanged();
            return;
        }

        var versions = _set.Versions;
        var activeId = _set.ActiveVersionId;

        for (var i = Tabs.Count - 1; i >= 0; i--)
        {
            if (versions.All(v => v.Id != Tabs[i].Id))
                Tabs.RemoveAt(i);
        }

        for (var i = 0; i < versions.Count; i++)
        {
            var version = versions[i];
            var isActive = version.Id == activeId;
            var existingIndex = -1;
            for (var j = 0; j < Tabs.Count; j++)
            {
                if (Tabs[j].Id == version.Id)
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex < 0)
            {
                Tabs.Insert(i, new VersionTabViewModel(version.Id, version.Name, isActive));
                continue;
            }

            var tab = Tabs[existingIndex];
            if (!tab.IsEditing)
                tab.Name = version.Name;
            tab.IsActive = isActive;
            if (existingIndex != i)
                Tabs.Move(existingIndex, i);
        }

        _host.NotifyVersionChromeChanged();
    }

    public void UpdateSceneDetectPosition(TimeSpan position)
    {
        if (_set is null)
            return;
        if (position > _set.SceneDetectPosition)
            _set = _set.WithSceneDetectPosition(position);
    }

    public void SetSceneDetectPosition(TimeSpan position)
    {
        if (_set is null)
            return;
        _set = _set.WithSceneDetectPosition(position);
    }

    public bool TryAddSharedSceneMarker(TimeSpan time, MarkerId id)
    {
        if (_set is null)
            return false;

        var applied = false;
        _set.AddSharedSceneMarker(time, id).Match(
            next =>
            {
                _set = next;
                _host.SetActiveTimeline(_set.ActiveTimeline);
                applied = true;
            },
            _ => { });
        return applied;
    }

    private void Cycle(int delta)
    {
        if (_set is null || Tabs.Count < 2)
            return;

        var index = -1;
        for (var i = 0; i < Tabs.Count; i++)
        {
            if (Tabs[i].Id == _set.ActiveVersionId)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
            return;

        var count = Tabs.Count;
        var next = ((index + delta) % count + count) % count;
        Select(Tabs[next].Id);
    }

    private string? GetManageBlockReason()
    {
        if (!_host.HasVideoLoaded)
            return "Open a video to begin.";
        if (_host.IsDetectingScenes)
            return "Wait for scene detection to finish.";
        return null;
    }

    private string? GetDeleteBlockReason()
    {
        if (!_host.HasVideoLoaded)
            return "Open a video to begin.";
        if (_host.IsDetectingScenes)
            return "Wait for scene detection to finish.";
        if (_set is not { Versions.Count: > 1 })
            return "At least one version is required.";
        return null;
    }

    private static bool TryPromptName(string title, string prompt, string suggested, out string name)
    {
        name = "";
        var dialog = new NamePromptDialog(title, prompt, suggested)
        {
            Owner = Application.Current?.MainWindow
        };
        if (dialog.ShowDialog() != true)
            return false;

        name = dialog.ResultName;
        return true;
    }

    private string SuggestCopyName(string baseName)
    {
        if (_set is null)
            return baseName + " Copy";

        var candidate = baseName + " Copy";
        var suffix = 2;
        while (_set.Versions.Any(v =>
                   string.Equals(v.Name, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            candidate = $"{baseName} Copy {suffix}";
            suffix++;
        }

        return candidate;
    }
}
