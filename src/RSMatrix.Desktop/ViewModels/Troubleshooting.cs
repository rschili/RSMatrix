using System.Collections.ObjectModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class Troubleshooting : ObservableObject
{
    private const int ReportLimit = 10;

    public ObservableCollection<IssueReport> Reports { get; } = [];

    [ObservableProperty]
    public partial int UnreadableEvents { get; private set; }

    [ObservableProperty]
    public partial int InvalidResponses { get; private set; }

    internal IssueReport Record(string accountId, ClientIssue issue)
    {
        if (issue.Kind == ClientIssueKind.MalformedEvent)
            UnreadableEvents++;
        else
            InvalidResponses++;

        var report = new IssueReport(accountId, issue);
        if (Reports.Count == ReportLimit)
            Reports.RemoveAt(Reports.Count - 1);
        Reports.Insert(0, report);
        return report;
    }
}

// Keep a snapshot, not the issue: its Room would keep a disconnected client alive.
public sealed class IssueReport
{
    private static readonly JsonSerializerOptions DisplayOptions = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public string AccountId { get; }
    public string Time { get; }
    public string Summary { get; }
    public string Details { get; }

    internal IssueReport(string accountId, ClientIssue issue)
    {
        var now = DateTimeOffset.Now;
        AccountId = accountId;
        Time = now.ToString("T");
        Summary = issue.Message;
        var text = new StringBuilder()
            .AppendLine($"RSMatrix Desktop {typeof(App).Assembly.GetName().Version}")
            .AppendLine($"{now:yyyy-MM-dd HH:mm:ss zzz}  {accountId}")
            .AppendLine(issue.Message);
        if (issue.Room != null)
            text.AppendLine($"Room: {issue.Room.RoomId.Full}");
        if (issue.Exception is JsonException json)
        {
            var message = json.Message;
            text.AppendLine("JsonException: " + (message.Length > 1024 ? message[..1024] + "…" : message));
        }
        else if (issue.Exception != null)
            text.AppendLine(issue.Exception.GetType().Name);
        if (issue.Details != null)
            text.AppendLine().Append(issue.Kind == ClientIssueKind.MalformedEvent ? FormatEvent(issue.Details) : issue.Details);
        Details = text.ToString();
    }

    private static string FormatEvent(string details)
    {
        try
        {
            using var document = JsonDocument.Parse(details);
            var formatted = JsonSerializer.Serialize(document.RootElement, DisplayOptions);
            return formatted.Length <= 16 * 1024 ? formatted : details;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return details;
        }
    }
}
