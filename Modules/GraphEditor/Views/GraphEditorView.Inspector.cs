using System;
using System.IO;
using System.Linq;
using Avalonia.Input;
using Avalonia.Interactivity;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;
using Splat;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorView
{
    private Node? _tagInspectorNode;
    private string[]? _inspectedTags;
    private Edge? _transitionInspectorEdge;
    private string? _inspectedComment;

    private void UpdateTagInspector(Node? node)
    {
        SceneTagsPanel.IsVisible = node is not null;
        if (_tagInspectorNode == node && _inspectedTags == node?.Tags)
            return;
        _tagInspectorNode = node;
        _inspectedTags = node?.Tags;
        SceneTagsText.Text = node is null ? "" : string.Join(", ", node.Tags);
    }

    private void ApplySceneTags(object? sender, RoutedEventArgs e)
    {
        if (!_saving && _tagInspectorNode is { } node &&
            !GraphCanvas.SetSceneTags(node, (SceneTagsText.Text ?? "").Split(',')))
            SceneTagsText.Text = string.Join(", ", node.Tags);
    }

    private void SceneTagsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        ApplySceneTags(sender, e);
        e.Handled = true;
    }

    private void UpdateTransitionInspector()
    {
        var edge = GraphCanvas.SelectedEdge;
        SceneInspectorContent.IsVisible = edge is null;
        TransitionInspectorContent.IsVisible = edge is not null;
        if (edge is null)
        {
            _transitionInspectorEdge = null;
            _inspectedComment = null;
            return;
        }

        TransitionInspectorTitle.Text = $"{edge.Start.Title} → {edge.End.Title}";
        var link = edge.SourceLink;
        var kind = link?.Kind switch
        {
            "menu" => "Вариант выбора",
            "fallthrough" => "Неявное продолжение",
            "dynamic" => "Динамический переход",
            "branch" => "Условная ветка",
            _ => link?.TransferKind ?? "Связь графа"
        };
        if (link is { Kind: "branch", TransferKind: { } transfer })
            kind += $" · {transfer}";
        if ((edge.Start.TargetDocumentId ?? edge.Start.SourceDocumentId) is { } sourceId &&
            (edge.End.TargetDocumentId ?? edge.End.SourceDocumentId) is { } targetId && sourceId != targetId)
            kind += " · между файлами";
        TransitionInspectorKind.Text = kind;
        TransitionInspectorLocation.Text = link is null ? "" : $"{link.FileName}:{link.Line}";
        TransitionInspectorCondition.Text = DescribeTransitionCondition(edge);
        OpenTransitionCodeButton.IsEnabled = link is { Line: > 0 } && _subscribedViewModel?.ProjectPath is not null;
        RetargetTransitionButton.IsEnabled = DetachTransitionButton.IsEnabled = Controls.GraphCanvas.CanEditEdgeSource(edge);

        var canAnnotate = GraphCanvas.CanAnnotateTransition(edge);
        TransitionCommentText.IsEnabled = canAnnotate;
        ApplyTransitionCommentButton.IsEnabled = canAnnotate;
        TransitionInspectorMessage.Text = canAnnotate ? "" : "Переход совпадает с другим вариантом. Комментарий требует однозначной связи.";
        var comment = GraphCanvas.TransitionComment(edge);
        if (_transitionInspectorEdge != edge || _inspectedComment != comment)
            TransitionCommentText.Text = comment;
        _transitionInspectorEdge = edge;
        _inspectedComment = comment;
    }

    private string DescribeTransitionCondition(Edge edge)
    {
        if (edge.SourceLink is not { } link ||
            _subscribedViewModel?.Snapshot?.Documents.FirstOrDefault(document => document.Path == link.FileName) is not { } document)
            return "";
        if (link.Kind == "menu")
        {
            var choice = document.Statements.FirstOrDefault(statement => statement.Line == link.Line)?.Code;
            var separator = choice?.IndexOf(" if ", StringComparison.Ordinal) ?? -1;
            return separator >= 0 ? $"{link.Description} · {choice![(separator + 1)..].TrimEnd(':')}" : link.Description;
        }
        if (link.Kind == "branch" && edge.Start.SourceStartLine > 0)
            return StoryWalkSimulation.Evaluate(document, edge.Start.SourceStartLine, link.Line,
                new System.Collections.Generic.Dictionary<string, string>()).Condition ?? link.Description;
        return "";
    }

    private void ApplyTransitionComment(object? sender, RoutedEventArgs e)
    {
        if (!_saving && _transitionInspectorEdge is { } edge &&
            !GraphCanvas.SetTransitionComment(edge, TransitionCommentText.Text ?? ""))
            TransitionCommentText.Text = GraphCanvas.TransitionComment(edge);
    }

    private void FocusTransitionSource(object? sender, RoutedEventArgs e)
    {
        if (GraphCanvas.SelectedEdge is { } edge)
            NavigateToGraphNode(edge.Start);
    }

    private void FocusTransitionTarget(object? sender, RoutedEventArgs e)
    {
        if (GraphCanvas.SelectedEdge is { } edge)
            NavigateToGraphNode(edge.End);
    }

    private void OpenTransitionCode(object? sender, RoutedEventArgs e)
    {
        if (GraphCanvas.SelectedEdge?.SourceLink is { Line: > 0 } link &&
            _subscribedViewModel?.ProjectPath is { } root &&
            Locator.Current.GetService<IEditorNavigationService>() is { } navigation)
        {
            navigation.NavigateTo(Path.Combine(root, link.FileName), link.Line);
            GraphCanvas.ActivateScriptEditor();
        }
    }
}
