using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>
/// Searching the selected room's messages on the server. Results show in a panel on the right, in place of the member
/// list, until the user closes the search.
/// </summary>
public sealed partial class SearchViewModel(ChatViewModel chat) : ObservableObject
{
    private CancellationTokenSource? _search;
    private RoomViewModel? _room;
    private MessageSearchPage? _lastPage;
    private IReadOnlyList<string> _words = [];

    /// <summary>What the user typed in the search box.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanClose))]
    public partial string Query { get; set; } = "";

    /// <summary>The results panel shows, from the first search until the user closes it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanClose))]
    public partial bool IsOpen { get; private set; }

    public bool CanClose => IsOpen || Query.Length > 0;

    public ObservableCollection<SearchResultViewModel> Results { get; } = [];

    /// <summary>"About 618 results", "No results", or null while nothing was searched.</summary>
    [ObservableProperty]
    public partial string? SummaryText { get; private set; }

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    [ObservableProperty]
    public partial bool IsSearching { get; private set; }

    [ObservableProperty]
    public partial bool HasMore { get; private set; }

    /// <summary>Searches the selected room for <see cref="Query"/>, newest first.</summary>
    [RelayCommand]
    private async Task SearchAsync()
    {
        var query = Query.Trim();
        if (query.Length == 0 || chat.SelectedConversation?.Room is not { } room)
            return;
        var search = StartSearch(room);
        var token = search.Token;
        IsOpen = true;
        IsSearching = true;
        _words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        try
        {
            var page = await room.Model.SearchMessagesAsync(query, cancellationToken: token);
            if (search == _search)
                ShowPage(page, clear: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (search == _search)
                ErrorText = $"Search failed: {ex.Message}";
        }
        finally
        {
            if (search == _search)
                IsSearching = false;
        }
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (_lastPage is not { HasMore: true } lastPage || IsSearching || _search is not { } search)
            return;
        var token = search.Token;
        IsSearching = true;
        try
        {
            var page = await lastPage.GetNextAsync(token);
            if (search == _search)
                ShowPage(page, clear: false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (search == _search)
                ErrorText = $"Loading more results failed: {ex.Message}";
        }
        finally
        {
            if (search == _search)
                IsSearching = false;
        }
    }

    /// <summary>Closes the results and empties the search box. Members show again if their list was open.</summary>
    [RelayCommand]
    internal void Close()
    {
        CancelSearch();
        _room = null;
        Query = "";
        IsOpen = false;
    }

    /// <summary>Shows the message in the room. A reply in a thread shows the message that started the thread.</summary>
    [RelayCommand]
    private void OpenResult(SearchResultViewModel? result)
    {
        if (result == null || _room == null)
            return;
        chat.SelectedConversation = _room;
        _ = _room.JumpToMessageAsync(result.ThreadRootId ?? result.EventId);
    }

    /// <summary>
    /// The user switched rooms. Results belong to the room they came from, so they go; the search box keeps its text.
    /// Encrypted rooms can't be searched, so the search closes there.
    /// </summary>
    internal void OnRoomSelected(RoomViewModel? room)
    {
        if (room == _room)
            return;
        if (room is { IsEncrypted: true })
        {
            Close();
            return;
        }
        CancelSearch();
        _room = room;
    }

    private void CancelSearch()
    {
        if (_search is { } previous)
        {
            _search = null;
            previous.Cancel();
            previous.Dispose();
        }
        _lastPage = null;
        Results.Clear();
        SummaryText = null;
        ErrorText = null;
        HasMore = false;
        IsSearching = false;
    }

    /// <summary>Cancels the running search and clears the results.</summary>
    private CancellationTokenSource StartSearch(RoomViewModel? room)
    {
        CancelSearch();
        _search = CancellationTokenSource.CreateLinkedTokenSource(chat.Lifetime);
        _room = room;
        return _search;
    }

    private void ShowPage(MessageSearchPage page, bool clear)
    {
        if (clear)
            Results.Clear();
        _lastPage = page;
        var words = page.Highlights.Concat(_words).Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
        var today = chat.GetToday();
        foreach (var message in page.Messages)
            Results.Add(new SearchResultViewModel(message, words, today));
        HasMore = page.HasMore;
        SummaryText = Results.Count == 0 ? "No results"
            : page.TotalEstimate is { } total && total > Results.Count ? $"About {total} results"
            : Results.Count == 1 ? "1 result" : $"{Results.Count} results";
    }
}

/// <summary>A matching message in the search results: who wrote it, when, and the part of the text around the match.</summary>
public sealed class SearchResultViewModel
{
    // How much text before the first match the fragment keeps, and how long it gets at most.
    private const int ContextBeforeMatch = 60;
    private const int MaxFragmentLength = 300;

    public SearchResultViewModel(Message message, IReadOnlyList<string> highlights, DateOnly today)
    {
        EventId = message.Id;
        ThreadRootId = message.ThreadRoot?.Id;
        Sender = ChatUser.From(message.Sender);
        Highlights = highlights;
        Fragment = CreateFragment(message.Body, highlights);
        var local = message.Timestamp.ToLocalTime();
        var date = DateOnly.FromDateTime(local.DateTime);
        var time = local.ToString("t", CultureInfo.CurrentCulture);
        TimeText = date == today ? time : $"{date.ToString("d", CultureInfo.CurrentCulture)} {time}";
        FullTimeText = local.ToString("f", CultureInfo.CurrentCulture);
    }

    public string EventId { get; }

    /// <summary>Set for replies in a thread.</summary>
    public string? ThreadRootId { get; }

    public bool IsInThread => ThreadRootId != null;

    public ChatUser Sender { get; }

    public string TimeText { get; }

    public string FullTimeText { get; }

    /// <summary>The message on one line, starting a little before the first match.</summary>
    public string Fragment { get; }

    public IReadOnlyList<string> Highlights { get; }

    internal static string CreateFragment(string body, IReadOnlyList<string> highlights)
    {
        var text = PlainTextParser.ToPreview(body, int.MaxValue);
        var match = highlights
            .Select(word => text.IndexOf(word, StringComparison.CurrentCultureIgnoreCase))
            .Where(index => index >= 0)
            .DefaultIfEmpty(0)
            .Min();
        var start = Math.Max(0, match - ContextBeforeMatch);
        // Start at a word, not in the middle of one.
        if (start > 0 && text.IndexOf(' ', start) is var space && space >= 0 && space < match)
            start = space + 1;
        var length = Math.Min(MaxFragmentLength, text.Length - start);
        var fragment = text.Substring(start, length);
        return (start > 0 ? "…" : "") + fragment + (start + length < text.Length ? "…" : "");
    }
}
