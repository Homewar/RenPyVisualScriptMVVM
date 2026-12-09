using System.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;

namespace RenPyVisualScriptMVVM.Modules.Editors.Controls;

internal sealed class GuardedSelectionLayer : Control
{
    private readonly TextView _textView;
    private readonly Control _selectionLayer;

    private GuardedSelectionLayer(TextArea textArea, Control selectionLayer)
    {
        _textView = textArea.TextView;
        _selectionLayer = selectionLayer;
        Focusable = false;
        IsHitTestVisible = false;

        _textView.VisualLinesChanged += (_, _) => InvalidateVisual();
        _textView.ScrollOffsetChanged += (_, _) => InvalidateVisual();
        textArea.SelectionChanged += (_, _) => InvalidateVisual();
    }

    public static void Install(TextArea textArea)
    {
        // AvaloniaEdit 11.3 renders its internal selection layer even when Redraw has invalidated the lines.
        var textView = textArea.TextView;
        var selectionLayer = textView.Layers.FirstOrDefault(layer =>
            layer.GetType().FullName == "AvaloniaEdit.Editing.SelectionLayer");
        if (selectionLayer is null)
            return;

        textView.Layers.Remove(selectionLayer);
        textView.InsertLayer(new GuardedSelectionLayer(textArea, selectionLayer),
            KnownLayer.Selection, LayerInsertionPosition.Replace);
    }

    public override void Render(DrawingContext context)
    {
        if (_textView.VisualLinesValid)
            _selectionLayer.Render(context);
    }
}
