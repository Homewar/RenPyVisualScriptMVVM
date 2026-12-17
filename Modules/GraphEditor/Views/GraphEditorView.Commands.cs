using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorView
{
    private readonly List<Button> _commands = new();
    private int _commandIndex;

    private void CommandsOpened(object? sender, EventArgs e)
    {
        CommandQuery.Text = "";
        FilterCommands();
        Dispatcher.UIThread.Post(() =>
        {
            if (ViewOptionsButton.Flyout?.IsOpen == true)
                CommandQuery.Focus();
        }, DispatcherPriority.Input);
    }

    private void CommandQueryChanged(object? sender, TextChangedEventArgs e)
    {
        if (CommandRows is not null)
            FilterCommands();
    }

    private void FilterCommands()
    {
        var query = CommandQuery.Text?.Trim() ?? "";
        _commands.Clear();
        TextBlock? heading = null;
        foreach (var row in CommandRows.Children)
        {
            if (row is TextBlock title)
            {
                heading = title;
                title.IsVisible = false;
            }
            else if (row is Button command)
            {
                command.Classes.Remove("current");
                var name = AutomationProperties.GetName(command) ?? "";
                command.IsVisible = name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    heading?.Text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
                if (!command.IsVisible)
                    continue;
                if (heading is not null)
                    heading.IsVisible = true;
                if (command.IsEnabled)
                    _commands.Add(command);
            }
        }
        NoCommands.IsVisible = _commands.Count == 0;
        _commandIndex = -1;
        CommandScroll.Offset = default;
        if (query.Length > 0 && _commands.Count > 0)
            SelectCommand(0);
    }

    private void SelectCommand(int index)
    {
        if (_commandIndex >= 0)
            _commands[_commandIndex].Classes.Remove("current");
        _commandIndex = index;
        var command = _commands[index];
        command.Classes.Add("current");
        command.BringIntoView();
    }

    private void CommandKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            ViewOptionsButton.Flyout?.Hide();
            e.Handled = true;
            return;
        }
        if (!CommandQuery.IsFocused || _commands.Count == 0)
            return;
        if (e.Key is Key.Up or Key.Down)
        {
            var next = e.Key == Key.Up ? Math.Max(0, _commandIndex) - 1 : _commandIndex + 1;
            SelectCommand((next + _commands.Count) % _commands.Count);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _commandIndex >= 0)
        {
            var command = _commands[_commandIndex];
            e.Handled = true;
            if (command is ToggleButton toggle)
                toggle.IsChecked = toggle.IsChecked != true;
            command.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
    }
}
