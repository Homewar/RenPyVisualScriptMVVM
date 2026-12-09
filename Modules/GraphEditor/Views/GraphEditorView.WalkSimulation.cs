using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorView
{
    private sealed record WalkVariable(string Name, string Value)
    {
        public override string ToString() => $"{Name} = {Value}";
    }

    private Dictionary<string, string> _walkValues = new(StringComparer.Ordinal);
    private Dictionary<string, string> _walkInitialValues = new(StringComparer.Ordinal);

    private Dictionary<string, string> InitialWalkValues() =>
        StoryWalkSimulation.Defaults(_subscribedViewModel?.Snapshot?.Documents ?? []);

    private void ResetWalkValues()
    {
        _walkValues = _walkInitialValues;
        WalkVariableName.Text = "";
        WalkVariableValue.Text = "";
        WalkVariableMessage.Text = "";
    }

    private StoryWalkSimulation.Result? CheckWalkEdge(Edge edge, IReadOnlyDictionary<string, string> values, Node? enteredFrom)
    {
        if (edge.SourceLink is not { } link)
        {
            if (edge.End.IsMenuConnector && edge.Start.SourceFilePath is { } source &&
                _subscribedViewModel is { Snapshot: { } project } editor)
            {
                var path = RelativePath(editor, source);
                var menuLines = GraphCanvas.Edges.Where(candidate => candidate.Start == edge.End)
                    .Select(candidate => candidate.SourceLink)
                    .OfType<Editors.Models.StructureLinkItem>()
                    .Where(choice => choice.Source == edge.Start.OriginalName && choice.FileName == path)
                    .Select(choice => choice.GroupLine).Distinct().Take(2).ToArray();
                if (menuLines.Length == 1 && project.Documents.FirstOrDefault(document => document.Path == path)
                    is { HasCompleteLexing: true } ownerDocument)
                    return StoryWalkSimulation.Evaluate(ownerDocument, edge.Start.SourceStartLine, menuLines[0], values);
            }
            return edge.Start.SourceFilePath is null ? null : new StoryWalkSimulation.Result(null, new(), null);
        }
        if (_subscribedViewModel?.Snapshot is not { } snapshot ||
            snapshot.Documents.FirstOrDefault(document => document.Path == link.FileName) is not { HasCompleteLexing: true } document)
            return new StoryWalkSimulation.Result(null, new(), null);

        if (link.Kind == "menu")
        {
            var owner = edge.Start.IsMenuConnector ? enteredFrom : edge.Start;
            if (owner?.OriginalName != link.Source || owner?.SourceFilePath is not { } path ||
                _subscribedViewModel is not { } vm || RelativePath(vm, path) != link.FileName)
                return new StoryWalkSimulation.Result(null, new(), null);
            return StoryWalkSimulation.EvaluateMenuChoice(document, owner.SourceStartLine, link.GroupLine, link.Line, values, entered: edge.Start.IsMenuConnector);
        }

        if (edge.Start.SourceStartLine <= 0 || link.Kind is not ("jump" or "branch" or "call"))
            return new StoryWalkSimulation.Result(null, new(), null);
        return StoryWalkSimulation.Evaluate(document, edge.Start.SourceStartLine, link.Line, values);
    }

    private static Dictionary<string, string> AfterChoice(StoryWalkSimulation.Result? check, Dictionary<string, string> state) =>
        check is null ? state : check.Available == true ? check.Values : new(StringComparer.Ordinal);

    private static string DescribeAvailability(bool? available) => available switch
    {
        true => "доступен в модели",
        false => "условие не выполнено",
        null => "неопределённо"
    };

    private WalkChoice[] RefreshWalkChoices()
    {
        var selected = (WalkChoices.SelectedItem as WalkChoice)?.Edge;
        var enteredFrom = _walkHistory.TryPeek(out var last) ? last.Edge.Start : null;
        var choices = GraphCanvas.Edges.Where(edge => edge.Start == _walkNode && GraphCanvas.IsStoryNodeShown(edge.End))
            .Select(edge => new WalkChoice(edge, CheckWalkEdge(edge, _walkValues, enteredFrom))).ToArray();
        WalkChoices.ItemsSource = choices;
        WalkChoices.SelectedItem = choices.FirstOrDefault(choice => choice.Edge == selected)
            ?? choices.FirstOrDefault(choice => choice.Check?.Available == true)
            ?? choices.FirstOrDefault(choice => choice.Check?.Available != false) ?? choices.FirstOrDefault();
        UpdateWalkCondition();
        return choices;
    }

    private void WalkChoiceChanged(object? sender, SelectionChangedEventArgs e) => UpdateWalkCondition();

    private void UpdateWalkCondition()
    {
        if (WalkChoices is null || WalkConditionText is null || WalkNextButton is null)
            return;
        var choice = WalkChoices.SelectedItem as WalkChoice;
        WalkNextButton.IsEnabled = choice is not null && choice.Check?.Available != false;
        WalkConditionText.Text = choice?.Check is { } check
            ? $"{check.Condition ?? "Переход"} · {DescribeAvailability(check.Available)}" : "";
    }

    private void RefreshWalkVariables()
    {
        WalkVariableList.ItemsSource = _walkValues.OrderBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => new WalkVariable(item.Key, item.Value)).ToArray();
    }

    private void WalkVariableSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (WalkVariableList.SelectedItem is not WalkVariable variable)
            return;
        WalkVariableName.Text = variable.Name;
        WalkVariableValue.Text = variable.Value;
    }

    private void SetWalkVariable(object? sender, RoutedEventArgs e)
    {
        var name = WalkVariableName.Text?.Trim() ?? "";
        if (!StoryWalkSimulation.IsName(name) || !StoryWalkSimulation.TryNormalize(WalkVariableValue.Text?.Trim() ?? "", out var value))
        {
            WalkVariableMessage.Text = "Введите имя и значение True, False или целое число.";
            return;
        }
        _walkValues = new Dictionary<string, string>(_walkValues, StringComparer.Ordinal) { [name] = value };
        if (_walkHistory.Count == 0)
            _walkInitialValues = _walkValues;
        WalkVariableMessage.Text = "";
        RefreshWalkVariables();
        RefreshWalkChoices();
    }
}
