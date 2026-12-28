using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace RSMatrix.Desktop.Controls;

public sealed class TypingDots : Control
{
    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<TypingDots, IBrush?>(nameof(Fill));
    public static readonly StyledProperty<double> ProgressProperty =
        AvaloniaProperty.Register<TypingDots, double>(nameof(Progress));

    static TypingDots() => AffectsRender<TypingDots>(FillProperty, ProgressProperty);

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public double Progress
    {
        get => GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(18, 8);

    public override void Render(DrawingContext context)
    {
        for (var i = 0; i < 3; i++)
        {
            // Stagger three smooth pulses, leaving the end of the cycle at rest.
            var phase = Math.Clamp((Progress - i * 0.14) / 0.46, 0, 1);
            var lift = (1 - Math.Cos(phase * Math.Tau)) / 2;
            using (context.PushOpacity(0.4 + 0.6 * lift))
                context.DrawEllipse(Fill, null, new Point(2 + i * 7, 5 - 2 * lift), 2, 2);
        }
    }
}
