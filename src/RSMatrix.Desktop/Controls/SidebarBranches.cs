using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace RSMatrix.Desktop.Controls;

/// <summary>Draws the part of the subspace tree alongside one room list row.</summary>
public sealed class SidebarBranches : Control
{
    private const double Indent = 14;
    // Keep room names visible even in deeply nested spaces on a narrow sidebar.
    private const int MaxColumns = 4;

    public static readonly StyledProperty<string> BranchesProperty =
        AvaloniaProperty.Register<SidebarBranches, string>(nameof(Branches), "");
    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<SidebarBranches, IBrush?>(nameof(Stroke));

    static SidebarBranches()
    {
        AffectsMeasure<SidebarBranches>(BranchesProperty);
        AffectsRender<SidebarBranches>(BranchesProperty, StrokeProperty);
    }

    public string Branches
    {
        get => GetValue(BranchesProperty);
        set => SetValue(BranchesProperty, value);
    }

    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(Math.Min(Branches.Length, MaxColumns) * Indent, 0);

    public override void Render(DrawingContext context)
    {
        if (Branches.Length == 0 || Stroke == null)
            return;
        var pen = new Pen(Stroke, 1.5);
        var middle = Bounds.Height / 2;
        var columns = Branches.AsSpan(Math.Max(0, Branches.Length - MaxColumns));
        for (var i = 0; i < columns.Length; i++)
        {
            var branch = columns[i];
            if (branch == ' ')
                continue;
            var x = i * Indent + 6;
            context.DrawLine(pen, new Point(x, 0), new Point(x, branch == '└' ? middle : Bounds.Height));
            if (branch != '│')
                context.DrawLine(pen, new Point(x, middle), new Point(x + 7, middle));
        }
    }
}
