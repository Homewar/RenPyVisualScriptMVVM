using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.StoryEditor.Views;

public partial class StoryTextEditorView
{
    private sealed class SpellingRenderer : IBackgroundRenderer
    {
        private readonly Pen _pen = new(Brushes.IndianRed, 1.4);
        public KnownLayer Layer => KnownLayer.Background;
        public IReadOnlyList<SpellingIssue> Issues { get; set; } = [];

        public void Draw(TextView view, DrawingContext context)
        {
            if (!view.VisualLinesValid || view.VisualLines.Count == 0 || Issues.Count == 0) return;
            var start = view.VisualLines[0].FirstDocumentLine.Offset;
            var end = view.VisualLines[^1].LastDocumentLine.EndOffset;
            foreach (var issue in Issues)
            {
                if (issue.End <= start) continue;
                if (issue.Start >= end) break;
                var span = new TextSegment { StartOffset = issue.Start, Length = issue.Word.Length };
                foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(view, span))
                {
                    var y = rect.Bottom - 1;
                    var from = new Point(rect.Left, y);
                    for (var x = rect.Left; x < rect.Right; x += 4)
                    {
                        var peak = new Point(Math.Min(rect.Right, x + 2), y - 2);
                        var to = new Point(Math.Min(rect.Right, x + 4), y);
                        context.DrawLine(_pen, from, peak);
                        context.DrawLine(_pen, peak, to);
                        from = to;
                    }
                }
            }
        }
    }

    private readonly SpellingRenderer _spelling = new();
    private CancellationTokenSource? _spellingWork;
    internal IReadOnlyList<SpellingIssue> SpellingIssues => _spelling.Issues;
    internal ContextMenu? ActiveSpellingMenu { get; private set; }

    private void InstallSpelling()
    {
        StoryTextEditor.TextArea.TextView.BackgroundRenderers.Add(_spelling);
        StoryTextEditor.TextChanged += (_, _) => QueueSpelling();
    }

    private void SetIssues(IReadOnlyList<SpellingIssue> issues)
    {
        _spelling.Issues = issues;
        SpellingCount.Text = issues.Count > 99 ? "99+" : issues.Count.ToString();
        StoryTextEditor.TextArea.TextView.InvalidateVisual();
    }

    private void CancelSpelling()
    {
        _spellingWork?.Cancel();
        ActiveSpellingMenu?.Close();
        if (SpellingIssues.Count != 0) SetIssues([]);
    }

    private async void QueueSpelling()
    {
        CancelSpelling();
        if (SpellingEnabled.IsChecked != true || !this.IsAttachedToVisualTree() ||
            _vm is not { } vm || StoryTextEditor.Document.TextLength == 0) return;
        using var work = new CancellationTokenSource();
        _spellingWork = work;
        try
        {
            await Task.Delay(320, work.Token);
            var text = vm.FullPlainText;
            var root = vm.ProjectPath;
            var names = vm.SpeakerCodes.Where(c => c != "Narrator").Select(vm.SpeakerTitle).ToArray();
            var issues = await Task.Run(() => StorySpelling.Check(text, root, names, work.Token), work.Token);
            if (!work.IsCancellationRequested && _vm == vm && vm.ProjectPath == root && text == StoryTextEditor.Text)
            {
                SetIssues(issues);
                ToolTip.SetTip(SpellingNext, "Следующая опечатка (F7) · Исправления по правому клику или Ctrl+точка");
            }
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (work.IsCancellationRequested) return;
            SpellingCount.Text = "!";
            ToolTip.SetTip(SpellingNext, "Не удалось проверить орфографию. " + error.Message);
        }
        finally { if (_spellingWork == work) _spellingWork = null; }
    }

    private void SpellingToggleClick(object? sender, RoutedEventArgs e)
    {
        SpellingNext.IsVisible = SpellingEnabled.IsChecked == true;
        QueueSpelling();
    }

    private SpellingIssue? IssueAt(int offset) =>
        SpellingIssues.FirstOrDefault(i => i.Start <= offset && offset < i.End);

    private bool HandleSpellingKey(KeyEventArgs e)
    {
        if (SpellingEnabled.IsChecked != true) return false;
        if (e.Key == Key.F7 && e.KeyModifiers == KeyModifiers.None)
            NextSpellingClick(this, e);
        else if ((e.Key == Key.OemPeriod || e.PhysicalKey == PhysicalKey.Period) && e.KeyModifiers == KeyModifiers.Control)
        {
            var offset = StoryTextEditor.CaretOffset;
            if ((IssueAt(offset) ?? IssueAt(offset - 1)) is { } issue)
                OpenSpellingMenu(issue, []);
        }
        else return false;
        e.Handled = true;
        return true;
    }

    private void NextSpellingClick(object? sender, RoutedEventArgs e)
    {
        if (SpellingIssues.Count == 0) return;
        var after = SelectionStart + StoryTextEditor.SelectionLength;
        var next = SpellingIssues.FirstOrDefault(i => i.Start >= after) ?? SpellingIssues[0];
        JumpTo(next.Start, next.Word.Length);
    }

    private async void OpenSpellingMenu(SpellingIssue issue, Control[] commands)
    {
        if (_vm is not { } vm) return;
        var root = vm.ProjectPath;
        bool Current() => _vm == vm && root == vm.ProjectPath && ReferenceEquals(IssueAt(issue.Start), issue)
            && !vm.IsSavingScene && vm.FullPlainText == StoryTextEditor.Text;

        var entries = new ObservableCollection<Control>();
        var loading = new MenuItem { Header = "Подбор исправлений…", IsEnabled = false };
        entries.Add(loading);
        if (root != null && (commands.Length == 0 || StoryTextEditor.SelectionLength == 0))
            entries.Add(Action($"Добавить «{issue.Word}» в словарь проекта", async () =>
            {
                if (!Current()) return;
                try
                {
                    await Task.Run(() => StorySpelling.AddWord(root, issue.Word));
                    if (vm == _vm) QueueSpelling();
                }
                catch (Exception error)
                {
                    if (Owner is { } window) await Dialogs.ShowMessageAsync(window, "Словарь проекта", error.Message);
                }
            }));
        if (commands.Length > 0) entries.Add(new Separator());
        foreach (var command in commands) entries.Add(command);
        var menu = new ContextMenu { ItemsSource = entries };
        if (commands.Length == 0)
        {
            var view = StoryTextEditor.TextArea.TextView;
            var point = view.GetVisualPosition(StoryTextEditor.TextArea.Caret.Position, VisualYPosition.LineBottom) - view.ScrollOffset;
            menu.Placement = PlacementMode.AnchorAndGravity;
            menu.PlacementRect = new Rect(view.TranslatePoint(point, StoryTextEditor) ?? default, new Size(1, 1));
        }
        ActiveSpellingMenu?.Close();
        ActiveSpellingMenu = menu;
        menu.Closed += (_, _) => { if (ActiveSpellingMenu == menu) ActiveSpellingMenu = null; };
        menu.Open(StoryTextEditor);
        try
        {
            var suggestions = await Task.Run(() => StorySpelling.Suggestions(issue.Word));
            if (!menu.IsOpen || !Current()) return;
            loading.Header = "Нет вариантов исправления";
            if (suggestions.Length == 0) return;
            entries.Remove(loading);
            var index = 0;
            foreach (var replacement in suggestions)
                entries.Insert(index++, Action(replacement, () =>
                {
                    if (!Current()) return;
                    StoryTextEditor.Document.Replace(issue.Start, issue.Word.Length, replacement);
                    JumpTo(issue.Start + replacement.Length);
                }));
        }
        catch (Exception error) { loading.Header = "Ошибка словаря. " + error.Message; }
    }
}
