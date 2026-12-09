using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Input;
using Avalonia.Interactivity;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorView
{
    private sealed record WalkChoice(Edge Edge, StoryWalkSimulation.Result? Check)
    {
        public override string ToString()
        {
            var caption = Controls.GraphCanvas.GetTransitionCaption(Edge);
            return Check is null ? caption : $"{caption} · {DescribeAvailability(Check.Available)}";
        }
    }

    private sealed record WalkFrame(Edge Edge, Dictionary<string, string> Before);
    private readonly Stack<WalkFrame> _walkHistory = new();
    private Node? _walkNode;
    private Node? _walkStart;

    private void OpenWalk(object? sender, RoutedEventArgs e)
    {
        ViewOptionsButton.Flyout?.Hide();
        CloseScenePreview(this, e);
        _walkHistory.Clear();
        _walkInitialValues = InitialWalkValues();
        ResetWalkValues();
        if (GraphCanvas.SelectedNode is null)
            GraphCanvas.FocusEntryPoint();
        WalkPanel.IsVisible = true;
        _walkStart = GraphCanvas.SelectedNode;
        RefreshWalkScenarios();
        WalkScenarioMessage.Text = "";
        SetWalkNode(_walkStart);
    }

    private void CloseWalk(object? sender, RoutedEventArgs e)
    {
        WalkPanel.IsVisible = false;
        _walkHistory.Clear();
        _walkNode = null;
        _walkStart = null;
        GraphCanvas.HighlightWalk([]);
    }

    private void WalkChoiceTapped(object? sender, TappedEventArgs e) => WalkNext(sender, e);

    private void WalkNext(object? sender, RoutedEventArgs e)
    {
        if (_walkNode is not { } current || WalkChoices.SelectedItem is not WalkChoice choice ||
            choice.Edge.Start != current || !GraphCanvas.Edges.Contains(choice.Edge))
            return;
        if (choice.Check?.Available == false)
            return;
        _walkHistory.Push(new WalkFrame(choice.Edge, _walkValues));
        _walkValues = AfterChoice(choice.Check, _walkValues);
        SetWalkNode(choice.Edge.End);
    }

    private void WalkBack(object? sender, RoutedEventArgs e)
    {
        if (_walkHistory.TryPop(out var previous))
        {
            _walkValues = previous.Before;
            SetWalkNode(previous.Edge.Start);
        }
    }

    private static GraphWalkPoint WalkPoint(Node node) => new(node.NodeId, node.ConnectorKey);

    private void RefreshWalkScenarios() => WalkScenarioPicker.ItemsSource = GraphCanvas.WalkScenarios.ToArray();

    private void RestartWalk(object? sender, RoutedEventArgs e)
    {
        _walkHistory.Clear();
        ResetWalkValues();
        WalkScenarioMessage.Text = "";
        SetWalkNode(_walkStart);
    }

    private void SaveWalkScenario(object? sender, RoutedEventArgs e)
    {
        var name = WalkScenarioName.Text?.Trim();
        if (string.IsNullOrEmpty(name) || _walkStart is null)
        {
            WalkScenarioMessage.Text = "Выберите старт и введите название маршрута.";
            return;
        }

        var scenario = new GraphWalkScenario(name, WalkPoint(_walkStart), _walkHistory.Reverse()
            .Select(frame => new GraphWalkStep(WalkPoint(frame.Edge.End), frame.Edge.SourceLink?.Kind,
                Controls.GraphCanvas.GetTransitionCaption(frame.Edge), frame.Before, frame.Edge.SourceLink?.TransferKind)).ToArray(),
            _walkInitialValues);
        if (_saving)
            return;
        GraphCanvas.BeginRegionEdit();
        var previous = GraphCanvas.WalkScenarios.FindIndex(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (previous >= 0)
            GraphCanvas.WalkScenarios[previous] = scenario;
        else
            GraphCanvas.WalkScenarios.Add(scenario);
        RefreshWalkScenarios();
        WalkScenarioPicker.SelectedItem = scenario;
        WalkScenarioMessage.Text = "Маршрут сохранён.";
        GraphCanvas.NotifyGraphChanged();
    }

    private void DeleteWalkScenario(object? sender, RoutedEventArgs e)
    {
        if (_saving || WalkScenarioPicker.SelectedItem is not GraphWalkScenario scenario)
            return;
        GraphCanvas.BeginRegionEdit();
        GraphCanvas.WalkScenarios.Remove(scenario);
        RefreshWalkScenarios();
        WalkScenarioMessage.Text = "";
        GraphCanvas.NotifyGraphChanged();
    }

    private void ReplayWalkScenario(object? sender, RoutedEventArgs e)
    {
        if (WalkScenarioPicker.SelectedItem is not GraphWalkScenario scenario)
            return;

        static bool Matches(Node node, GraphWalkPoint point) => point.ConnectorKey is { } key
            ? node.ConnectorKey == key : node.NodeId == point.NodeId;
        var starts = GraphCanvas.Nodes.Where(node => Matches(node, scenario.Start)).Take(2).ToArray();
        if (starts.Length != 1)
        {
            WalkScenarioMessage.Text = "Стартовая карточка маршрута изменилась или удалена.";
            return;
        }

        var outgoing = GraphCanvas.Edges.ToLookup(edge => edge.Start);
        var current = starts[0];
        var path = new List<WalkFrame>();
        static Dictionary<string, string> ReadInputs(Dictionary<string, string> inputs) =>
            inputs.Where(item => StoryWalkSimulation.IsName(item.Key) &&
                StoryWalkSimulation.TryNormalize(item.Value, out _)).ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

        var initial = scenario.InitialInputs is { } startInputs ? ReadInputs(startInputs) : InitialWalkValues();
        var values = initial;
        foreach (var step in scenario.Steps)
        {
            var choices = step?.Target is { } target ? outgoing[current].Where(edge => Matches(edge.End, target) &&
                edge.SourceLink?.Kind == step.Kind &&
                (step.TransferKind is null || edge.SourceLink?.TransferKind == step.TransferKind)).ToArray() : [];
            if (choices.Length > 1)
                choices = choices.Where(edge => Controls.GraphCanvas.GetTransitionCaption(edge) == step!.Description ||
                    edge.SourceLink?.Kind == "branch" && edge.SourceLink.Description.Replace(" · jump", "").Replace(" · call", "") == step!.Description).ToArray();
            if (choices.Length != 1)
            {
                WalkScenarioMessage.Text = $"Переход {path.Count + 1} маршрута изменился или неоднозначен.";
                return;
            }
            if (step!.Inputs is { } inputs)
                values = ReadInputs(inputs);
            var check = CheckWalkEdge(choices[0], values, path.LastOrDefault()?.Edge.Start);
            if (check?.Available == false)
            {
                WalkScenarioMessage.Text = $"Условие перехода {path.Count + 1} не выполняется.";
                return;
            }
            path.Add(new WalkFrame(choices[0], values));
            values = AfterChoice(check, values);
            current = choices[0].End;
        }

        if (path.Any(frame => !GraphCanvas.IsStoryNodeShown(frame.Edge.Start) || !GraphCanvas.IsStoryNodeShown(frame.Edge.End)) ||
            !GraphCanvas.IsStoryNodeShown(current))
        {
            ClearGraphIsolation(this, e);
            if (path.Any(frame => !GraphCanvas.IsStoryNodeShown(frame.Edge.Start) || !GraphCanvas.IsStoryNodeShown(frame.Edge.End)) ||
                !GraphCanvas.IsStoryNodeShown(current))
                TechnicalItemsToggle.IsChecked = true;
        }

        _walkStart = starts[0];
        _walkHistory.Clear();
        foreach (var frame in path)
            _walkHistory.Push(frame);
        _walkInitialValues = initial;
        _walkValues = values;
        WalkScenarioName.Text = scenario.Name;
        WalkScenarioMessage.Text = "";
        SetWalkNode(current);
    }

    private void SetWalkNode(Node? node)
    {
        _walkNode = node;
        GraphCanvas.HighlightWalk(_walkHistory.Select(frame => frame.Edge));
        if (node is not null)
        {
            GraphCanvas.SelectedNode = node;
            GraphCanvas.FocusWorldPoint(node.Position);
        }
        var choices = RefreshWalkChoices();
        WalkLocation.Text = node is null ? "Выберите стартовый узел" :
            $"{node.Title} · шаг {_walkHistory.Count + 1}" + (choices.Length == 0 ? "\nНет видимых исходящих связей" : "");
        WalkTrailList.ItemsSource = _walkHistory.Reverse().Select((frame, index) =>
            $"{index + 1}. {Controls.GraphCanvas.GetTransitionCaption(frame.Edge)}").ToArray();
        WalkBackButton.IsEnabled = _walkHistory.Count > 0;
        RefreshWalkVariables();
    }
}
