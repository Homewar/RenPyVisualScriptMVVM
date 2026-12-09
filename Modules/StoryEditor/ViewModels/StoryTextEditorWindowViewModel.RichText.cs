using System;
using System.Collections.Generic;
using System.Linq;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.StoryEditor.ViewModels;

public sealed partial class StoryTextEditorWindowViewModel
{
    private readonly List<RichSnapshot> _richUndo = new();
    private readonly List<RichSnapshot> _richRedo = new();
    private FragmentTextRange? _activeRichRange;
    private IReadOnlyList<StoryTextTag>? _typingStyle;
    private int _typingOffset = -1;
    private bool _isSavingScene;
    public bool IsSavingScene { get => _isSavingScene; private set => SetProperty(ref _isSavingScene, value); }
    private bool _hasPendingSourceDraft;
    public bool HasPendingSourceDraft
    {
        get => _hasPendingSourceDraft;
        set
        {
            if (value || _hasPendingSourceDraft)
                SourceBufferEdited?.Invoke(SelectedLabel?.FilePath);
            _hasPendingSourceDraft = value;
        }
    }

    internal event Action<string?>? SourceBufferEdited;
    public (Guid Fragment, int Segment)? ActiveDialogueKey => _activeRichRange is { } range ? (range.FragmentId, range.SegmentIndex) : null;
    public string ActiveMarkup => _activeRichRange?.Rich?.ToRenPy() ?? _activeRichRange?.FallbackMarkup ?? "";
    public IEnumerable<(string Speaker, RichStoryText Text)> PreviousDialogues()
    {
        if (_activeRichRange is not { } current)
            yield break;
        foreach (var range in _fragmentRanges.Where(range => range.Start < current.Start && range.Rich is not null).TakeLast(4))
            yield return (SpeakerAtOffset(range.Start), range.Rich!);
    }

    public int ActiveSourceLine => _activeFragment?.SourceLine ?? SelectedLabel?.Line ?? 0;
    public string SpeakerAtOffset(int offset)
    {
        var range = RichRangeAt(offset, 0);
        var fragment = Fragments.FirstOrDefault(item => item.Id == range?.FragmentId);
        return fragment is null ? "Narrator" : NormalizeSpeakerCode(GetFragmentSegmentSpeaker(fragment, range!.SegmentIndex));
    }

    public RichStoryText? ActiveRichText => _activeRichRange?.Rich;

    private sealed record RichFragmentState(StoryTextFragmentItem Item, IReadOnlyList<string> Segments, string Speaker, string[] Speakers);
    private sealed record RichSnapshot(RichFragmentState[] Fragments, Guid[] Deleted);

    private static RichStoryText? TryParseRichText(string markup)
    {
        try { return RichStoryText.Parse(markup); }
        catch (FormatException) { return null; }
    }

    public IEnumerable<StoryTextRun> ReadRichRuns(int start, int end)
    {
        foreach (var range in _fragmentRanges)
        {
            if (range.Start >= end)
                yield break;
            if (range.Start + range.Length <= start || range.Rich is null)
                continue;
            foreach (var run in range.Rich.Runs())
                if (run.Start + range.Start < end && run.Start + range.Start + run.Length > start)
                    yield return run with { Start = run.Start + range.Start };
        }
    }

    private FragmentTextRange? RichRangeAt(int start, int length) =>
        _fragmentRanges.FirstOrDefault(range => start >= range.Start && start + length <= range.Start + range.Length);

    public void ApplyVisualEdit(int start, int length, string inserted)
    {
        var range = RichRangeAt(start, length);
        if (IsSavingScene || range?.Rich is not { } rich || (rich.HasSpecial(start - range.Start, length) || rich.HasOpaqueScope(start - range.Start, length)))
        {
            StatusText = "Edit within one dialogue. Special elements can be edited in Source.";
            OnPropertyChanged(nameof(FullPlainText));
            return;
        }
        // Physical newlines split dialogue statements only through the explicit split action.
        var normalized = inserted.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
        RememberRichEdit();
        var style = _typingOffset == start ? _typingStyle : null;
        UpdateRichRange(range, rich.Replace(start - range.Start, length, normalized, style));
        if (style is not null)
        {
            _typingStyle = style;
            _typingOffset = start + normalized.Length;
        }
    }

    public IReadOnlyList<StoryTextTag> FormattingAt(int start, int length)
    {
        if (_typingOffset == start && length == 0 && _typingStyle is not null)
            return _typingStyle;
        var range = RichRangeAt(start, length);
        if (range?.Rich is not { } rich)
            return [];
        var offset = start - range.Start;
        if (length == 0)
            return rich.TagsAt(offset);
        return rich.TagsAt(offset).Where(tag => Enumerable.Range(offset, length).All(index => rich.TagsAt(index).Contains(tag))).ToArray();
    }

    public void ApplyFormatting(int start, int length, string name, string? value = null, bool remove = false)
    {
        var range = RichRangeAt(start, length);
        if (IsSavingScene || range?.Rich is not { } rich)
        {
            StatusText = "Place the caret or select text within one dialogue.";
            return;
        }
        if (length == 0)
        {
            var current = FormattingAt(start, 0);
            var toggle = value is null && current.Any(tag => tag.Name == name);
            _typingStyle = name == "*" ? [] : current.Where(tag => tag.Name != name)
                .Concat(remove || toggle ? [] : new[] { new StoryTextTag(name, value) }).ToArray();
            _typingOffset = start;
            OnPropertyChanged(nameof(ActiveRichText));
            return;
        }

        if (rich.HasOpaqueScope(start - range.Start, length))
        {
            StatusText = "Use Source to change formatting inside a custom tag.";
            return;
        }
        RememberRichEdit();
        UpdateRichRange(range, rich.Format(start - range.Start, length, name, value, remove));
    }

    public string? SpecialAt(int offset)
    {
        var range = RichRangeAt(offset, 0);
        return range?.Rich?.SpecialAt(offset - range.Start);
    }

    public bool ChangeSpecialAt(int offset, string markup)
    {
        var range = RichRangeAt(offset, 1);
        if (IsSavingScene || range?.Rich is not { } rich || rich.SpecialAt(offset - range.Start) is null)
            return false;
        var parsed = TryParseRichText(markup);
        if (parsed is null || parsed.Text.Length != 1 || parsed.SpecialAt(0) is null)
            return false;
        RememberRichEdit();
        UpdateRichRange(range, rich.ReplaceSpecial(offset - range.Start, parsed));
        return true;
    }

    public RichStoryText? CopyFormatted(int start, int length)
    {
        var range = RichRangeAt(start, length);
        return range?.Rich?.Slice(start - range.Start, length);
    }

    public bool InsertFormatted(int start, int length, RichStoryText content)
    {
        var range = RichRangeAt(start, length);
        if (IsSavingScene || range?.Rich is not { } rich || (rich.HasSpecial(start - range.Start, length) || rich.HasOpaqueScope(start - range.Start, length)))
            return false;
        RememberRichEdit();
        UpdateRichRange(range, rich.Replace(start - range.Start, length, content));
        _pendingCaretOffset = start + content.Text.Length;
        return true;
    }

    public bool ApplyActiveMarkup(string markup)
    {
        if (IsSavingScene || _activeRichRange is not { } range)
            return false;
        try
        {
            var parsed = RichStoryText.Parse(markup);
            RememberRichEdit();
            UpdateRichRange(range, parsed);
            StatusText = "Dialogue updated";
            return true;
        }
        catch (FormatException error)
        {
            StatusText = error.Message;
            return false;
        }
    }

    private void UpdateRichRange(FragmentTextRange range, RichStoryText rich)
    {
        range.Rich = rich;
        var originalLength = range.Length;
        var text = _fullPlainText.Remove(range.Start, originalLength).Insert(range.Start, rich.Text);
        var delta = rich.Text.Length - originalLength;
        var oldEnd = range.Start + originalLength;
        range.Length = rich.Text.Length;
        foreach (var following in _fragmentRanges.Where(item => item != range && item.Start >= oldEnd))
            following.Start += delta;
        foreach (var following in _protectedRanges.Where(item => item.Start >= oldEnd))
            following.Start += delta;
        _lastFullPlainText = text;
        SetProperty(ref _fullPlainText, text, nameof(FullPlainText));
        UpdateActiveRichRange(range, force: true);
        OnPropertyChanged(nameof(IsDocumentModified));
    }

    private void UpdateActiveRichRange(FragmentTextRange? range, bool force = false)
    {
        if (!force && ReferenceEquals(_activeRichRange, range))
            return;
        _activeRichRange = range;
        OnPropertyChanged(nameof(ActiveMarkup));
        OnPropertyChanged(nameof(ActiveRichText));
    }

    private bool TryMergeSegments(Guid fragment, int first, int second, out string markup, out int offset)
    {
        var left = _fragmentRanges.FirstOrDefault(range => range.FragmentId == fragment && range.SegmentIndex == first)?.Rich;
        var right = _fragmentRanges.FirstOrDefault(range => range.FragmentId == fragment && range.SegmentIndex == second)?.Rich;
        markup = "";
        offset = 0;
        if (left is null || right is null || left.HasOpaqueScope(0, left.Text.Length) || right.HasOpaqueScope(0, right.Text.Length))
            return false;
        offset = left.Text.Length;
        markup = left.Replace(offset, 0, right).ToRenPy();
        return true;
    }

    private RichSnapshot SnapshotRich()
    {
        CaptureEditedFragmentTexts();
        return new RichSnapshot(Fragments.Select(item => new RichFragmentState(item, item.EditedSegments,
            item.SpeakerCode, item.SegmentSpeakerCodes.ToArray())).ToArray(), _deletedFragmentIds.ToArray());
    }

    private void RememberRichEdit()
    {
        _richUndo.Add(SnapshotRich());
        if (_richUndo.Count > 40)
            _richUndo.RemoveAt(0);
        _richRedo.Clear();
    }

    private void ClearRichHistory()
    {
        _richUndo.Clear();
        _richRedo.Clear();
        _typingStyle = null;
        _typingOffset = -1;
        _activeRichRange = null;
    }

    public void UndoRichEdit(bool redo)
    {
        var source = redo ? _richRedo : _richUndo;
        var target = redo ? _richUndo : _richRedo;
        if (IsSavingScene || source.Count == 0)
            return;
        target.Add(SnapshotRich());
        var snapshot = source[^1];
        source.RemoveAt(source.Count - 1);
        Fragments.Clear();
        foreach (var state in snapshot.Fragments)
        {
            state.Item.EditedSegments = state.Segments;
            state.Item.SpeakerCode = state.Speaker;
            state.Item.SegmentSpeakerCodes.Clear();
            state.Item.SegmentSpeakerCodes.AddRange(state.Speakers);
            Fragments.Add(state.Item);
        }
        _deletedFragmentIds.Clear();
        _deletedFragmentIds.UnionWith(snapshot.Deleted);
        _typingStyle = null;
        _typingOffset = -1;
        BuildDocument();
    }
}
