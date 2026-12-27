using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace RSMatrix.Desktop.Storage;

/// <summary>One rolling log for Desktop and its Matrix clients. Write synchronously so fatal errors don’t sit in a queue.</summary>
internal sealed class DesktopLog(string directory, bool debug, int fileSizeLimit = 2 * 1024 * 1024) : ILoggerProvider
{
    private const int FileCount = 5;
    private readonly Lock _lock = new();
    private volatile bool _debug = debug;
    private bool _failed;

    public void SetDebugLogging(bool enabled) => _debug = enabled;

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName.Split('.').Last());

    public void Dispose() { }

    private sealed class Logger(DesktopLog log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel level) => level != LogLevel.None && level >= (log._debug ? LogLevel.Debug : LogLevel.Information);

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level) || state is not IReadOnlyList<KeyValuePair<string, object?>> fields || fields.Count == 0 ||
                fields[^1] is not { Key: "{OriginalFormat}", Value: string template })
                return;

            // SDK URLs, response bodies, exception messages and even server errors can contain private data.
            // Start from the static message template and fill in only diagnostic values we recognize.
            for (var i = 0; i < fields.Count - 1; i++)
            {
                var (name, value) = fields[i];
                if (name is "Body" or "Json")
                    return;
                template = template.Replace("{" + name + "}", DisplayValue(name, value), StringComparison.Ordinal);
            }
            var line = new StringBuilder($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {level} {category}: {template}");
            for (var error = exception; error != null; error = error.InnerException)
            {
                line.Append(" | ").Append(error.GetType().Name);
                if (level >= LogLevel.Error || log._debug)
                    line.AppendLine().Append(new StackTrace(error, fNeedFileInfo: false));
            }
            log.Write(line.AppendLine().ToString());
        }
    }

    private static string DisplayValue(string name, object? value) => value switch
    {
        int or long or double or bool or TimeSpan or Enum or Version => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        string code when name == "ErrorCode" && Regex.IsMatch(code, @"\AM_[A-Z_0-9]{1,64}\z") => code,
        "Matrix sync" when name == "Operation" => "Matrix sync",
        string when name == "Operation" => "Request",
        string path when name == "Path" => RequestOperation(path),
        _ => $"<{name}>",
    };

    // Keep the method and API operation, dropping the host, IDs, filenames and query string.
    private static string RequestOperation(string path)
    {
        var match = Regex.Match(path, @"\A(GET|POST|PUT|DELETE|HEAD) https?://[^/]+/" +
            @"(_matrix/(?:client|media)/(?:versions|(?:v\d+|r0|unstable)/[A-Za-z_]+)|\.well-known/matrix/(?:client|support))(?=/|\?|$)" +
            @"(?:/[^/?]+/([a-z_]+)(?=/|\?|$))?");
        if (!match.Success)
            return "<Path>";
        var route = match.Groups[2].Value;
        if (route.EndsWith("/rooms", StringComparison.Ordinal) && match.Groups[3].Success)
            route += "/…/" + match.Groups[3].Value;
        return $"{match.Groups[1]} /{route}";
    }

    private string FilePath(int index) => Path.Combine(directory, index == 0 ? "desktop.log" : $"desktop.{index}.log");

    private void Write(string line)
    {
        lock (_lock)
        {
            try
            {
                var file = new FileInfo(FilePath(0));
                if (!file.Exists)
                {
                    if (OperatingSystem.IsWindows())
                        Directory.CreateDirectory(directory);
                    else
                        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                else if (file.Length >= fileSizeLimit)
                {
                    for (var i = FileCount - 1; i > 0; i--)
                    {
                        if (File.Exists(FilePath(i - 1)))
                            File.Move(FilePath(i - 1), FilePath(i), overwrite: true);
                    }
                }
                File.AppendAllText(file.FullName, line);
                _failed = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!_failed)
                    Console.Error.WriteLine($"Could not write Desktop log: {ex.GetType().Name}");
                _failed = true;
            }
        }
    }
}
