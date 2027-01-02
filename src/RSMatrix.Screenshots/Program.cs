using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Desktop;
using RSMatrix.Desktop.Controls;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Desktop.Views;
using RSMatrix.Screenshots;

if (args is not [var output, var data, var port])
    throw new ArgumentException("Run make screenshots from the repository root.");

AppBuilder.Configure<App>().UseSkia().WithInterFont()
    .With(new FontManagerOptions
    {
        DefaultFamilyName = "fonts:Inter#Inter",
        FontFallbacks = [new FontFallback { FontFamily = new FontFamily("avares://RSMatrix.Desktop/Assets/Fonts#Noto Color Emoji") }],
    })
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .SetupWithoutStarting();

Directory.CreateDirectory(output);
// A fresh sign-in includes message previews for quiet rooms. Keep the test accounts' recovery files across runs.
var session = Directory.CreateDirectory(Path.Combine(data, Guid.NewGuid().ToString("N")));
StartupAccount Account(string name) => new($"@{name}.demo:localhost", "rsmatrix-test-password",
    $"http://127.0.0.1:{port}", Path.Combine(data, $"{name}.recovery-key"));
var workspace = new MainWindowViewModel(new LocalData(session.FullName), NullLoggerFactory.Instance,
    settings: new AppSettings { PlaySound = false, CheckForUpdates = false });
var main = new MainWindow { DataContext = workspace, Width = 1180, Height = 860 };
var chats = new List<RoomWindow>();
using var opened = Window.WindowOpenedEvent.AddClassHandler<RoomWindow>((window, _) => chats.Add(window));
main.Show();
try
{
    workspace.Start(new StartupOptions(null, false, [Account("sam"), Account("sammy")]));
    WaitFor(() => workspace.Accounts.Count == 2 && workspace.Accounts.All(a => a.Chat?.IsOnline == true), "both accounts to connect");
    WaitFor(() =>
    {
        if (workspace.SecurityScreen is { IsBusy: false } screen)
        {
            if (screen.IsShowingRecoveryKey)
                screen.ContinueCommand.Execute(null);
            else if (screen.IsVerifying || screen.ErrorText != null)
                throw new InvalidOperationException($"{screen.UserId}: {screen.ErrorText ?? "The demo account needs verification."}");
        }
        if (workspace.SecurityScreen == null && workspace.Accounts.FirstOrDefault(a => a.Chat!.SecurityScreen != null) is { } pending)
            workspace.ToggleAccountCommand.Execute(pending);
        return workspace.Accounts.All(a => a.Chat!.SecurityScreen == null && a.Chat.IsInitialSyncDone);
    }, "the initial sync and account setup");

    var sam = workspace.Accounts[0].Chat!;
    var sammy = workspace.Accounts[1].Chat!;
    sammy.JoinedRoomsGroup.ToggleCollapseCommand.Execute(null);
    var general = sam.Rooms.Single(room => room.Name == "General");
    var hiking = sammy.Rooms.Single(room => room.Name == "Hiking Club");
    foreach (var room in new[] { general, hiking })
        if (!room.IsFavourite)
            room.ToggleFavouriteCommand.Execute(null);

    SetLayout(AppTheme.WarmGrey, MessageLayout.Comfortable);
    sam.SelectedConversation = general;
    main.SetRenderScaling(1.3);
    WaitFor(() => HasPhoto(main), "the sunrise photo");
    Gallery.Save(Path.Combine(output, "desktop-chat.png"), (main, 0, 0));

    SetLayout(AppTheme.LightGrey, MessageLayout.Classic);
    sammy.SelectedConversation = hiking;
    var back = chats.Single(w => w.Title!.StartsWith(general.Name, StringComparison.Ordinal));
    var front = chats.Single(w => w.Title!.StartsWith(hiking.Name, StringComparison.Ordinal));
    front.Activate();
    hiking.Draft = """
        I'll bring the **stove**. Also on my list:

        - coffee ☕ and *real* milk
        - first aid kit
        - `ridge-trail.gpx` for offline maps
        """;
    Resize(main, 304, 816);
    Resize(back, 768, 608);
    Resize(front, 768, 504);
    WaitFor(() => HasPhoto(back) && front.IsActive && workspace.IsWorkspaceEnabled, "both chat windows");
    Gallery.Save(Path.Combine(output, "desktop-accounts.png"), (back, 176, 0), (main, 1285, 36), (front, 0, 466));
}
finally
{
    var closing = workspace.CloseAsync();
    WaitFor(() => closing.IsCompleted, "shutdown");
    closing.GetAwaiter().GetResult();
    session.Delete(recursive: true);
}

void SetLayout(AppTheme theme, MessageLayout layout)
{
    workspace.OpenSettingsCommand.Execute(null);
    var settings = workspace.Settings!;
    settings.WhenSystemIsLight = settings.WhenSystemIsDark = settings.Themes.Single(t => t.Value == theme);
    settings.MessageLayout = layout;
    settings.SeparateChatWindows = layout == MessageLayout.Classic;
    settings.SaveCommand.Execute(null);
}

static void Resize(Window window, int width, int height)
{
    window.Width = width;
    window.Height = height;
    window.SetRenderScaling(1.375);
}

static bool HasPhoto(Window window) => window.GetVisualDescendants().OfType<MediaImageView>().Any(view => view.Child is Image { Source: not null });

static void WaitFor(Func<bool> ready, string step)
{
    var timer = Stopwatch.StartNew();
    do
    {
        Dispatcher.UIThread.RunJobs();
        if (ready())
        {
            Dispatcher.UIThread.RunJobs();
            return;
        }
        Thread.Sleep(10);
    } while (timer.Elapsed < TimeSpan.FromSeconds(40));
    throw new TimeoutException($"Timed out waiting for {step}.");
}
