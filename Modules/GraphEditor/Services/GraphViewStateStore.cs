using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal static class GraphViewStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static GraphViewState Load(string? projectPath)
    {
        return Load(projectPath, out _);
    }

    internal static GraphViewState Load(string? projectPath, out string? revision)
    {
        var bytes = string.IsNullOrWhiteSpace(projectPath) ? null : ReadBytes(projectPath);
        revision = bytes is null ? null : ScriptDocument.ComputeHash(bytes);
        return Decode(projectPath, bytes);
    }

    internal static GraphViewState Decode(string? projectPath, byte[]? bytes)
    {
        if (bytes is null)
            return new GraphViewState();
        try
        {
            return Deserialize(bytes);
        }
        catch (JsonException)
        {
            try
            {
                return Deserialize(ReadBytes(projectPath!, backup: true) ?? throw new FileNotFoundException());
            }
            catch (Exception error) when (error is IOException or JsonException)
            {
                return new GraphViewState();
            }
        }
    }

    private static GraphViewState Deserialize(byte[] json)
    {
        var content = json.AsSpan();
        if (content.StartsWith(Encoding.UTF8.Preamble))
            content = content[Encoding.UTF8.Preamble.Length..];
        var state = JsonSerializer.Deserialize<GraphViewState>(content, JsonOptions);
        if (state is null || state.Version < 1 || state.Regions is null || state.NodePositions is null || state.Notes is null || state.Routes is null)
            throw new JsonException("Incomplete graph metadata.");
        return state;
    }

    internal static byte[] Serialize(GraphViewState state)
    {
        if (state.Version > GraphViewState.CurrentVersion)
            throw new IOException("Graph metadata was created by a newer version of the editor.");
        state.Version = GraphViewState.CurrentVersion;
        return JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
    }

    internal static GraphViewState ReadForWrite(string root, byte[]? bytes, out bool recovered)
    {
        recovered = false;
        if (bytes is null)
            return new GraphViewState();
        try { return Deserialize(bytes); }
        catch (JsonException)
        {
            recovered = true;
            try { return Deserialize(ReadBytes(root, backup: true) ?? throw new FileNotFoundException()); }
            catch (Exception error) when (error is FileNotFoundException or JsonException)
            {
                throw new IOException("Повреждены метаданные графа. Сохранение требует исправной резервной копии.", error);
            }
        }
    }

    internal static byte[]? ReadBytes(string root, bool backup = false)
    {
        var path = ScriptFileWriter.ResolveGraphMetadata(root, backup);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    internal static Guid[] ReadFoldedSections(string root)
    {
        var path = ScriptFileWriter.ResolveMetadata(root, ScriptFileWriter.GraphFoldedSectionsPath);
        return File.Exists(path) ? JsonSerializer.Deserialize<Guid[]>(File.ReadAllBytes(path)) ?? [] : [];
    }

    internal static void SetSectionFolded(string root, Guid id, bool folded)
    {
        const string relative = ScriptFileWriter.GraphFoldedSectionsPath;
        var path = ScriptFileWriter.ResolveMetadata(root, relative);
        var previous = File.Exists(path) ? File.ReadAllBytes(path) : null;
        var ids = previous is null ? new HashSet<Guid>() : (JsonSerializer.Deserialize<Guid[]>(previous) ?? []).ToHashSet();
        if (folded ? !ids.Add(id) : !ids.Remove(id))
            return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(ids.Order().ToArray());
        ScriptFileWriter.ApplyGraph(root, [new ScriptPatch(relative,
            previous is null ? null : ScriptDocument.ComputeHash(previous), bytes, "", "")], null);
    }
}
