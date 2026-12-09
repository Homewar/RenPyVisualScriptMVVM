using Avalonia.Controls;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorWindow : Window
{
    public GraphEditorWindow()
    {
        InitializeComponent();
        GraphEditorHost.CloseRequested += Close;
        DataContextChanged += (_, _) => Title =
            (DataContext as ViewModels.GraphEditorWindowViewModel)?.Title ?? "Graph Editor";
        Closing += (_, e) => e.Cancel |= GraphEditorHost.IsSaving;
        Closed += (_, _) => GraphEditorHost.Finish();
    }

    public void FocusLabel(string name, string path) => GraphEditorHost.FocusLabel(name, path);
}
