using Avalonia;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace RSMatrix.Desktop.Controls;

/// <summary>Colors a name in a TextBlock or an inline Run. Classic names fall back to the avatar color.</summary>
public sealed class NameColor : AvaloniaObject
{
    public static readonly AttachedProperty<Dictionary<string, string>?> OverridesProperty =
        AvaloniaProperty.RegisterAttached<NameColor, StyledElement, Dictionary<string, string>?>("Overrides", inherits: true);

    public static readonly AttachedProperty<string?> UserIdProperty =
        AvaloniaProperty.RegisterAttached<NameColor, StyledElement, string?>("UserId");

    public static readonly AttachedProperty<string?> AvatarUserIdProperty =
        AvaloniaProperty.RegisterAttached<NameColor, StyledElement, string?>("AvatarUserId");

    public static Dictionary<string, string>? GetOverrides(StyledElement element) => element.GetValue(OverridesProperty);
    public static void SetOverrides(StyledElement element, Dictionary<string, string>? value) => element.SetValue(OverridesProperty, value);
    public static string? GetUserId(StyledElement element) => element.GetValue(UserIdProperty);
    public static void SetUserId(StyledElement element, string? value) => element.SetValue(UserIdProperty, value);
    public static string? GetAvatarUserId(StyledElement element) => element.GetValue(AvatarUserIdProperty);
    public static void SetAvatarUserId(StyledElement element, string? value) => element.SetValue(AvatarUserIdProperty, value);

    static NameColor()
    {
        UserIdProperty.Changed.AddClassHandler<StyledElement>((element, _) => Update(element));
        AvatarUserIdProperty.Changed.AddClassHandler<StyledElement>((element, _) => Update(element));
        OverridesProperty.Changed.AddClassHandler<StyledElement>((element, _) =>
        {
            if (GetUserId(element) != null || GetAvatarUserId(element) != null)
                Update(element);
        });
    }

    private static void Update(StyledElement element)
    {
        var avatarId = GetAvatarUserId(element);
        var userId = GetUserId(element) ?? avatarId;
        if (userId != null && GetOverrides(element)?.GetValueOrDefault(userId) is { } color)
            element.SetValue(TextElement.ForegroundProperty, Brush.Parse(color));
        else if (avatarId != null)
            element.SetValue(TextElement.ForegroundProperty, new SolidColorBrush(AvatarView.GetColor(avatarId)));
        else
            element.ClearValue(TextElement.ForegroundProperty);
    }
}
