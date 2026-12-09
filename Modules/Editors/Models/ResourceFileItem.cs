using System.IO;

namespace RenPyVisualScriptMVVM.Modules.Editors.Models;

public sealed class ResourceFileItem : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    public string Name { get; }
    public string RelativePath { get; }
    public string FullPath { get; }
    public string Extension { get; }

    private bool _selected;
    public bool IsSelected { get => _selected; set => SetProperty(ref _selected, value); }
    public int Category { get; }
    public bool IsImage => Category == 0;
    public bool IsAudio => Category == 1;
    public bool IsVideo => Category == 2;
    public bool IsMedia => IsAudio || IsVideo;
    public bool HasThumbnail => IsImage || IsVideo || IsFont;
    public bool IsFont => Category == 3;
    public long Size { get; }
    public System.DateTime Modified { get; }
    public string Details => $"{Extension.TrimStart('.').ToUpperInvariant()} ? {Size:N0} B";

    public ResourceFileItem(string fullPath, string rootPath, int category = -1)
    {
        FullPath = fullPath;
        Name = Path.GetFileName(fullPath);
        RelativePath = string.IsNullOrWhiteSpace(rootPath)
            ? fullPath
            : Path.GetRelativePath(rootPath, fullPath);
        Extension = Path.GetExtension(fullPath);
        Category = category;
        var info = new FileInfo(fullPath);
        if (info.Exists)
        {
            try { Size = info.Length; Modified = info.LastWriteTimeUtc; }
            catch (IOException) { }
        }
    }
}
