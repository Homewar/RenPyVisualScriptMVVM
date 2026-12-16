using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using RenPyVisualScriptMVVM.Modules.Editors.Models;

namespace RenPyVisualScriptMVVM.Modules.Editors.Services;

public enum ScriptSymbolKind { Label, Screen, Image, StoreValue, PythonFunction }
public enum ReferenceResolution { Resolved, Ambiguous, Missing, Dynamic, Optional }

public sealed record ScriptDeclaration(ScriptSymbolKind Kind, string Name, string Path, ScriptStatement Source, string? Store = null);
public sealed record ScriptReference(ScriptSymbolKind Kind, string Name, string Path, int Line, ReferenceResolution Resolution);

public sealed class ScriptSymbolIndex
{
    private const string Identifier = @"[\p{L}_][\p{L}\p{Nd}_]*";
    private static readonly Regex DeclarationPattern = new(
        $@"^(?<kind>screen|image|define|default|def)\s+(?<name>{Identifier}(?:(?:\s+|\.){Identifier})*)");
    private static readonly Regex ResourcePattern = new(
        $@"^(?:(?<screen>call|show|hide)\s+screen|(?<image>show|scene|hide))\s+(?<name>{Identifier})");

    private readonly ILookup<(ScriptSymbolKind Kind, string Name), ScriptDeclaration> _declarations;
    public IReadOnlyList<ScriptReference> References { get; }
    public IEnumerable<ScriptDeclaration> DuplicateLabels => _declarations
        .Where(group => group.Key.Kind == ScriptSymbolKind.Label && group.Count() > 1).SelectMany(group => group);

    public ScriptSymbolIndex(IEnumerable<ScriptDocument> documents, IReadOnlyList<StructureLinkItem> links)
    {
        var source = documents.ToArray();
        _declarations = source.SelectMany(Declare).ToLookup(symbol => (symbol.Kind, symbol.Name));
        var references = new List<ScriptReference>();
        foreach (var link in links)
        {
            if (link.Kind == "dynamic")
                references.Add(new ScriptReference(ScriptSymbolKind.Label, "", link.FileName, link.Line, ReferenceResolution.Dynamic));
            else if (link.Target.Length > 0 && link.Target != "(inline branch)")
                references.Add(Resolve(ScriptSymbolKind.Label, link.Target, link.FileName, link.Line));
        }
        foreach (var document in source)
        foreach (var statement in document.Statements)
        {
            var resource = ResourcePattern.Match(statement.Code);
            if (!resource.Success)
                continue;
            var image = resource.Groups["image"].Success;
            var name = resource.Groups["name"].Value;
            references.Add(Resolve(image ? ScriptSymbolKind.Image : ScriptSymbolKind.Screen,
                name, document.Path, statement.Line, optional: image));
        }
        References = references;
    }

    public IEnumerable<ScriptDeclaration> Find(ScriptSymbolKind kind, string name) => _declarations[(kind, name)];

    private ScriptReference Resolve(ScriptSymbolKind kind, string name, string path, int line, bool optional = false)
    {
        var count = Find(kind, name).Take(2).Count();
        var resolution = count switch
        {
            0 => optional ? ReferenceResolution.Optional : ReferenceResolution.Missing,
            1 => ReferenceResolution.Resolved,
            _ => ReferenceResolution.Ambiguous
        };
        return new ScriptReference(kind, name, path, line, resolution);
    }

    private static IEnumerable<ScriptDeclaration> Declare(ScriptDocument document)
    {
        string? owner = null;
        foreach (var statement in document.Statements)
        {
            if (document.GetLabel(statement) is { } rawLabel)
            {
                var name = rawLabel.StartsWith('.') ? owner + rawLabel : rawLabel;
                if (!rawLabel.StartsWith('.'))
                    owner = rawLabel.Split('.', 2)[0];
                yield return new ScriptDeclaration(ScriptSymbolKind.Label, name, document.Path, statement);
                continue;
            }

            var match = DeclarationPattern.Match(statement.Code);
            if (!match.Success)
                continue;
            var kind = match.Groups["kind"].Value switch
            {
                "screen" => ScriptSymbolKind.Screen,
                "image" => ScriptSymbolKind.Image,
                "def" => ScriptSymbolKind.PythonFunction,
                _ => ScriptSymbolKind.StoreValue
            };
            var nameValue = match.Groups["name"].Value;
            var nameWithoutAttributes = kind == ScriptSymbolKind.Image ? nameValue.Split(' ')[0] : nameValue;
            var store = kind == ScriptSymbolKind.StoreValue && nameValue.Contains('.') ? nameValue[..nameValue.LastIndexOf('.')] : null;
            yield return new ScriptDeclaration(kind, nameWithoutAttributes, document.Path, statement, store);
        }
    }
}
