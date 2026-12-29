using Microsoft.Extensions.Logging;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.Tests;

public class DesktopLogTests
{
    [Test]
    public async Task A_Running_Client_Picks_Up_Debug_Changes_Without_Writing_Private_Request_Data()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var files = new DesktopLog(directory.FullName, debug: false);
            using var factory = App.CreateLoggerFactory(files, verbose: false);
            var logger = factory.CreateLogger<MatrixClient>();
            const string request = "GET https://private.example/_matrix/client/v3/rooms/!private:example/messages?from=private";
            logger.LogDebug("Before enabling");
            files.SetDebugLogging(true);
            await Assert.That(logger.IsEnabled(LogLevel.Debug)).IsTrue();
            logger.LogDebug("{Path} -> {Status} in {Milliseconds} ms", request, 200, 15L);
            logger.LogDebug("{Direction} body of {Request}: {Body}", "Response", request, "private text");
            logger.LogDebug("First {Kind} {Name}: {Json}", "event", "private", "private text");
            files.SetDebugLogging(false);
            logger.LogDebug("After disabling");
            logger.LogInformation("{Path} failed (HTTP {Status}): {ErrorCode}, {ErrorMessage}", request, 403, "M_FORBIDDEN", "Presence is disabled\r\non this server");
            logger.LogError(new IOException("private path", new Exception("private data")),
                "Failed for {UserId} at {Url}", "@private:example", "https://example.org/?code=private");

            var text = File.ReadAllText(directory.GetFiles().Single().FullName);
            await Assert.That(text).Contains("GET /_matrix/client/v3/rooms/…/messages -> 200 in 15 ms");
            await Assert.That(text).Contains("HTTP 403");
            await Assert.That(text).Contains("M_FORBIDDEN, Presence is disabled\\non this server");
            await Assert.That(text).Contains("IOException");
            await Assert.That(text).DoesNotContain("private");
            await Assert.That(text).DoesNotContain("Before enabling");
            await Assert.That(text).DoesNotContain("After disabling");
            await Assert.That(text).DoesNotContain("body of");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Malformed_Event_Details_Stay_Out_Of_Logs_Even_In_Debug_Mode()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var files = new DesktopLog(directory.FullName, debug: false);
            using var context = new RSMatrix.Tests.MatrixTestContext(files.CreateLogger("Test"));
            const string sync = """
                {"next_batch":"next","rooms":{"join":{"!private:example.org":{"timeline":{"events":[
                  {"type":"m.room.message","sender":"@private:example.org","event_id":"$private",
                   "origin_server_ts":"private","content":{"body":"private"}}]}}}}}
                """;
            await context.Process(sync);
            var path = directory.GetFiles().Single().FullName;
            var first = File.ReadAllText(path);
            await Assert.That(first).Contains("Skipped a malformed Matrix event");
            await Assert.That(first).DoesNotContain("origin_server_ts");
            files.SetDebugLogging(true);
            await context.Process(sync);
            var log = File.ReadAllText(path);
            await Assert.That(log.Length).IsGreaterThan(first.Length);
            await Assert.That(log).DoesNotContain("private");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Restarts_Append_And_Rotation_Only_Replaces_The_Oldest_Desktop_Log()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var other = Path.Combine(directory.FullName, "other.log");
            File.WriteAllText(other, "unrelated");
            for (var i = 0; i < 7; i++)
            {
                using var files = new DesktopLog(directory.FullName, debug: false, fileSizeLimit: 1);
                files.CreateLogger("Test").LogInformation("Run {Number}", i);
            }
            using var restarted = new DesktopLog(directory.FullName, debug: false);
            restarted.CreateLogger("Test").LogInformation("Restarted");
            var logs = directory.GetFiles("desktop*.log");
            await Assert.That(logs.Length).IsEqualTo(5);
            var current = File.ReadAllText(Path.Combine(directory.FullName, "desktop.log"));
            await Assert.That(current).Contains("Run 6");
            await Assert.That(current).Contains("Restarted");
            await Assert.That(File.ReadAllText(Path.Combine(directory.FullName, "desktop.4.log"))).Contains("Run 2");
            await Assert.That(File.ReadAllText(other)).IsEqualTo("unrelated");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task An_Unavailable_Log_Folder_Does_Not_Stop_The_Client()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "logs");
            File.WriteAllText(path, "blocked");
            using var files = new DesktopLog(path, debug: false);
            var logger = files.CreateLogger("Test");
            logger.LogWarning("First warning");
            File.Delete(path);
            logger.LogWarning("Second warning");
            await Assert.That(File.ReadAllText(Path.Combine(path, "desktop.log"))).Contains("Second warning");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
