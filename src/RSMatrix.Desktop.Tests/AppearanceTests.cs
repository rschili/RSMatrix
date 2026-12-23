using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.Tests;

public class AppearanceTests
{
    [Test]
    [Arguments("Light", AppTheme.Light, AppTheme.Light)]
    [Arguments("Dark", AppTheme.Dark, AppTheme.Dark)]
    [Arguments("System", AppTheme.Light, AppTheme.WarmGrey)]
    public async Task Migrates_The_Previous_Theme_Choice(string theme, AppTheme light, AppTheme dark)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var data = new LocalData(directory.FullName);
            var path = Path.Combine(directory.FullName, "settings.json");
            File.WriteAllText(path, $$"""{ "Appearance": { "Theme": "{{theme}}" } }""");
            var settings = data.LoadSettings();
            await Assert.That(settings.Appearance.WhenSystemIsLight).IsEqualTo(light);
            await Assert.That(settings.Appearance.WhenSystemIsDark).IsEqualTo(dark);
            data.SaveSettings(settings);
            await Assert.That(File.ReadAllText(path)).DoesNotContain("\"Theme\"");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Unknown_Themes_And_Invalid_Name_Colors_Leave_The_Other_Choices_Alone()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var data = new LocalData(directory.FullName);
            File.WriteAllText(Path.Combine(directory.FullName, "settings.json"), """
                {
                  "Appearance": { "WhenSystemIsLight": "LightGrey", "WhenSystemIsDark": "Unknown" },
                  "UserColors": {
                    "@alice:example.org": { "Light": "#036861", "Dark": "#76DACA" },
                    "@bob:example.org": "#FFFFZZ",
                    "@dave:example.org": "#3A8C2D",
                    "@carol:example.org": null
                  }
                }
                """);
            var settings = data.LoadSettings();
            data.SaveSettings(settings);
            var saved = data.LoadSettings();
            await Assert.That(saved.Appearance.WhenSystemIsLight).IsEqualTo(AppTheme.LightGrey);
            await Assert.That(saved.Appearance.WhenSystemIsDark).IsEqualTo(AppTheme.WarmGrey);
            await Assert.That(saved.UserColors.Count).IsEqualTo(2);
            await Assert.That(saved.UserColors["@alice:example.org"]).IsEqualTo("#036861");
            await Assert.That(saved.UserColors["@dave:example.org"]).IsEqualTo("#3A8C2D");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
