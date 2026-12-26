using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace RSMatrix.Desktop.Tests;

internal static class Wait
{
    internal static async Task UntilAsync(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        var start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(5))
                throw new TimeoutException($"Timed out waiting for {expression}.");
            await Task.Delay(10);
        }
    }
}
