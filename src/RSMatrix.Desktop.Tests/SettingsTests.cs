using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class SettingsTests
{
    [Test]
    public async Task Appearance_And_Issue_Warnings_Survive_A_Save_And_Older_Files_Get_Defaults()
    {
        var directory = Directory.CreateTempSubdirectory("rsmatrix-settings-tests").FullName;
        try
        {
            var localData = new LocalData(directory);
            File.WriteAllText(Path.Combine(directory, "settings.json"), """{ "LastUserId": "@alice:example.org" }""");
            var settings = localData.LoadSettings();
            await Assert.That(settings.Appearance).IsEqualTo(new AppearanceSettings());
            await Assert.That(settings.MemberSort).IsEqualTo(MemberSort.Name);
            await Assert.That(settings.ShowIssueWarnings).IsFalse();

            settings.ShowIssueWarnings = true;
            settings.Appearance = new AppearanceSettings
            {
                WhenSystemIsLight = AppTheme.Dark,
                WhenSystemIsDark = AppTheme.Dark,
                FontFamily = "Hack",
                FontSize = 16,
                SenderNameOffset = 1,
                TimestampOffset = -3,
                ShowTimestamps = false,
                ShowRoomIcons = false,
            };
            localData.SaveSettings(settings);

            await Assert.That(File.ReadAllText(Path.Combine(directory, "settings.json"))).Contains("\"Dark\"");
            var saved = new LocalData(directory).LoadSettings();
            await Assert.That(saved.Appearance).IsEqualTo(settings.Appearance);
            await Assert.That(saved.ShowIssueWarnings).IsTrue();
            await Assert.That(saved.LastUserId).IsEqualTo("@alice:example.org");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Debug_Logging_Defaults_Off_And_Notifies_Only_When_The_Saved_Preference_Changes()
    {
        var directory = Directory.CreateTempSubdirectory("rsmatrix-settings-tests").FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "settings.json"), """{ "PlaySound": false }""");
            var localData = new LocalData(directory);
            var changes = new List<bool>();
            localData.DebugLoggingChanged += changes.Add;
            var settings = localData.LoadSettings();
            await Assert.That(settings.DebugLogging).IsFalse();

            settings.DebugLogging = true;
            localData.SaveSettings(settings);
            await Assert.That(localData.IsDebugLoggingEnabled).IsTrue();
            await Assert.That(settings.DebugLoggingStartsRemaining).IsEqualTo(2);

            settings = localData.LoadSettings();
            settings.PlaySound = true;
            localData.SaveSettings(settings);
            settings.DebugLogging = false;
            localData.SaveSettings(settings);
            await Assert.That(changes).IsEquivalentTo([true, false]);
            await Assert.That(new LocalData(directory).LoadSettings().DebugLogging).IsFalse();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task Debug_Logging_Expires_After_Two_More_Starts(bool legacy, bool saveOtherSettings)
    {
        var directory = Directory.CreateTempSubdirectory("rsmatrix-settings-tests");
        try
        {
            if (legacy)
                File.WriteAllText(Path.Combine(directory.FullName, "settings.json"), """{ "DebugLogging": true }""");
            var data = new LocalData(directory.FullName);
            var settings = data.LoadSettings();
            data.AdvanceDebugLoggingCountdown(settings);
            if (!legacy)
            {
                settings.DebugLogging = true;
                data.SaveSettings(settings);
            }
            await Assert.That(settings.DebugLogging).IsTrue();
            await Assert.That(settings.DebugLoggingStartsRemaining).IsEqualTo(2);
            await Assert.That(data.IsDebugLoggingEnabled).IsTrue();

            foreach (var remaining in new[] { 1, 0 })
            {
                data = new LocalData(directory.FullName);
                settings = data.LoadSettings();
                await Assert.That(settings.DebugLoggingStartsRemaining).IsEqualTo(remaining + 1);
                data.AdvanceDebugLoggingCountdown(settings);
                settings = data.LoadSettings();
                await Assert.That(settings.DebugLoggingStartsRemaining).IsEqualTo(remaining);
                await Assert.That(data.IsDebugLoggingEnabled).IsTrue();
                await Assert.That(settings.DebugLogging).IsTrue();
                if (saveOtherSettings)
                {
                    settings.DebugLogging = true;
                    settings.PlaySound = false;
                    data.SaveSettings(settings);
                }
            }

            data = new LocalData(directory.FullName);
            settings = data.LoadSettings();
            data.AdvanceDebugLoggingCountdown(settings);
            await Assert.That(data.LoadSettings().DebugLogging).IsFalse();
            await Assert.That(settings.PlaySound).IsEqualTo(!saveOtherSettings);
            await Assert.That(settings.DebugLogging).IsFalse();
            await Assert.That(data.IsDebugLoggingEnabled).IsFalse();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Verbose_Overrides_The_Switch_For_This_Run_Only()
    {
        var directory = Directory.CreateTempSubdirectory("rsmatrix-settings-tests");
        try
        {
            var data = new LocalData(directory.FullName, verbose: true);
            var settings = data.LoadSettings();
            await Assert.That(settings.DebugLogging).IsFalse();
            await Assert.That(data.IsDebugLoggingEnabled).IsTrue();
            var changes = new List<bool>();
            data.DebugLoggingChanged += changes.Add;
            settings.DebugLogging = true;
            data.SaveSettings(settings);
            settings.DebugLogging = false;
            data.SaveSettings(settings);
            await Assert.That(changes).IsEmpty();
            await Assert.That(data.IsDebugLoggingEnabled).IsTrue();
            await Assert.That(new LocalData(directory.FullName).LoadSettings().DebugLogging).IsFalse();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Startup_Leaves_Damaged_Settings_Untouched()
    {
        var directory = Directory.CreateTempSubdirectory("rsmatrix-settings-tests");
        try
        {
            var path = Path.Combine(directory.FullName, "settings.json");
            const string broken = """{ "DebugLogging": true, "Accounts": [""";
            File.WriteAllText(path, broken);
            var data = new LocalData(directory.FullName);
            var settings = data.LoadSettings();
            data.AdvanceDebugLoggingCountdown(settings);
            await Assert.That(settings.DebugLogging).IsFalse();
            await Assert.That(File.ReadAllText(path)).IsEqualTo(broken);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Message_Preview_Uses_The_Layout_Defaults_And_Limits_Small_Text()
    {
        var settings = new SettingsViewModel(new AppearanceSettings { SenderNameOffset = 2, TimestampOffset = -4 }, 5, false, false, ["Inter"], _ => { });
        await Assert.That(settings.PreviewSenderNameSize).IsEqualTo(16);
        await Assert.That(settings.PreviewTimestampSize).IsEqualTo(9);
        settings.IsClassicLayout = true;
        await Assert.That(settings.PreviewTimestampSize).IsEqualTo(10);
        settings.FontSize = 20;
        await Assert.That(settings.PreviewSenderNameSize).IsEqualTo(22);
        await Assert.That(settings.PreviewTimestampSize).IsEqualTo(16);
    }

    [Test]
    public async Task Settings_Change_Only_On_Save()
    {
        var results = new List<SettingsDialogResult?>();
        var settings = new SettingsViewModel(new AppearanceSettings(), 5, playSound: true, openRoomsAtFirstUnread: false, ["Inter", "Hack"], results.Add);

        settings.FontFamily = "Hack";
        settings.ShowIssueWarnings = true;
        settings.CancelCommand.Execute(null);
        settings.ShowRoomPreviews = false;
        settings.IsClassicLayout = true;
        settings.SenderNameOffset = 2;
        settings.TimestampOffset = -4;
        settings.ShowTimestamps = false;
        settings.CheckForUpdates = false;
        settings.IdleTime = settings.IdleTimes.Single(t => t.Label == "Never");
        settings.PlaySound = false;
        settings.DebugLogging = true;
        settings.OpenRoomsAtFirstUnread = true;
        settings.SeparateChatWindows = true;
        settings.OpenWindowOnNotification = true;
        settings.FocusWindowOnNotification = true;
        settings.SaveCommand.Execute(null);

        await Assert.That(results.Count).IsEqualTo(2);
        await Assert.That(results[0]).IsNull();
        await Assert.That(results[1]).IsEqualTo(new SettingsDialogResult(
            new AppearanceSettings
            {
                FontFamily = "Hack", ShowRoomPreviews = false, MessageLayout = MessageLayout.Classic,
                SenderNameOffset = 2, TimestampOffset = -4, ShowTimestamps = false,
            }, 0,
            PlaySound: false, OpenRoomsAtFirstUnread: true, Filters: new MessageFilterSettings(), DebugLogging: true, ShowIssueWarnings: true,
            CheckForUpdates: false, SeparateChatWindows: true, OpenWindowOnNotification: true, FocusWindowOnNotification: true));
        await Assert.That(settings.IsComfortableLayout).IsFalse();
    }

    [Test]
    public async Task Theme_Selections_Are_Independent_And_Saved()
    {
        var results = new List<SettingsDialogResult?>();
        var settings = new SettingsViewModel(new AppearanceSettings(), 5, playSound: true, openRoomsAtFirstUnread: false,
            ["Inter"], results.Add);

        await Assert.That(settings.WhenSystemIsLight.Value).IsEqualTo(AppTheme.Light);
        await Assert.That(settings.WhenSystemIsDark.Value).IsEqualTo(AppTheme.WarmGrey);

        settings.WhenSystemIsLight = settings.Themes.Single(t => t.Value == AppTheme.Dark);
        settings.WhenSystemIsDark = settings.Themes.Single(t => t.Value == AppTheme.LightGrey);
        settings.SaveCommand.Execute(null);

        await Assert.That(results.Single()!.Appearance).IsEqualTo(new AppearanceSettings
        {
            WhenSystemIsLight = AppTheme.Dark,
            WhenSystemIsDark = AppTheme.LightGrey,
        });
    }

    [Test]
    public async Task Unknown_Choices_From_Another_Version_Fall_Back_To_Defaults()
    {
        var directory = Directory.CreateTempSubdirectory("rsmatrix-settings-tests").FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "settings.json"),
                """{ "MemberSort": "Role", "Appearance": { "Theme": "Sepia", "MessageLayout": "Bubbles", "FontSize": 16 }, "Presence": { "Mode": "Busy", "IdleMinutes": 7 }, "Filters": { "Mode": "Destroy", "Terms": ["  Wordle ", "", "wordle", "🟩"] } }""");
            var settings = new LocalData(directory).LoadSettings();

            await Assert.That(settings.MemberSort).IsEqualTo(MemberSort.Name);
            await Assert.That(settings.Appearance).IsEqualTo(new AppearanceSettings { FontSize = 16 });
            await Assert.That(settings.Presence).IsEqualTo(new PresenceSettings());
            await Assert.That(settings.Filters).IsEqualTo(new MessageFilterSettings
            {
                Mode = MessageFilterMode.Collapse,
                Rules = [new("Wordle"), new("🟩")],
            });
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Filter_Rules_With_Users_Survive_Save_And_Drop_Invalid_User_Ids()
    {
        var directory = Directory.CreateTempSubdirectory("rsmatrix-settings-tests").FullName;
        try
        {
            var localData = new LocalData(directory);
            File.WriteAllText(Path.Combine(directory, "settings.json"),
                """
                {
                  "Filters": {
                    "Mode": "Hide",
                    "Rules": [
                      { "Term": "  Wordle ", "UserId": "alice:example.org" },
                      { "Term": "wordle", "UserId": "@alice:example.org" },
                      { "Term": "Wordle", "UserId": "@bob:example.org" },
                      { "Term": "bad", "UserId": "not-a-matrix-id" },
                      { "Term": "🟩" }
                    ]
                  }
                }
                """);
            var settings = localData.LoadSettings();

            await Assert.That(settings.Filters).IsEqualTo(new MessageFilterSettings
            {
                Mode = MessageFilterMode.Hide,
                Rules =
                [
                    new("Wordle", "@alice:example.org"),
                    new("Wordle", "@bob:example.org"),
                    new("🟩"),
                ],
            });

            localData.SaveSettings(settings);
            var savedJson = File.ReadAllText(Path.Combine(directory, "settings.json"));
            await Assert.That(savedJson).DoesNotContain("\"Terms\"");
            await Assert.That(new LocalData(directory).LoadSettings().Filters).IsEqualTo(settings.Filters);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task A_Saved_Font_That_Is_Missing_Stays_Selectable()
    {
        var settings = new SettingsViewModel(new AppearanceSettings { FontFamily = "Gone" }, 5, playSound: true, openRoomsAtFirstUnread: false, ["Inter"], _ => { });

        await Assert.That(settings.FontFamily).IsEqualTo("Gone");
        await Assert.That(settings.FontFamilies).Contains("Gone");
    }

    [Test]
    public async Task Filter_Settings_Add_Deduplicate_Remove_And_Switch_Modes()
    {
        var results = new List<SettingsDialogResult?>();
        var initial = new MessageFilterSettings { Mode = MessageFilterMode.Collapse, Rules = [new("Wordle")] };
        var settings = new SettingsViewModel(new AppearanceSettings(), 5, playSound: true, openRoomsAtFirstUnread: false, ["Inter"],
            results.Add, initial);

        await Assert.That(settings.IsCollapseFilterMode).IsTrue();
        await Assert.That(settings.HasNoFilterRules).IsFalse();

        settings.NewFilterTerm = "  wordle ";
        settings.AddFilterRuleCommand.Execute(null);
        await Assert.That(settings.FilterRules).IsEquivalentTo([new MessageFilterRule("Wordle")]);

        // Invalid user ID shows an error and keeps the inputs.
        settings.NewFilterTerm = "🟩";
        settings.NewFilterUserId = "alice";
        settings.AddFilterRuleCommand.Execute(null);
        await Assert.That(settings.FilterError).IsNotNull();
        await Assert.That(settings.FilterRules).IsEquivalentTo([new MessageFilterRule("Wordle")]);

        // Valid user ID without leading "@" normalizes and clears the error.
        settings.NewFilterUserId = "alice:example.org";
        await Assert.That(settings.FilterError).IsNull();
        settings.AddFilterRuleCommand.Execute(null);
        await Assert.That(settings.FilterRules).IsEquivalentTo([
            new MessageFilterRule("Wordle"),
            new MessageFilterRule("🟩", "@alice:example.org"),
        ]);
        await Assert.That(settings.NewFilterTerm).IsEqualTo("");
        await Assert.That(settings.NewFilterUserId).IsEqualTo("");

        // Same term for a different user stays distinct; duplicate term+user deduplicates.
        settings.NewFilterTerm = "🟩";
        settings.NewFilterUserId = "@alice:example.org";
        settings.AddFilterRuleCommand.Execute(null);
        settings.NewFilterTerm = "🟩";
        settings.NewFilterUserId = "@bob:example.org";
        settings.AddFilterRuleCommand.Execute(null);
        await Assert.That(settings.FilterRules).IsEquivalentTo([
            new MessageFilterRule("Wordle"),
            new MessageFilterRule("🟩", "@alice:example.org"),
            new MessageFilterRule("🟩", "@bob:example.org"),
        ]);

        settings.RemoveFilterRuleCommand.Execute(new MessageFilterRule("Wordle"));
        settings.IsOffFilterMode = true;
        settings.SaveCommand.Execute(null);

        await Assert.That(results.Single()!.Filters).IsEqualTo(new MessageFilterSettings
        {
            Mode = MessageFilterMode.Off,
            Rules =
            [
                new("🟩", "@alice:example.org"),
                new("🟩", "@bob:example.org"),
            ],
        });
    }
}
