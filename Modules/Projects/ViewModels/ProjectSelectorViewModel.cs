using CommunityToolkit.Mvvm.Input;
using RenPyVisualScriptMVVM.Core.Services;
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using RenPyVisualScriptMVVM.Modules.Shell.ViewModels;
using RenPyVisualScriptMVVM.Core.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.Settings.Services;

namespace RenPyVisualScriptMVVM.Modules.Projects.ViewModels;

public sealed class ProjectSelectorViewModel : BaseViewModel
{
    private readonly ISettingsService _settings;

    public ObservableCollection<ProjectInfo> Projects { get; } = new();

    private string _query = "";
    public string Query
    {
        get => _query;
        set
        {
            if (SetProperty(ref _query, value ?? ""))
                NotifyProjectResultsChanged();
        }
    }

    public ProjectInfo[] MatchingProjects => Projects.Where(project => string.IsNullOrWhiteSpace(Query) ||
        project.Name.Contains(Query.Trim(), StringComparison.OrdinalIgnoreCase) ||
        project.FolderPath.Contains(Query.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
    public bool NoMatchingProjects => MatchingProjects.Length == 0;

    private void NotifyProjectResultsChanged()
    {
        OnPropertyChanged(nameof(MatchingProjects));
        OnPropertyChanged(nameof(NoMatchingProjects));
    }

    private ProjectInfo? _selectedProject;
    public ProjectInfo? SelectedProject
    {
        get => _selectedProject;
        set
        {
            if (SetProperty(ref _selectedProject, value))
            {
                ((RelayCommand)RemoveCmd).NotifyCanExecuteChanged();
                ((RelayCommand)OkCmd).NotifyCanExecuteChanged();
            }
        }
    }

    public IRelayCommand RefreshCmd { get; }
    public IRelayCommand RemoveCmd { get; }
    public IRelayCommand OkCmd { get; }
    public IRelayCommand CancelCmd { get; }

    public event Action<bool?>? RequestClose;

    public ProjectSelectorViewModel(ISettingsService settings)
    {
        _settings = settings;

        Projects.CollectionChanged += (_, _) => NotifyProjectResultsChanged();
        SyncWithDisk();

        RefreshCmd = new RelayCommand(SyncWithDisk);
        RemoveCmd = new RelayCommand(RemoveSelected, () => SelectedProject != null);
        OkCmd = new RelayCommand(Ok, () => SelectedProject != null);
        CancelCmd = new RelayCommand(() => RequestClose?.Invoke(false));
    }

    private void RemoveSelected()
    {
        if (SelectedProject is not { } project)
            return;

        try
        {
            var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Project"));
            var folder = Path.GetFullPath(project.FolderPath);
            if (!string.Equals(Path.GetDirectoryName(folder), root, StringComparison.OrdinalIgnoreCase) ||
                File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Only project folders directly inside the workspace can be deleted.");
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine("Remove project error: " + ex);
            throw;
        }

        Projects.Remove(project);
        SelectedProject = MatchingProjects.FirstOrDefault();
    }

    private void Ok()
    {
        if (SelectedProject is null)
            return;

        _settings.Settings.ProjectName = SelectedProject.Name;
        _settings.Settings.ProjectPath = SelectedProject.FolderPath;
        _settings.Save();

        RequestClose?.Invoke(true);
    }

    private void SyncWithDisk()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "Project");
        if (!Directory.Exists(root))
            return;

        var dirs = Directory.GetDirectories(root)
                            .Select(Path.GetFileName)!
                            .OfType<string>()
                            .Where(name => !string.IsNullOrWhiteSpace(name))
                            .ToHashSet();

        foreach (var dir in dirs.Except(Projects.Select(p => p.Name)))
        {
            Projects.Add(new ProjectInfo
            {
                Name = dir,
                FolderPath = Path.Combine(root, dir)
            });
        }

        for (int i = Projects.Count - 1; i >= 0; i--)
            if (!dirs.Contains(Projects[i].Name))
                Projects.RemoveAt(i);
    }
}
