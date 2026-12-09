using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using RenPyVisualScriptMVVM.Core.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Projects.Models;

namespace RenPyVisualScriptMVVM.Modules.Editors.ViewModels;

public sealed class ProjectExplorerViewModel : ObservableObject
{
    private readonly ScriptEditorViewModel _editor;
    private string _symbols = "", _files = "", _assets = "";
    private bool _groupLabels = true, _grid = true;
    private int _category, _sort, _columns = 2;
    private double _thumbnailSize = 120;
    private string _assetStatus = "";
    public string AssetStatus
    {
        get => _assetStatus;
        set { if (SetProperty(ref _assetStatus, value)) OnPropertyChanged(nameof(AssetSummary)); }
    }

    public string AssetSummary => AssetStatus.Length > 0 ? AssetStatus :
        Assets.Count > 0 ? $"{Assets.Count} {(IsAudioCategory ? "tracks" : "resources")}" : "No matching resources";

    public ProjectExplorerViewModel(ScriptEditorViewModel editor) => _editor = editor;

    public string SymbolQuery { get => _symbols; set { if (SetProperty(ref _symbols, value)) RefreshSymbols(); } }
    public string FileQuery { get => _files; set { if (SetProperty(ref _files, value)) RefreshFiles(); } }
    public string AssetQuery { get => _assets; set { if (SetProperty(ref _assets, value)) RefreshAssets(); } }
    public bool GroupLabels { get => _groupLabels; set { if (SetProperty(ref _groupLabels, value)) RefreshSymbols(); } }
    public bool Grid
    {
        get => _grid;
        set
        {
            if (SetProperty(ref _grid, value))
                OnPropertyChanged(nameof(UseAssetGrid));
        }
    }

    public int Category
    {
        get => _category;
        set
        {
            if (!SetProperty(ref _category, value))
                return;
            RefreshAssets();
            OnPropertyChanged(nameof(IsAudioCategory));
            OnPropertyChanged(nameof(UseAssetGrid));
        }
    }

    public bool IsAudioCategory => Category == 1;
    public bool UseAssetGrid => Grid && !IsAudioCategory;
    public int Sort { get => _sort; set { if (SetProperty(ref _sort, value)) RefreshAssets(); } }
    public double ThumbnailSize { get => _thumbnailSize; set => SetProperty(ref _thumbnailSize, value); }
    public IReadOnlyList<Character> Characters { get; private set; } = [];
    public IReadOnlyList<LabelGroup> LabelGroups { get; private set; } = [];
    public IReadOnlyList<TransitionPanelItem> Links { get; private set; } = [];
    private ResourceFileItem? _selectedAsset;
    public ResourceFileItem? SelectedAsset
    {
        get => _selectedAsset;
        set
        {
            if (_selectedAsset == value)
                return;
            if (_selectedAsset is not null)
                _selectedAsset.IsSelected = false;
            SetProperty(ref _selectedAsset, value);
            if (value is not null)
                value.IsSelected = true;
        }
    }
    public IReadOnlyList<ResourceFileItem> Assets { get; private set; } = [];
    public IReadOnlyList<ResourceFileItem[]> AssetRows { get; private set; } = [];
    public IReadOnlyList<FileNode> Files { get; private set; } = [];
    public int LabelCount { get; private set; }
    public bool NoSymbols => Characters.Count == 0 && LabelCount == 0 && Links.Count == 0;
    public bool NoFiles => Files.Count == 0;
    public bool HasProject => _editor.ProjectPath is not null;

    public void Refresh()
    {
        OnPropertyChanged(nameof(HasProject));
        RefreshSymbols();
        RefreshFiles();
        RefreshAssets();
    }

    private void RefreshSymbols()
    {
        Characters = _editor.CharacterList.Where(item => Matches(SymbolQuery, item.Name, item.InGameName, item.FilePath)).ToArray();
        var labels = _editor.LabelList.Where(item => Matches(SymbolQuery, item.Name, item.FilePath)).ToArray();
        LabelCount = labels.Length;
        LabelGroups = labels.GroupBy(item => GroupLabels ? item.FilePath : "")
            .Select(group => new LabelGroup(group.Key, group.ToArray())).ToArray();
        var knownLabels = _editor.LabelList.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var transition in _editor.TransitionItems)
            transition.UpdateMissingTargets(knownLabels);
        Links = _editor.TransitionItems.Where(item => Matches(SymbolQuery, item.Kind, item.Source, item.Target, item.Description, item.FileName) ||
            item.Choices.Any(choice => Matches(SymbolQuery, choice.Description, choice.Target))).ToArray();
        OnPropertyChanged(nameof(Characters));
        OnPropertyChanged(nameof(LabelCount));
        OnPropertyChanged(nameof(LabelGroups));
        OnPropertyChanged(nameof(Links));
        OnPropertyChanged(nameof(NoSymbols));
    }

    private void RefreshFiles()
    {
        Files = _editor.FileTreeNodes.Where(Filter).ToArray();
        OnPropertyChanged(nameof(Files));
        OnPropertyChanged(nameof(NoFiles));

        bool Filter(FileNode node)
        {
            var children = node.Children.Where(Filter).ToArray();
            node.SetVisibleChildren(string.IsNullOrWhiteSpace(FileQuery) ? null : children);
            return children.Length > 0 || Matches(FileQuery, node.Name,
                _editor.ProjectPath is { } root ? System.IO.Path.GetRelativePath(root, node.FullPath) : node.FullPath);
        }
    }

    private void RefreshAssets()
    {
        IEnumerable<ResourceFileItem> assets = Category switch
        {
            1 => _editor.AudioResources,
            2 => _editor.VideoResources,
            3 => _editor.FontResources,
            4 => _editor.OtherResources,
            _ => _editor.ImageResources
        };
        assets = assets.Where(item => Matches(AssetQuery, item.Name, item.RelativePath, item.Extension));
        Assets = (Sort switch
        {
            1 => assets.OrderBy(item => item.Extension, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase),
            2 => assets.OrderByDescending(item => item.Size),
            3 => assets.OrderByDescending(item => item.Modified),
            _ => assets.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
        }).ToArray();
        if (SelectedAsset is { } selected)
            SelectedAsset = Assets.FirstOrDefault(item => item.FullPath == selected.FullPath);
        OnPropertyChanged(nameof(Assets));
        OnPropertyChanged(nameof(AssetSummary));
        RefreshRows();
    }

    public void SetAssetWidth(double width)
    {
        var columns = Math.Max(1, (int)(width / ThumbnailSize));
        if (_columns == columns)
            return;
        _columns = columns;
        RefreshRows();
    }

    private void RefreshRows()
    {
        AssetRows = Assets.Chunk(_columns).ToArray();
        OnPropertyChanged(nameof(AssetRows));
    }

    private static bool Matches(string query, params string[] fields) =>
        string.IsNullOrWhiteSpace(query) || fields.Any(field => field.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase));
}

public sealed record LabelGroup(string Path, IReadOnlyList<LabelOutlineItem> Items)
{
    public bool HasPath => Path.Length > 0;
}
