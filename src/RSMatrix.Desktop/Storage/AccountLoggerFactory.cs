using Microsoft.Extensions.Logging;

namespace RSMatrix.Desktop.Storage;

/// <summary>Distinguishes clients sharing the window's logging providers without putting user IDs in categories.</summary>
internal sealed class AccountLoggerFactory(ILoggerFactory shared, int number) : ILoggerFactory
{
    public ILogger CreateLogger(string categoryName) => shared.CreateLogger($"{categoryName} [A{number}]");
    public void AddProvider(ILoggerProvider provider) => shared.AddProvider(provider);
    public void Dispose() { }
}
