using Avalonia.Media;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class UserColorTests
{
    [Test]
    [Arguments(AppTheme.Dark, AppTheme.LightGrey)]
    [Arguments(AppTheme.WarmGrey, AppTheme.Dark)]
    [Arguments(AppTheme.Light, AppTheme.Light)]
    [Arguments(AppTheme.WarmGrey, AppTheme.WarmGrey)]
    public async Task Previews_The_Configured_Themes_Once_Each(AppTheme light, AppTheme dark)
    {
        var appearance = new AppearanceSettings { WhenSystemIsLight = light, WhenSystemIsDark = dark };
        var dialog = new UserColorViewModel("Maya", null, appearance, _ => { }, () => { });

        await Assert.That(dialog.Previews.Select(t => t.Value).ToArray()).IsEquivalentTo(new[] { light, dark }.Distinct().ToArray());
        await Assert.That(dialog.Previews[0].Value).IsEqualTo(light);
    }

    [Test]
    public async Task Swatches_Clear_Three_To_One_On_The_Lightest_Dark_And_Darkest_Light_Surfaces()
    {
        var dialog = new UserColorViewModel("Maya", null, new(), _ => { }, () => { });
        foreach (var swatch in dialog.Swatches)
        {
            await Assert.That(UserColorViewModel.ContrastRatio(swatch.Color, Color.Parse("#323031"))).IsGreaterThan(3);
            await Assert.That(UserColorViewModel.ContrastRatio(swatch.Color, Color.Parse("#DFDDDB"))).IsGreaterThan(3);
        }
    }

    [Test]
    public async Task Picking_A_Swatch_And_Then_A_Custom_Color_Only_Saves_The_Final_Choice()
    {
        string? saved = null;
        var closed = false;
        var dialog = new UserColorViewModel("Maya", "#234567", new(), color => saved = color, () => closed = true);
        await Assert.That(dialog.SelectedColor).IsEqualTo(Color.Parse("#234567"));
        var swatch = dialog.Swatches[0];
        dialog.SelectColorCommand.Execute(swatch);
        await Assert.That(swatch.IsSelected).IsTrue();
        dialog.SelectedColor = Color.Parse("#06C8FD");
        await Assert.That(swatch.IsSelected).IsFalse();
        await Assert.That(saved).IsNull();
        dialog.ApplyCommand.Execute(null);
        await Assert.That(saved).IsEqualTo("#06C8FD");
        await Assert.That(closed).IsTrue();
    }
}
