using System.IO;
using System.Text;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RenPyVisualScriptMVVM.Modules.Editors.Models
{
    public sealed class TabItemModel : ObservableObject
    {
        private string _header;
        public string Header
        {
            get => _header;
            private set => SetProperty(ref _header, value);
        }

        private string _filePath;
        public string FilePath
        {
            get => _filePath;
            private set
            {
                if (SetProperty(ref _filePath, value))
                {
                    OnPropertyChanged(nameof(DisplayPath));
                    OnPropertyChanged(nameof(Extension));
                }
            }
        }

        public string DisplayPath => ProjectPath is { Length: > 0 } root ? Path.GetRelativePath(root, FilePath) : FilePath;
        public string Extension => Path.GetExtension(FilePath).ToLowerInvariant();

        private string _scriptText = string.Empty;
        private string _savedScriptText = string.Empty;
        private bool _hasSavedScriptText;
        private string? _sourceHash;
        private Encoding _sourceEncoding = new UTF8Encoding(false);
        internal event Action<string>? BufferEdited;
        public string ScriptText
        {
            get => _scriptText;
            set
            {
                if (!SetProperty(ref _scriptText, value))
                    return;

                if (!_hasSavedScriptText)
                {
                    _savedScriptText = value;
                    _hasSavedScriptText = true;
                }
                else
                    BufferEdited?.Invoke(FilePath);

                OnPropertyChanged(nameof(IsModified));
            }
        }

        private string _caretStatus = "Ln 1, Col 1";
        public string CaretStatus
        {
            get => _caretStatus;
            set => SetProperty(ref _caretStatus, value);
        }

        public bool IsModified => _hasSavedScriptText
            && !string.Equals(_scriptText, _savedScriptText, StringComparison.Ordinal);

        private int? _targetLine;
        public int? TargetLine
        {
            get => _targetLine;
            set => SetProperty(ref _targetLine, value);
        }

        private int _navigationRequestId;
        public int NavigationRequestId
        {
            get => _navigationRequestId;
            private set => SetProperty(ref _navigationRequestId, value);
        }

        private int _reloadRequestId;
        public int ReloadRequestId
        {
            get => _reloadRequestId;
            private set => SetProperty(ref _reloadRequestId, value);
        }

        private readonly HashSet<int> _breakpoints = new();

        private int _breakpointsVersion;
        public int BreakpointsVersion
        {
            get => _breakpointsVersion;
            private set => SetProperty(ref _breakpointsVersion, value);
        }

        private int? _activeBreakpointLine;
        public int? ActiveBreakpointLine
        {
            get => _activeBreakpointLine;
            private set => SetProperty(ref _activeBreakpointLine, value);
        }

        public string? ProjectPath { get; init; }
        public IRelayCommand CloseCommand { get; }
        public IRelayCommand FileSavedCommand { get; }

        public TabItemModel(string header, string filePath, Action<TabItemModel> closeAction, Action<TabItemModel>? fileSavedAction = null)
        {
            _header = header;
            _filePath = filePath;
            CloseCommand = new RelayCommand(() => closeAction(this));
            FileSavedCommand = new RelayCommand(() => fileSavedAction?.Invoke(this));
        }

        public void UpdateFileIdentity(string header, string filePath)
        {
            Header = header;
            FilePath = filePath;
        }

        public void RequestNavigation(int? line)
        {
            TargetLine = line;
            NavigationRequestId++;
        }

        public void RequestReload(int? line = null)
        {
            if (line.HasValue)
                TargetLine = line;

            ReloadRequestId++;
            NavigationRequestId++;
        }

        public void SetScriptTextFromFile(string text, byte[] bytes, Encoding encoding)
        {
            _sourceHash = ScriptDocument.ComputeHash(bytes);
            _sourceEncoding = encoding;
            _scriptText = text;
            _savedScriptText = text;
            _hasSavedScriptText = true;
            OnPropertyChanged(nameof(ScriptText));
            OnPropertyChanged(nameof(IsModified));
        }

        public void SaveToDisk(string? projectPath, string text)
        {
            if (_sourceHash is null || !File.Exists(FilePath) ||
                ScriptDocument.ComputeHash(File.ReadAllBytes(FilePath)) != _sourceHash)
                throw new IOException($"File changed on disk: {FilePath}");

            var bytes = _sourceEncoding.GetPreamble().Concat(_sourceEncoding.GetBytes(text)).ToArray();
            var relative = projectPath is null ? null : Path.GetRelativePath(projectPath, FilePath).Replace('\\', '/');
            if (relative?.StartsWith("game/", StringComparison.Ordinal) == true &&
                Path.GetExtension(relative).Equals(".rpy", StringComparison.OrdinalIgnoreCase))
                ScriptFileWriter.Apply(projectPath!, new[] { new ScriptPatch(relative, _sourceHash, bytes, _savedScriptText, text) });
            else
                File.WriteAllBytes(FilePath, bytes);
            _sourceHash = ScriptDocument.ComputeHash(bytes);
        }

        public void MarkSaved()
        {
            _savedScriptText = _scriptText;
            _hasSavedScriptText = true;
            OnPropertyChanged(nameof(IsModified));
        }

        public bool HasBreakpoint(int line) => _breakpoints.Contains(line);

        public IReadOnlyCollection<int> GetBreakpoints() => _breakpoints.OrderBy(line => line).ToArray();

        public void ToggleBreakpoint(int line)
        {
            if (line <= 0)
                return;

            if (_breakpoints.Contains(line))
            {
                _breakpoints.Remove(line);
                ActiveBreakpointLine = null;
            }
            else
            {
                _breakpoints.Clear();
                _breakpoints.Add(line);
                ActiveBreakpointLine = line;
            }

            BreakpointsVersion++;
        }
    }
}
