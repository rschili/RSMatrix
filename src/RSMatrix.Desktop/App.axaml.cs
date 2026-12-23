using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Desktop.Views;

namespace RSMatrix.Desktop;

public sealed class App : Application
{
    public StartupOptions Options { get; init; } = StartupOptions.Parse([]);

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        AppThemes.Initialize(this);
        Appearance.Apply(this, new AppearanceSettings());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var loggerFactory = CreateLoggerFactory(Options.Verbose);
            var localData = new LocalData(Options.DataDirectory ?? LocalData.DefaultDirectory);
            Appearance.Apply(this, localData.LoadSettings().Appearance);
            var mainWindow = new MainWindow();
            var appLogger = loggerFactory.CreateLogger<App>();
            Action<Uri> openBrowser = uri => Dispatcher.UIThread.Post(() =>
            {
                _ = LaunchBrowserAsync(mainWindow, uri, appLogger);
            });
            var viewModel = new MainWindowViewModel(localData, loggerFactory, openBrowser);
            HandleUnexpectedErrors(viewModel, appLogger);
            mainWindow.DataContext = viewModel;
            desktop.MainWindow = mainWindow;
            desktop.Exit += (_, _) => loggerFactory.Dispose();
            viewModel.Start(Options);
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Errors from the UI thread, which include <c>async void</c> handlers, and from fire-and-forget tasks are logged and
    /// shown, and the app carries on. An error on another thread ends the app.
    /// </summary>
    private static void HandleUnexpectedErrors(MainWindowViewModel viewModel, ILogger logger)
    {
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            logger.LogError(e.Exception, "Unhandled error");
            viewModel.ShowUnexpectedError(e.Exception);
            e.Handled = true;
        };
        // Raised when the faulted task is garbage collected, so it can come late and on any thread.
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            logger.LogError(e.Exception, "Unobserved task error");
            e.SetObserved();
            var exception = e.Exception.InnerExceptions.FirstOrDefault() ?? e.Exception;
            Dispatcher.UIThread.Post(() => viewModel.ShowUnexpectedError(exception));
        };
        // The console logger writes from a queue that doesn't get to run before the process ends.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Console.Error.WriteLine($"Unhandled error, the app closes: {e.ExceptionObject}");
    }

    private static async Task LaunchBrowserAsync(MainWindow mainWindow, Uri uri, ILogger logger)
    {
        try
        {
            if (!await mainWindow.Launcher.LaunchUriAsync(uri))
                logger.LogWarning("Could not open browser for {Url}.", uri);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not open browser for {Url}.", uri);
        }
    }

    private static ILoggerFactory CreateLoggerFactory(bool verbose) => LoggerFactory.Create(logging => logging
        .AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "HH:mm:ss ";
        })
        .AddFilter("System.Net.Http", LogLevel.Warning)
        .SetMinimumLevel(verbose ? LogLevel.Debug : LogLevel.Information));
}
