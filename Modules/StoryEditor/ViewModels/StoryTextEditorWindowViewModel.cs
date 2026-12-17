using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using RenPyVisualScriptMVVM.Core.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;
using RenPyVisualScriptMVVM.Infrastructure.StoryStorage.Interfaces;
using RenPyVisualScriptMVVM.Modules.Shell.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.Shell.ViewModels;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Models;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.StoryEditor.ViewModels;

public sealed partial class StoryTextEditorWindowViewModel : BaseViewModel
{
    private readonly IProjectContext _ctx;
    private readonly IStoryStorageService _storyStorage;
    private readonly IApplicationDialogService _dialogs;
    private readonly List<StoryTextLabelItem> _allLabels = new();
    private readonly List<FragmentTextRange> _fragmentRanges = new();
    private readonly List<ProtectedTextRange> _protectedRanges = new();
    private readonly HashSet<Guid> _deletedFragmentIds = new();

    private StoryTextLabelItem? _selectedLabel;
    private string _fullPlainText = string.Empty;
    private string _lastFullPlainText = string.Empty;
    private bool _isLoadingDocument;
    private string _statusText = "Ready";
    private StoryTextFragmentItem? _activeFragment;
    private int _activeSegmentIndex;
    private int _activeSegmentTextOffset;
    private int? _pendingCaretOffset;
    private string _activeSpeakerCode = "Narrator";
    private readonly StoryRoute _allLabelsRoute = new() { Name = "All labels" };
    private StoryRoute? _selectedRoute;
    private int _fragmentLoadVersion;
    private int _labelLoadVersion;
    private string? _initializedProject;
    private Task? _initialization;
    internal StoryPreviewProfile PreviewProfile { get; private set; } = new();
    public IReadOnlyList<string> ProjectFonts => PreviewProfile.FontChoices;
    public Func<string, Task<string>>? ImportProjectFont { get; set; }

    public async Task<string?> AddProjectFontAsync(string sourcePath)
    {
        if (ImportProjectFont is null)
            return null;
        var font = await ImportProjectFont(sourcePath);
        PreviewProfile.IncludeFont(font);
        OnPropertyChanged(nameof(ProjectFonts));
        return font;
    }
    public IReadOnlyList<string> ProjectStyles => PreviewProfile.Styles;
    public IReadOnlyList<StorySceneCue> SceneCues => PreviewProfile.Cues;
    private IReadOnlyList<RenPyVisualScriptMVVM.Modules.Editors.Models.StructureLinkItem> _previewLinks = [];

    public IReadOnlyList<string> PreviewChoices()
    {
        var choices = _previewLinks.Where(link => link.Kind == "menu" && link.Source == SelectedLabel?.Name
            && link.FileName == SelectedLabel.FilePath).GroupBy(link => link.GroupLine).OrderBy(group => group.Key).ToArray();
        var group = choices.FirstOrDefault(menu => menu.Key >= ActiveSourceLine) ?? choices.LastOrDefault();
        return group?.Select(link => link.Description).Distinct().ToArray() ?? [];
    }

    public ObservableCollection<StoryRoute> Routes { get; } = new();
    public ObservableCollection<StoryTextLabelItem> Labels { get; } = new();
    public ObservableCollection<StoryTextFragmentItem> Fragments { get; } = new();
    public ObservableCollection<string> SpeakerCodes { get; } = new();

    public string? ProjectPath => _ctx.ProjectPath;

    public event Action<IReadOnlyCollection<string>>? SourceFilesChanged;
    public Func<string, bool>? HasModifiedCodeBuffer { get; set; }

    public StoryTextLabelItem? SelectedLabel
    {
        get => _selectedLabel;
        set => SelectLabel(value);
    }

    public StoryRoute? SelectedRoute
    {
        get => _selectedRoute;
        set => SelectRoute(value);
    }

    internal bool HasUnsavedSceneChanges => IsDocumentModified || HasPendingSourceDraft;

    internal void SelectLabel(StoryTextLabelItem? label, bool discard = false)
    {
        if (label == SelectedLabel || !CanChangeScene(discard))
            return;

        if (label is not null && (label = FindReplacementLabel(label)) is null)
            return;

        if (SetProperty(ref _selectedLabel, label, nameof(SelectedLabel)))
            _ = LoadFragmentsAsync();
    }

    internal void SelectRoute(StoryRoute? route, bool discard = false)
    {
        if (route == SelectedRoute || !CanChangeScene(discard))
            return;

        if (route is not null && (route = FindReplacementRoute(route)) is null)
            return;

        if (SetProperty(ref _selectedRoute, route, nameof(SelectedRoute)))
            ApplySelectedRoute(SelectedLabel, reloadScene: discard);
    }

    private bool CanChangeScene(bool discard)
    {
        if (!IsSavingScene && (!HasUnsavedSceneChanges || discard))
            return true;

        StatusText = IsSavingScene ? "Saving the current scene..." : "Save the current scene before opening another one.";
        return false;
    }

    public string FullPlainText
    {
        get => _fullPlainText;
        set
        {
            if (string.Equals(_fullPlainText, value, StringComparison.Ordinal))
                return;

            if (!_isLoadingDocument)
            {
                var edit = GetEditSpan(_lastFullPlainText, value);
                ApplyVisualEdit(edit.OldStart, edit.OldEnd - edit.OldStart, value[edit.OldStart..edit.NewEnd]);
                return;
            }

            SetProperty(ref _fullPlainText, value);
            _lastFullPlainText = value;
            OnPropertyChanged(nameof(IsDocumentModified));
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string ActiveSpeakerCode
    {
        get => _activeSpeakerCode;
        set
        {
            if (IsSavingScene)
                return;
            var normalized = NormalizeSpeakerCode(value);
            if (string.Equals(_activeSpeakerCode, normalized, StringComparison.Ordinal))
                return;

            SetProperty(ref _activeSpeakerCode, normalized);

            if (_activeFragment is null)
                return;

            var activeSegmentTextOffset = _activeSegmentTextOffset;
            CaptureEditedFragmentTexts();
            RememberRichEdit();
            SetFragmentSegmentSpeaker(_activeFragment, _activeSegmentIndex, normalized == "Narrator" ? string.Empty : normalized);
            BuildDocument();
            _pendingCaretOffset = FindSegmentOffset(_activeFragment.Id, _activeSegmentIndex, activeSegmentTextOffset);
            OnPropertyChanged(nameof(FullPlainText));
            OnPropertyChanged(nameof(IsDocumentModified));
        }
    }

    public bool IsDocumentModified => _deletedFragmentIds.Count > 0 ||
        _fragmentRanges.Any(range => range.SegmentIndex > 0 ||
            (range.Rich?.ToRenPy() ?? range.FallbackMarkup) != range.OriginalMarkup) ||
        Fragments.Any(fragment => fragment.SegmentSpeakerCodes.Count != 1 ||
            fragment.SegmentSpeakerCodes.Any(code => code != fragment.OriginalSpeakerCode));

    public IAsyncRelayCommand RefreshCmd { get; }
    public IAsyncRelayCommand SaveAllCmd { get; }

    public StoryTextEditorWindowViewModel(
        IProjectContext ctx,
        IStoryStorageService storyStorage,
        IApplicationDialogService dialogs)
    {
        _ctx = ctx;
        _storyStorage = storyStorage;
        _dialogs = dialogs;

        RefreshCmd = new AsyncRelayCommand(() =>
        {
            if (!IsDocumentModified && !HasPendingSourceDraft && !IsSavingScene)
                return LoadLabelsAsync();
            StatusText = "Save the current scene before refreshing.";
            return Task.CompletedTask;
        });
        SaveAllCmd = new AsyncRelayCommand(SaveAllAsync);
    }

    public Task InitializeAsync()
    {
        if (_initialization is { IsCompleted: false })
            return _initialization;
        if (_initializedProject == ProjectPath || HasUnsavedSceneChanges || IsSavingScene)
            return Task.CompletedTask;
        return _initialization = LoadLabelsAsync();
    }

    internal async Task<bool> NavigateToLabelAsync(string name, string fullPath)
    {
        if (!CanChangeScene(discard: false))
            return false;
        var navigation = LoadLabelsAsync(target: (name, fullPath));
        _initialization = navigation;
        return await navigation;
    }

    private StoryTextLabelItem? FindScene(string root, string name, string fullPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var matches = _allLabels.Where(label => label.Name == name &&
            string.Equals(Path.GetFullPath(Path.Combine(root, label.FilePath)), fullPath, comparison))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public Task RefreshAfterGraphSavedAsync()
    {
        return IsDocumentModified || HasPendingSourceDraft || IsSavingScene ? Task.CompletedTask : LoadLabelsAsync();
    }

    public void SetActiveTextOffset(int offset)
    {
        var range = FindEditableRangeAtOffset(offset);
        var fragment = range is null
            ? null
            : Fragments.FirstOrDefault(x => x.Id == range.FragmentId);

        _activeSegmentTextOffset = range is null
            ? 0
            : Math.Clamp(offset - range.Start, 0, range.Length);

        SetActiveFragment(fragment, range?.SegmentIndex ?? 0);
        UpdateActiveRichRange(range);
    }

    public int? ConsumePendingCaretOffset()
    {
        var caretOffset = _pendingCaretOffset;
        _pendingCaretOffset = null;
        return caretOffset;
    }

    public int InsertDialogueBreakAtOffset(int offset)
    {
        var range = FindEditableRangeAtOffset(offset);
        if (IsSavingScene || range is null)
            return -1;

        var fragment = Fragments.FirstOrDefault(x => x.Id == range.FragmentId);
        if (fragment is null)
            return -1;

        CaptureEditedFragmentTexts();
        if (range.Rich is not { } rich || rich.HasOpaqueScope(0, rich.Text.Length))
            return -1;
        RememberRichEdit();
        var localOffset = Math.Clamp(offset - range.Start, 0, rich.Text.Length);
        var segments = fragment.EditedSegments.ToList();
        segments[range.SegmentIndex] = rich.Slice(0, localOffset).ToRenPy();
        segments.Insert(range.SegmentIndex + 1, rich.Slice(localOffset, rich.Text.Length - localOffset).ToRenPy());
        fragment.EditedSegments = segments;
        var inheritedSpeaker = GetFragmentSegmentSpeaker(fragment, range.SegmentIndex);
        fragment.SegmentSpeakerCodes.Insert(Math.Min(range.SegmentIndex + 1, fragment.SegmentSpeakerCodes.Count), inheritedSpeaker);

        BuildDocument();
        SetActiveFragment(fragment, range.SegmentIndex + 1);

        var nextSegment = _fragmentRanges
            .Where(x => x.FragmentId == fragment.Id && x.SegmentIndex > range.SegmentIndex)
            .OrderBy(x => x.SegmentIndex)
            .FirstOrDefault();

        OnPropertyChanged(nameof(IsDocumentModified));
        return nextSegment?.Start ?? -1;
    }

    public bool DeleteDialogueBreakAtOffset(int offset, bool deleteForward, out int caretOffset)
    {
        caretOffset = -1;
        if (IsSavingScene)
            return false;

        var range = FindRangeForDialogueBreakDeletion(offset, deleteForward);
        range ??= FindEditableRangeAtOffset(offset);
        if (range is null)
            range = FindDialogueBreakRangeAtOffset(offset, deleteForward);

        if (range is null)
            return false;

        var fragment = Fragments.FirstOrDefault(x => x.Id == range.FragmentId);
        if (fragment is null)
            return false;

        var isInProtectedBreak = IsInProtectedDialogueBreak(offset, range);
        var isAtSegmentStart = offset == range.Start || isInProtectedBreak;
        var isAtSegmentEnd = offset == range.Start + range.Length || isInProtectedBreak;
        if (TryDeleteEmptyFragment(fragment, range, isAtSegmentStart, isAtSegmentEnd, deleteForward, out caretOffset))
            return true;

        if ((!deleteForward && (!isAtSegmentStart || range.SegmentIndex == 0))
            || (deleteForward && !isAtSegmentEnd))
        {
            return false;
        }

        CaptureEditedFragmentTexts();
        var lines = fragment.EditedSegments.ToList();

        if (!deleteForward)
        {
            if (range.SegmentIndex >= lines.Count)
                return false;

            var previousIndex = range.SegmentIndex - 1;
            if (!TryMergeSegments(fragment.Id, previousIndex, range.SegmentIndex, out var merged, out var caretInMergedSegment))
                return false;
            RememberRichEdit();
            lines[previousIndex] = merged;
            lines.RemoveAt(range.SegmentIndex);
            fragment.EditedSegments = lines;
            RemoveFragmentSegmentSpeaker(fragment, range.SegmentIndex);

            BuildDocument();
            SetActiveFragment(fragment, previousIndex);
            caretOffset = FindSegmentOffset(fragment.Id, previousIndex, caretInMergedSegment);
        }
        else
        {
            var nextIndex = range.SegmentIndex + 1;
            if (nextIndex >= lines.Count)
                return false;

            if (!TryMergeSegments(fragment.Id, range.SegmentIndex, nextIndex, out var merged, out var caretInMergedSegment))
                return false;
            RememberRichEdit();
            lines[range.SegmentIndex] = merged;
            lines.RemoveAt(nextIndex);
            fragment.EditedSegments = lines;
            RemoveFragmentSegmentSpeaker(fragment, nextIndex);

            BuildDocument();
            SetActiveFragment(fragment, range.SegmentIndex);
            caretOffset = FindSegmentOffset(fragment.Id, range.SegmentIndex, caretInMergedSegment);
        }

        OnPropertyChanged(nameof(IsDocumentModified));
        return caretOffset >= 0;
    }

    private bool TryDeleteEmptyFragment(
        StoryTextFragmentItem fragment,
        FragmentTextRange range,
        bool isAtSegmentStart,
        bool isAtSegmentEnd,
        bool deleteForward,
        out int caretOffset)
    {
        caretOffset = -1;

        var fragmentRanges = _fragmentRanges
            .Where(x => x.FragmentId == fragment.Id)
            .ToList();
        var currentText = TryReadRangeText(fragment.Id, out var rangeText)
            ? rangeText
            : string.Join(Environment.NewLine, fragment.EditedSegments);

        if (fragmentRanges.Count != 1
            || range.SegmentIndex != 0
            || !string.IsNullOrWhiteSpace(currentText)
            || (!deleteForward && !isAtSegmentStart)
            || (deleteForward && !isAtSegmentEnd))
        {
            return false;
        }

        CaptureEditedFragmentTexts();

        var removedRangeStart = range.Start;
        var removedIndex = Fragments.IndexOf(fragment);
        if (removedIndex < 0)
            return false;

        RememberRichEdit();
        _deletedFragmentIds.Add(fragment.Id);
        Fragments.RemoveAt(removedIndex);

        BuildDocument();
        var activeRange = _fragmentRanges
            .Where(x => x.Start >= removedRangeStart)
            .OrderBy(x => x.Start)
            .FirstOrDefault()
            ?? _fragmentRanges
                .OrderByDescending(x => x.Start)
                .FirstOrDefault();

        var activeFragment = activeRange is null
            ? null
            : Fragments.FirstOrDefault(x => x.Id == activeRange.FragmentId);
        SetActiveFragment(activeFragment, activeRange?.SegmentIndex ?? 0);

        caretOffset = activeRange?.Start ?? 0;
        OnPropertyChanged(nameof(IsDocumentModified));
        return true;
    }

    public bool IsEditableTextRange(int start, int length)
    {
        if (start < 0 || length <= 0 || start + length > FullPlainText.Length)
            return false;

        var end = start + length;
        if (_protectedRanges.Any(range => start < range.Start + range.Length && end > range.Start))
            return false;

        return _fragmentRanges.Any(range => start >= range.Start && end <= range.Start + range.Length);
    }

    public void ResetForProjectChange()
    {
        _initializedProject = null;
        _initialization = null;
        _labelLoadVersion++;
        _fragmentLoadVersion++;
        ClearRichHistory();
        _activeFragment = null;
        HasPendingSourceDraft = false;
        _fragmentRanges.Clear();
        _protectedRanges.Clear();
        _deletedFragmentIds.Clear();
        Fragments.Clear();
        _allLabels.Clear();
        _previewLinks = [];
        PreviewProfile = new();
        OnPropertyChanged(nameof(ProjectFonts));
        OnPropertyChanged(nameof(ProjectStyles));
        OnPropertyChanged(nameof(SceneCues));
        Labels.Clear();
        Routes.Clear();
        _selectedRoute = null;
        _selectedLabel = null;
        OnPropertyChanged(nameof(ProjectPath));
        OnPropertyChanged(nameof(SelectedRoute));
        OnPropertyChanged(nameof(SelectedLabel));
        SetDocumentText("");
    }

    private async Task<bool> LoadLabelsAsync(bool rebuildIndex = true, (string Name, string Path)? target = null)
    {
        var root = _ctx.ProjectPath;
        var version = ++_labelLoadVersion;
        if (string.IsNullOrWhiteSpace(root))
            return false;

        try
        {
            StatusText = rebuildIndex ? "Updating index..." : "Loading labels...";
            var projectName = _ctx.ProjectName;
            // Parsing and SQLite can run synchronously even through the async storage API.
            var (structure, labels) = await Task.Run(async () =>
            {
                if (rebuildIndex)
                    await _storyStorage.RebuildProjectIndexAsync(root, projectName);
                return (await _storyStorage.ReadProjectStructureAsync(root),
                    await _storyStorage.ReadStoryTextLabelsAsync(root));
            });
            if (version != _labelLoadVersion || root != _ctx.ProjectPath)
                return false;

            if (rebuildIndex && (HasUnsavedSceneChanges || IsSavingScene))
            {
                StatusText = "Save the current scene before refreshing labels.";
                return false;
            }

            LoadSpeakerCodes(structure);
            _allLabels.Clear();
            _allLabels.AddRange(labels);

            var preferred = target is { } scene ? FindScene(root, scene.Name, scene.Path) : SelectedLabel;
            LoadRoutes();
            if (target != null && preferred != null && !BuildLabelsForSelectedRoute().Contains(preferred))
            {
                _selectedRoute = _allLabelsRoute;
                OnPropertyChanged(nameof(SelectedRoute));
            }
            ApplySelectedRoute(preferred ?? SelectedLabel, reloadScene: true);
            _initializedProject = root;
            if (target is { } missing && preferred == null)
            {
                StatusText = $"Scene unavailable: {missing.Name}";
                return false;
            }

            StatusText = $"Routes: {Routes.Count}, labels: {Labels.Count}";
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Story text labels load error: {ex}");
            StatusText = "Load failed";
            await _dialogs.ShowErrorAsync("Story text editor", "Не удалось загрузить текст сюжета.", ex);
            return false;
        }
    }

    private void LoadSpeakerCodes(ProjectStructureSnapshot structure)
    {
        SpeakerCodes.Clear();
        SpeakerCodes.Add("Narrator");

        _previewLinks = structure.Links;
        foreach (var characterName in structure.Characters
                     .Select(x => x.Name)
                     .Where(x => !string.IsNullOrWhiteSpace(x))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            AddSpeakerCode(characterName);
        }
    }

    private void AddSpeakerCode(string? speakerCode)
    {
        var normalized = NormalizeSpeakerCode(speakerCode);
        if (SpeakerCodes.Any(x => string.Equals(x, normalized, StringComparison.OrdinalIgnoreCase)))
            return;

        SpeakerCodes.Add(normalized);
    }

    private async Task LoadFragmentsAsync()
    {
        var version = ++_fragmentLoadVersion;
        ClearRichHistory();
        _activeFragment = null;
        Fragments.Clear();
        _fragmentRanges.Clear();
        _protectedRanges.Clear();
        _deletedFragmentIds.Clear();
        SetDocumentText(string.Empty);

        if (string.IsNullOrWhiteSpace(_ctx.ProjectPath) || SelectedLabel is null)
            return;

        try
        {
            var root = _ctx.ProjectPath;
            var label = SelectedLabel;
            var profileTask = Task.Run(() => StoryPreviewProfile.Load(root, label));
            var fragments = await Task.Run(() => _storyStorage.ReadStoryTextFragmentsAsync(root, label.Id));
            var profile = await profileTask;
            if (version != _fragmentLoadVersion || root != _ctx.ProjectPath || label != SelectedLabel)
                return;
            PreviewProfile = profile;
            OnPropertyChanged(nameof(ProjectFonts));
            OnPropertyChanged(nameof(ProjectStyles));
            OnPropertyChanged(nameof(SceneCues));
            foreach (var fragment in fragments)
            {
                Fragments.Add(fragment);
                AddSpeakerCode(fragment.SpeakerCode);
            }

            BuildDocument();
            if (_fragmentRanges.FirstOrDefault() is { } first)
                SetActiveTextOffset(first.Start);
            StatusText = $"{SelectedLabel.Name}: {Fragments.Count} lines";
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Story text fragments load error: {ex}");
            StatusText = "Load failed";
            await _dialogs.ShowErrorAsync("Story text editor", "Не удалось загрузить реплики label.", ex);
        }
    }

    private void LoadRoutes()
    {
        var previous = SelectedRoute;
        Routes.Clear();
        _allLabelsRoute.NodeTitles = _allLabels.Select(label => label.Name).ToList();
        if (_allLabels.Count > 0)
            Routes.Add(_allLabelsRoute);

        var viewState = GraphViewStateStore.Load(_ctx.ProjectPath);
        foreach (var route in viewState.Routes.Where(route => route.NodeTitles.Count > 0))
            Routes.Add(route);

        _selectedRoute = FindReplacementRoute(previous) ?? Routes.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedRoute));
    }

    private StoryRoute? FindReplacementRoute(StoryRoute? route)
    {
        if (route is null || Routes.Contains(route))
            return route;

        return Routes.FirstOrDefault(candidate => candidate != _allLabelsRoute &&
            string.Equals(candidate.Name, route.Name, StringComparison.OrdinalIgnoreCase));
    }

    private void ApplySelectedRoute(StoryTextLabelItem? preferredLabel, bool reloadScene)
    {
        Labels.Clear();
        foreach (var label in BuildLabelsForSelectedRoute())
            Labels.Add(label);

        var previous = SelectedLabel;
        _selectedLabel = FindReplacementLabel(preferredLabel) ?? Labels.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedLabel));
        if (reloadScene || previous != SelectedLabel)
            _ = LoadFragmentsAsync();
    }

    private IReadOnlyList<StoryTextLabelItem> BuildLabelsForSelectedRoute()
    {
        if (SelectedRoute is null)
            return Array.Empty<StoryTextLabelItem>();

        if (SelectedRoute == _allLabelsRoute)
            return _allLabels.OrderBy(label => label.FilePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(label => label.Line).ToArray();

        var labelsByName = _allLabels.ToLookup(label => label.Name, StringComparer.Ordinal);
        var routeLabels = new List<StoryTextLabelItem>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var title in SelectedRoute.NodeTitles)
        {
            if (string.IsNullOrWhiteSpace(title) || !used.Add(title))
                continue;

            routeLabels.AddRange(labelsByName[title]);
        }

        return routeLabels;
    }

    private async Task SaveAllAsync()
    {
        var root = _ctx.ProjectPath;
        if (string.IsNullOrWhiteSpace(root))
            return;

        if (HasPendingSourceDraft || IsSavingScene)
            return;
        var script = SelectedLabel is null ? null : Path.Combine(root, SelectedLabel.FilePath);
        if (script is not null && HasModifiedCodeBuffer?.Invoke(script) == true)
        {
            StatusText = "Save the code editor tab before saving this scene.";
            return;
        }

        CaptureEditedFragmentTexts();

        var modified = Fragments
            .Where(fragment => fragment.IsModified)
            .Select(fragment => new StoryTextFragmentEdit(
                fragment.Id,
                GetFragmentSegmentSpeaker(fragment, 0),
                string.Join(Environment.NewLine, fragment.EditedSegments),
                SegmentSpeakerCodes: GetNormalizedSegmentSpeakerCodes(fragment),
                MarkupSegments: fragment.EditedSegments))
            .ToList();

        if (modified.Count > 0 || _deletedFragmentIds.Count > 0)
        {
            try
            {
                IsSavingScene = true;
                var changeCount = modified.Count + _deletedFragmentIds.Count;
                StatusText = $"Saving {changeCount} lines...";
                await _storyStorage.ApplyStoryTextFragmentChangesAsync(
                    root,
                    modified,
                    _deletedFragmentIds.ToArray(),
                    _ctx.ProjectName);
                if (root != _ctx.ProjectPath)
                    return;

                StatusText = "Saved";
                RaiseSourceFilesChanged();
                await LoadLabelsAsync(rebuildIndex: false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Story text save error: {ex}");
                StatusText = "Save failed";
                await _dialogs.ShowErrorAsync("Story text editor", "Не удалось сохранить текст label.", ex);
            }
            finally { IsSavingScene = false; }
        }

        OnPropertyChanged(nameof(IsDocumentModified));
    }

    private void RaiseSourceFilesChanged()
    {
        if (string.IsNullOrWhiteSpace(_ctx.ProjectPath) || SelectedLabel is null)
            return;

        var relativePath = SelectedLabel.FilePath.Replace('/', Path.DirectorySeparatorChar);
        var absolutePath = Path.GetFullPath(Path.Combine(_ctx.ProjectPath, relativePath));
        SourceFilesChanged?.Invoke(new[] { absolutePath });
    }

    private void BuildDocument()
    {
        var plainBuilder = new StringBuilder();

        _fragmentRanges.Clear();
        _protectedRanges.Clear();

        foreach (var fragment in Fragments)
        {
            if (plainBuilder.Length > 0)
            {
                var spacerStart = plainBuilder.Length;
                plainBuilder.AppendLine();
                _protectedRanges.Add(new ProtectedTextRange(spacerStart, plainBuilder.Length - spacerStart));
            }

            var fragmentLines = fragment.EditedSegments;
            EnsureSegmentSpeakers(fragment, fragmentLines.Count);
            for (var segmentIndex = 0; segmentIndex < fragmentLines.Count; segmentIndex++)
            {
                if (segmentIndex > 0)
                {
                    var spacerStart = plainBuilder.Length;
                    plainBuilder.AppendLine();
                    _protectedRanges.Add(new ProtectedTextRange(spacerStart, plainBuilder.Length - spacerStart));
                }

                var separatorStart = plainBuilder.Length;
                plainBuilder.Append(BuildFragmentSeparator(fragment, segmentIndex));
                plainBuilder.AppendLine();
                _protectedRanges.Add(new ProtectedTextRange(separatorStart, plainBuilder.Length - separatorStart));

                var markup = fragmentLines[segmentIndex];
                var rich = TryParseRichText(markup);
                var fragmentText = rich?.Text ?? "[Open Source to repair this dialogue]";
                var fragmentStart = plainBuilder.Length;
                _fragmentRanges.Add(new FragmentTextRange(fragment.Id, segmentIndex, fragmentStart, fragmentText.Length)
                {
                    Rich = rich,
                    FallbackMarkup = markup,
                    OriginalMarkup = fragment.RawText
                });
                plainBuilder.Append(fragmentText);
            }

        }

        SetDocumentText(plainBuilder.ToString());
        UpdateActiveRichRange(_fragmentRanges.FirstOrDefault(range => range.FragmentId == _activeFragment?.Id && range.SegmentIndex == _activeSegmentIndex));
    }

    private static string BuildFragmentSeparator(StoryTextFragmentItem fragment, int segmentIndex = 0)
    {
        var builder = new StringBuilder();
        var speakerCode = GetFragmentSegmentSpeaker(fragment, segmentIndex);
        builder.Append(string.IsNullOrWhiteSpace(speakerCode)
            ? "Narrator"
            : speakerCode);

        if (segmentIndex == 0)
        {
            builder.Append("  |  source line ");
            builder.Append(fragment.SourceLine);
        }
        else
        {
            builder.Append("  |  new dialogue line");
        }

        return builder.ToString();
    }

    private void SetDocumentText(string plainText)
    {
        _isLoadingDocument = true;
        FullPlainText = plainText;
        _isLoadingDocument = false;

        _lastFullPlainText = plainText;
        OnPropertyChanged(nameof(IsDocumentModified));
    }

    private bool TryReadRangeText(Guid fragmentId, out string text)
    {
        var ranges = _fragmentRanges
            .Where(x => x.FragmentId == fragmentId)
            .OrderBy(x => x.SegmentIndex)
            .ToList();

        if (ranges.Count == 0 || ranges.Any(x => x.Start < 0 || x.Start > FullPlainText.Length))
        {
            text = string.Empty;
            return false;
        }

        text = string.Join(Environment.NewLine, ranges.Select(range => range.Rich?.ToRenPy() ?? range.FallbackMarkup));

        return true;
    }

    private FragmentTextRange? FindEditableRangeAtOffset(int offset)
    {
        return _fragmentRanges.FirstOrDefault(x => offset >= x.Start && offset <= x.Start + x.Length);
    }

    private FragmentTextRange? FindRangeForDialogueBreakDeletion(int offset, bool deleteForward)
    {
        if (!deleteForward)
        {
            return _fragmentRanges
                .Where(x => x.SegmentIndex > 0 && offset == x.Start)
                .OrderBy(x => x.Start)
                .ThenBy(x => x.SegmentIndex)
                .FirstOrDefault();
        }

        return _fragmentRanges
            .Where(x => offset == x.Start + x.Length
                        && _fragmentRanges.Any(next =>
                            next.FragmentId == x.FragmentId
                            && next.SegmentIndex == x.SegmentIndex + 1))
            .OrderBy(x => x.Start)
            .ThenBy(x => x.SegmentIndex)
            .FirstOrDefault();
    }

    private FragmentTextRange? FindDialogueBreakRangeAtOffset(int offset, bool deleteForward)
    {
        foreach (var nextRange in _fragmentRanges
                     .Where(x => x.SegmentIndex > 0)
                     .OrderBy(x => x.Start))
        {
            var previousRange = _fragmentRanges.FirstOrDefault(x =>
                x.FragmentId == nextRange.FragmentId && x.SegmentIndex == nextRange.SegmentIndex - 1);

            if (previousRange is null)
                continue;

            var previousEnd = previousRange.Start + previousRange.Length;
            if (offset < previousEnd || offset > nextRange.Start)
                continue;

            return deleteForward ? previousRange : nextRange;
        }

        return null;
    }

    private bool IsInProtectedDialogueBreak(int offset, FragmentTextRange range)
    {
        if (offset == range.Start || offset == range.Start + range.Length)
            return false;

        if (range.SegmentIndex > 0)
        {
            var previousRange = _fragmentRanges.FirstOrDefault(x =>
                x.FragmentId == range.FragmentId && x.SegmentIndex == range.SegmentIndex - 1);

            if (previousRange is not null)
            {
                var previousEnd = previousRange.Start + previousRange.Length;
                if (offset >= previousEnd && offset <= range.Start)
                    return true;
            }
        }

        var nextRange = _fragmentRanges.FirstOrDefault(x =>
            x.FragmentId == range.FragmentId && x.SegmentIndex == range.SegmentIndex + 1);

        if (nextRange is not null)
        {
            var rangeEnd = range.Start + range.Length;
            if (offset >= rangeEnd && offset <= nextRange.Start)
                return true;
        }

        return false;
    }

    private int FindSegmentOffset(Guid fragmentId, int segmentIndex, int localOffset)
    {
        var range = _fragmentRanges.FirstOrDefault(x =>
            x.FragmentId == fragmentId && x.SegmentIndex == segmentIndex);

        if (range is null)
            return -1;

        return range.Start + Math.Clamp(localOffset, 0, range.Length);
    }

    private void CaptureEditedFragmentTexts()
    {
        var byFragment = _fragmentRanges.ToLookup(range => range.FragmentId);
        foreach (var fragment in Fragments)
        {
            var ranges = byFragment[fragment.Id].ToArray();
            if (ranges.Length == 0)
                continue;
            fragment.EditedSegments = ranges.Select(range => range.Rich?.ToRenPy() ?? range.FallbackMarkup).ToArray();
            EnsureSegmentSpeakers(fragment, ranges.Length);
        }
    }

    private void SetActiveFragment(StoryTextFragmentItem? fragment, int segmentIndex)
    {
        segmentIndex = Math.Max(0, segmentIndex);
        if (ReferenceEquals(_activeFragment, fragment) && _activeSegmentIndex == segmentIndex)
            return;

        _activeFragment = fragment;
        _activeSegmentIndex = segmentIndex;
        _activeSpeakerCode = NormalizeSpeakerCode(fragment is null ? null : GetFragmentSegmentSpeaker(fragment, segmentIndex));
        OnPropertyChanged(nameof(ActiveSpeakerCode));
    }

    private StoryTextLabelItem? FindReplacementLabel(StoryTextLabelItem? preferredLabel)
    {
        if (preferredLabel is null)
            return null;

        return Labels.Where(label => label.Name == preferredLabel.Name
                && string.Equals(label.FilePath, preferredLabel.FilePath, StringComparison.OrdinalIgnoreCase))
            .OrderBy(label => label.Id != preferredLabel.Id)
            .ThenBy(label => Math.Abs((long)label.Line - preferredLabel.Line))
            .FirstOrDefault();
    }

    private static IReadOnlyList<string> GetNormalizedSegmentSpeakerCodes(StoryTextFragmentItem fragment)
    {
        var lineCount = fragment.EditedSegments.Count;
        EnsureSegmentSpeakers(fragment, lineCount);
        return fragment.SegmentSpeakerCodes
            .Take(lineCount)
            .Select(x => x ?? string.Empty)
            .ToArray();
    }

    private static void EnsureSegmentSpeakers(StoryTextFragmentItem fragment, int segmentCount)
    {
        segmentCount = Math.Max(1, segmentCount);
        var fallback = fragment.SegmentSpeakerCodes.Count > 0
            ? fragment.SegmentSpeakerCodes[^1]
            : fragment.SpeakerCode;

        while (fragment.SegmentSpeakerCodes.Count < segmentCount)
            fragment.SegmentSpeakerCodes.Add(fallback ?? string.Empty);

        while (fragment.SegmentSpeakerCodes.Count > segmentCount)
            fragment.SegmentSpeakerCodes.RemoveAt(fragment.SegmentSpeakerCodes.Count - 1);

        fragment.SpeakerCode = fragment.SegmentSpeakerCodes.Count > 0
            ? fragment.SegmentSpeakerCodes[0]
            : string.Empty;
    }

    private static string GetFragmentSegmentSpeaker(StoryTextFragmentItem fragment, int segmentIndex)
    {
        EnsureSegmentSpeakers(fragment, fragment.EditedSegments.Count);
        if (segmentIndex >= 0 && segmentIndex < fragment.SegmentSpeakerCodes.Count)
            return fragment.SegmentSpeakerCodes[segmentIndex] ?? string.Empty;

        return fragment.SpeakerCode ?? string.Empty;
    }

    private static void SetFragmentSegmentSpeaker(StoryTextFragmentItem fragment, int segmentIndex, string speakerCode)
    {
        EnsureSegmentSpeakers(fragment, fragment.EditedSegments.Count);
        segmentIndex = Math.Clamp(segmentIndex, 0, fragment.SegmentSpeakerCodes.Count - 1);
        fragment.SegmentSpeakerCodes[segmentIndex] = speakerCode ?? string.Empty;
        fragment.SpeakerCode = fragment.SegmentSpeakerCodes[0];
        fragment.NotifySegmentSpeakersChanged();
    }

    private static void RemoveFragmentSegmentSpeaker(StoryTextFragmentItem fragment, int segmentIndex)
    {
        EnsureSegmentSpeakers(fragment, fragment.EditedSegments.Count + 1);
        if (segmentIndex >= 0 && segmentIndex < fragment.SegmentSpeakerCodes.Count)
            fragment.SegmentSpeakerCodes.RemoveAt(segmentIndex);

        EnsureSegmentSpeakers(fragment, fragment.EditedSegments.Count);
    }

    private static string NormalizeSpeakerCode(string? speakerCode)
    {
        return string.IsNullOrWhiteSpace(speakerCode)
            ? "Narrator"
            : speakerCode.Trim();
    }

    private static TextEditSpan GetEditSpan(string oldText, string newText)
    {
        var prefix = 0;
        var maxPrefix = Math.Min(oldText.Length, newText.Length);
        while (prefix < maxPrefix && oldText[prefix] == newText[prefix])
            prefix++;

        var suffix = 0;
        var maxSuffix = Math.Min(oldText.Length - prefix, newText.Length - prefix);
        while (suffix < maxSuffix &&
               oldText[oldText.Length - 1 - suffix] == newText[newText.Length - 1 - suffix])
        {
            suffix++;
        }

        var oldChangeEnd = oldText.Length - suffix;
        var newChangeEnd = newText.Length - suffix;
        return new TextEditSpan(prefix, oldChangeEnd, newChangeEnd);
    }

    private readonly record struct TextEditSpan(int OldStart, int OldEnd, int NewEnd);

    private sealed class ProtectedTextRange
    {
        public int Start { get; set; }
        public int Length { get; }

        public ProtectedTextRange(int start, int length)
        {
            Start = start;
            Length = length;
        }
    }

    private sealed class FragmentTextRange
    {
        public Guid FragmentId { get; }
        public int SegmentIndex { get; }
        public RichStoryText? Rich { get; set; }
        public string FallbackMarkup { get; init; } = "";
        public string OriginalMarkup { get; init; } = "";
        public int Start { get; set; }
        public int Length { get; set; }

        public FragmentTextRange(Guid fragmentId, int segmentIndex, int start, int length)
        {
            FragmentId = fragmentId;
            SegmentIndex = segmentIndex;
            Start = start;
            Length = length;
        }
    }
}
