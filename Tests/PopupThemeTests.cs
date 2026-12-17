using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Views;
using Xunit;

namespace GraphSync.Tests;

public class PopupThemeTests
{
    [AvaloniaFact]
    public void SearchListAndCommandPaletteUseWorkbenchColors()
    {
        var view = new GraphEditorView();
        var window = new Window { Content = view, Width = 1050, Height = 670 };
        window.Show();
        try
        {
            view.FindControl<Button>("GraphSearchButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var initial = window.CaptureRenderedFrame();
            var combo = view.FindControl<ComboBox>("GraphSearchMode")!;
            combo.IsDropDownOpen = true;
            var selected = (ComboBoxItem)combo.Items[0]!;
            Render(selected, "drop");
            var border = selected.GetVisualAncestors().OfType<Border>().Single(b => b.Name == "PopupBorder");
            Assert.Equal(view.FindResource("WorkbenchPopup"), border.Background);
            var presenter = selected.GetVisualDescendants().OfType<ContentPresenter>().First();
            Assert.Equal(view.FindResource("WorkbenchSelection"), presenter.Background);
            Assert.Equal(view.FindResource("WorkbenchAccent"), presenter.Foreground);
            combo.IsDropDownOpen = false;

            var options = view.FindControl<Button>("ViewOptionsButton")!;
            var flyout = Assert.IsType<Flyout>(options.Flyout);
            options.Focus();
            window.KeyPressQwerty(PhysicalKey.P, RawInputModifiers.Control | RawInputModifiers.Shift);
            Assert.True(flyout.IsOpen);
            var menu = view.FindControl<Button>("FileLayoutButton")!;
            Render(menu, "tools");
            var query = view.FindControl<TextBox>("CommandQuery")!;
            Assert.True(query.IsFocused);
            window.KeyTextInput("привязка к");
            Render(menu, "filtered");
            Assert.False(menu.IsVisible);
            var snap = view.FindControl<ToggleButton>("SnapGridToggle")!;
            Assert.True(snap.IsVisible);
            Assert.Equal(view.FindResource("WorkbenchSelection"),
                snap.GetVisualDescendants().OfType<ContentPresenter>().First().Background);
            window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            Assert.Contains("current", view.FindControl<ToggleButton>("SnapItemsToggle")!.Classes);
            window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.True(snap.IsChecked);
            query.Text = "несуществующая команда";
            Dispatcher.UIThread.RunJobs();
            Assert.True(view.FindControl<TextBlock>("NoCommands")!.IsVisible);
            flyout.Hide();
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void SubmenuKeepsDarkSurfaceAndReadableHeader()
    {
        var view = new GraphEditorView();
        var window = new Window { Content = view, Width = 800, Height = 450 };
        window.Show();
        var child = new MenuItem { Header = "Заметка" };
        var item = new MenuItem { Header = "Добавить", ItemsSource = new[] { child } };
        var context = new ContextMenu { ItemsSource = new[] { item, new MenuItem { Header = "Свойства" } } };
        try
        {
            context.Open(view);
            Render(item, "context");
            item.IsSubMenuOpen = true;
            Render(child, "submenu");
            var header = item.GetVisualDescendants().OfType<ContentPresenter>().First(p => p.Name == "PART_HeaderPresenter");
            Assert.Equal(view.FindResource("WorkbenchText"), header.Foreground);
            Assert.Equal(view.FindResource("WorkbenchText"), child.Foreground);
            var surface = child.GetVisualAncestors().OfType<Border>().First(b => b.Background != null);
            Assert.Equal(view.FindResource("WorkbenchPopup"), surface.Background);
        }
        finally
        {
            context.Close();
            window.Close();
        }
    }

    private static void Render(Control child, string name)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = TopLevel.GetTopLevel(child)!.CaptureRenderedFrame();
        if (Environment.GetEnvironmentVariable("POPUP_CHECK") is { } folder)
            frame!.Save(Path.Combine(folder, name + ".png"));
    }
}
