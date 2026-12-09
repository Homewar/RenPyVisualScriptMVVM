using Avalonia.Controls;
using RenPyVisualScriptMVVM.Modules.Projects.ViewModels;

namespace RenPyVisualScriptMVVM.Modules.Projects.Views;

public partial class ProjectSelector : Window
{
    private ProjectSelectorViewModel? _vm;

    public ProjectSelector()
    {
        InitializeComponent();

        DataContextChanged += (_, _) => WireViewModel();
        Opened += (_, _) => WireViewModel();
    }

    private void WireViewModel()
    {
        if (_vm is not null)
            _vm.RequestClose -= OnRequestClose;

        _vm = DataContext as ProjectSelectorViewModel;
        if (_vm is not null)
            _vm.RequestClose += OnRequestClose;
    }

    private void OnRequestClose(bool? dialogResult) => Close(dialogResult);
    private async void DeleteProject_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_vm?.SelectedProject is not { } project)
            return;
        var dialogs = new RenPyVisualScriptMVVM.Modules.Editors.Services.EditorDialogService();
        if (!await dialogs.ShowConfirmDialogAsync(this, "Delete project",
            $"Permanently delete '{project.Name}'?{System.Environment.NewLine}{project.FolderPath}", "Delete"))
            return;
        if (_vm.SelectedProject != project)
            return;
        try { _vm.RemoveCmd.Execute(null); }
        catch (System.Exception error) { await dialogs.ShowMessageAsync(this, "Delete project", error.Message); }
    }
}
