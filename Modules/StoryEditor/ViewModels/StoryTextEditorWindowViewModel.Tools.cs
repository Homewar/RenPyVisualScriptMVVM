using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.StoryEditor.ViewModels;

public sealed partial class StoryTextEditorWindowViewModel
{
    internal IReadOnlyList<StoryTextLabelItem> SearchLabels(bool all) => all ? _allLabels : Labels;
    internal Task<IReadOnlyList<StoryTextFragmentItem>> SearchAsync(string query, HashSet<Guid> labels, CancellationToken token)
    {
        if (labels.Count == 0 || ProjectPath is not { } root) return Task.FromResult<IReadOnlyList<StoryTextFragmentItem>>([]);
        var speakers = MatchSpeakers(query).Select(code => code == "Narrator" ? "" : code).ToHashSet();
        return Task.Run(() => _storyStorage.SearchDialoguesAsync(root, labels, query, speakers, token), token);
    }

    internal event Action? SceneLoaded;
    internal event Action? AppearanceChanged;
    private readonly List<string> _recentSpeakers = new();

    internal string SpeakerTitle(string code) =>
        code == "Narrator" ? "Автор" : PreviewProfile.SpeakerName(code);

    internal IEnumerable<string> MatchSpeakers(string query)
    {
        query = query.Trim();
        return SpeakerCodes.Where(c => c.Contains(query, StringComparison.OrdinalIgnoreCase)
                || SpeakerTitle(c).Contains(query, StringComparison.OrdinalIgnoreCase)
                || (c == "Narrator" && "Рассказчик".StartsWith(query, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(c => c == "Narrator" && query == "р" ? 0
                : c.Equals(query, StringComparison.OrdinalIgnoreCase) || SpeakerTitle(c).Equals(query, StringComparison.OrdinalIgnoreCase) ? 1
                : SpeakerTitle(c).StartsWith(query, StringComparison.OrdinalIgnoreCase) || c.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 2 : 3)
            .ThenBy(c => _recentSpeakers.Contains(c) ? _recentSpeakers.IndexOf(c) : int.MaxValue);
    }

    private IEnumerable<FragmentTextRange> Dialogues(int start, int length) =>
        _fragmentRanges.Where(r => length == 0 ? start >= r.Start && start <= r.Start + r.Length
            : r.Start < start + length && r.Start + Math.Max(1, r.Length) > start);

    internal int DialogueCount(int start, int length) => Dialogues(start, length).Count();
    internal bool IsDialogueStart(int offset) => _fragmentRanges.Any(r => r.Start == offset);
    internal int SourceLineAt(int offset)
    {
        var range = RichRangeAt(offset, 0);
        if (range == null || range.SegmentIndex != 0) return 0;
        return Fragments.FirstOrDefault(f => f.Id == range.FragmentId)?.SourceLine ?? 0;
    }

    internal StoryTextLabelItem? SceneAtSourceLine(string filePath, int line)
    {
        if (ProjectPath is not { } root || line < 1) return null;
        var fullPath = System.IO.Path.GetFullPath(filePath, root);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return _allLabels.Where(scene => scene.Line <= line &&
            string.Equals(System.IO.Path.GetFullPath(scene.FilePath, root), fullPath, comparison))
            .MaxBy(scene => scene.Line);
    }

    internal int OffsetForLine(int line)
    {
        var fragment = Fragments.MinBy(f => Math.Abs(f.SourceLine - line));
        return _fragmentRanges.FirstOrDefault(r => r.FragmentId == fragment?.Id)?.Start ?? 0;
    }

    internal (int Number, int Total) DialoguePosition =>
        (_activeRichRange == null ? 0 : _fragmentRanges.IndexOf(_activeRichRange) + 1, _fragmentRanges.Count);

    internal IEnumerable<(int Offset, string Speaker, string Text)> CurrentDialogues()
    {
        var fragments = Fragments.ToDictionary(f => f.Id);
        foreach (var range in _fragmentRanges)
        {
            var code = GetFragmentSegmentSpeaker(fragments[range.FragmentId], range.SegmentIndex);
            yield return (range.Start, NormalizeSpeakerCode(code), range.Rich?.Text ?? range.FallbackMarkup);
        }
    }

    private void SyncSpeaker()
    {
        _activeSpeakerCode = _activeRichRange is { } range ? SpeakerAtOffset(range.Start) : "Narrator";
        OnPropertyChanged(nameof(ActiveSpeakerCode));
    }

    internal void AssignSpeaker(int start, int length, string code)
    {
        if (IsSavingScene || !SpeakerCodes.Contains(code)) return;
        var fragments = Fragments.ToDictionary(f => f.Id);
        var targets = Dialogues(start, length).Where(r =>
            NormalizeSpeakerCode(GetFragmentSegmentSpeaker(fragments[r.FragmentId], r.SegmentIndex)) != code).ToArray();
        if (targets.Length == 0) return;
        RememberRichEdit();
        foreach (var range in targets)
            SetFragmentSegmentSpeaker(fragments[range.FragmentId], range.SegmentIndex, code == "Narrator" ? "" : code);
        _recentSpeakers.Remove(code);
        _recentSpeakers.Insert(0, code);
        SyncSpeaker();
        AppearanceChanged?.Invoke();
        OnPropertyChanged(nameof(IsDocumentModified));
    }

    // A rebuild can reuse a segment index after a split or undo. Only the original range owns a draft.
    internal object? DraftOwner => _activeRichRange;
    internal int DraftOffset(object? owner) => owner is FragmentTextRange r && _fragmentRanges.Contains(r) ? r.Start : -1;
    internal bool ApplyDraft(object? owner, string baseline, string markup)
    {
        if (IsSavingScene || owner is not FragmentTextRange range || DraftOffset(owner) < 0 ||
            (range.Rich?.ToRenPy() ?? range.FallbackMarkup) != baseline)
        {
            StatusText = "Реплика изменилась. Скопируйте черновик и проверьте текст перед заменой.";
            return false;
        }
        var active = _activeRichRange;
        UpdateActiveRichRange(range);
        try { return ApplyActiveMarkup(markup); }
        finally { UpdateActiveRichRange(active); }
    }
}
