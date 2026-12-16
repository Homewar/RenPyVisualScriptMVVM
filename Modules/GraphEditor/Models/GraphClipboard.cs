using System;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

internal sealed record GraphClipboard(int Version, GraphClipboardCard[] Cards, GraphClipboardLink[] Links,
    GraphClipboardSection? Section)
{
    public const int CurrentVersion = 1;
    public const string Format = "RenPyVisualScriptMVVM.GraphSelection.v1";
}

internal sealed record GraphClipboardCard(Guid Id, string Name, string Path, Guid? SectionId, int Line,
    string Code, bool Python, string? Following, double X, double Y, double Width, double Height,
    string[] Tags, GraphClipboardMenu[] Menus, GraphClipboardPythonLink[] PythonLinks);

internal sealed record GraphClipboardLink(Guid Source, string Target, string Kind, string? Transfer);
internal sealed record GraphClipboardMenu(string Name, double X, double Y, double Width, double Height);
internal sealed record GraphClipboardPythonLink(int Line, string Target, string Transfer);
internal sealed record GraphClipboardSection(string Path, string Color, double Width, double Height,
    double MinimumWidth, double MinimumHeight);
