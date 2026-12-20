using System;

namespace RenPyVisualScriptMVVM.Modules.StoryEditor.Models;

public sealed class StoryTextLabelItem : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private bool _changed;
    internal void MarkChanged(bool changed)
    {
        if (_changed == changed) return;
        _changed = changed;
        OnPropertyChanged(nameof(DisplayName));
    }
    internal bool ShowPath { get; set; }
    public string DisplayName => (_changed ? "● " : "") + Name + (ShowPath ? " · " + FilePath : "");

    public Guid Id { get; }
    public string Name { get; }
    public string FilePath { get; }
    public int Line { get; }
    public int FragmentCount { get; }

    public StoryTextLabelItem(Guid id, string name, string filePath, int line, int fragmentCount)
    {
        Id = id;
        Name = name;
        FilePath = filePath;
        Line = line;
        FragmentCount = fragmentCount;
    }
}
