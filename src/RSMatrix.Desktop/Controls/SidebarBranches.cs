using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace RSMatrix.Desktop.Controls;

/// <summary>Draws the part of the subspace tree alongside one room list row.</summary>
public sealed class SidebarBranches : Control
{
    private const double Indent = 16;
    // Keep room names visible even in deeply nested spaces on a narrow sidebar.
    private const int MaxColumns = 4;

    public static readonly StyledProperty<int> DepthProperty =
        AvaloniaProperty.Register<SidebarBranches, int>(nameof(Depth));
    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<SidebarBranches, IBrush?>(nameof(Stroke));

    static SidebarBranches()
    {
        AffectsMeasure<SidebarBranches>(DepthProperty);
        AffectsRender<SidebarBranches>(DepthProperty, StrokeProperty);
    }

    public int Depth
    {
        get => GetValue(DepthProperty);
        set => SetValue(DepthProperty, value);
    }

    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(Math.Min(Depth, MaxColumns) * Indent, 0);

    public override void Render(DrawingContext context)
    {
        if (Depth == 0 || Stroke == null)
            return;
        var pen = new Pen(Stroke, 1);
        for (var i = 0; i < Math.Min(Depth, MaxColumns); i++)
        {
            var x = i * Indent + 13.5;
            context.DrawLine(pen, new Point(x, 0), new Point(x, Bounds.Height));
        }
    }
}
