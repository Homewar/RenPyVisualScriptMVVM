using System.Collections.ObjectModel;
using System.IO;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;

namespace RenPyVisualScriptMVVM.Modules.Projects.Models;

public sealed class FileNode : ObservableObject
{
    public string Name { get; private set; }
    public string FullPath { get; private set; }
    public ObservableCollection<FileNode> Children { get; } = new();
    public bool IsDirectory { get; }
    public bool IsExpanded { get => _expanded; set { if (SetProperty(ref _expanded, value)) OnPropertyChanged(nameof(Icon)); } }
    private bool _expanded;
    private IReadOnlyList<FileNode>? _filteredChildren;
    public IEnumerable<FileNode> VisibleChildren => _filteredChildren ?? (IReadOnlyList<FileNode>)Children;
    public void SetVisibleChildren(IReadOnlyList<FileNode>? children)
    {
        if (_filteredChildren is null && children is null)
            return;
        _filteredChildren = children;
        OnPropertyChanged(nameof(VisibleChildren));
    }
    public string Icon => IsDirectory ? IsExpanded ? "open" : "folder" : Path.GetExtension(Name).ToLowerInvariant();
    public bool IsRoot { get; }
    public FileNode? Parent { get; }

    public FileNode(string path, FileNode? parent = null, bool isRoot = false)
    {
        FullPath = path;
        Name = string.IsNullOrWhiteSpace(Path.GetFileName(path)) ? path : Path.GetFileName(path);
        Parent = parent;
        IsRoot = isRoot;
        IsDirectory = Directory.Exists(path);
        _expanded = isRoot;
    }

    public void UpdatePath(string newPath)
    {
        FullPath = newPath;
        Name = string.IsNullOrWhiteSpace(Path.GetFileName(newPath)) ? newPath : Path.GetFileName(newPath);
    }
}
