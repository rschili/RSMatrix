using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Tests;

namespace RSMatrix.Desktop.Tests;

public class PresenceTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task ForbiddenPresence_HidesTheIndicatorWithoutDisconnectingAndRecoversFromSync()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json(
            """{"errcode":"M_FORBIDDEN","error":"Presence disabled"}""", System.Net.HttpStatusCode.Forbidden));
        await context.Client.FetchOwnPresenceAsync();
        var now = Noon;
        await using var chat = new ChatViewModel(context.Client, _ => { }, getNow: () => now);
        chat.Apply(new Models.ConnectionChanged(true, null));
        chat.Presence.Start(new PresenceSettings { IdleMinutes = 1 });
        now = Noon.AddMinutes(2);
        chat.Presence.CheckIdle();
        await Assert.That(chat.IsOnline).IsTrue();
        await Assert.That(chat.ShowPresence).IsFalse();
        await Assert.That(chat.ConnectionText).IsEqualTo("Connected");
        await Assert.That(context.Requests.Count).IsEqualTo(1);

        chat.Apply(new Models.ConnectionChanged(false, null));
        await Assert.That(chat.ConnectionText).IsEqualTo("Reconnecting…");
        chat.Apply(new Models.ConnectionChanged(true, null));
        context.Client.CurrentUser.UpdatePresence(Models.Presence.Online, "lunch", true, 0);
        chat.Apply(new Models.PresenceChanged(context.Client.CurrentUser));
        await Assert.That(chat.ShowPresence).IsTrue();
        await Assert.That(chat.Presence.LineText).IsEqualTo("Online · lunch");
    }

    [Test]
    public async Task HiddenAccount_IdleFailureWaitsInBannerButManualFailureOpensDialog()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json(
            """{"errcode":"M_UNKNOWN","error":"Unavailable"}""", System.Net.HttpStatusCode.BadRequest));
        var now = Noon;
        await using var chat = new ChatViewModel(context.Client, _ => { }, getNow: () => now);
        chat.Dialogs.HasMultipleAccounts = true;
        chat.Presence.Start(new PresenceSettings { IdleMinutes = 1 });
        now = Noon.AddMinutes(2);
        chat.Presence.CheckIdle();
        await Wait.UntilAsync(() => chat.MainPane.Issue != null);
        await Assert.That(chat.Question).IsNull();

        chat.Presence.IsInvisibleMode = true;
        await Wait.UntilAsync(() => chat.Question != null);
        await Assert.That(chat.Question!.Text).Contains("Couldn't set your presence");
    }

    [Test]
    public async Task Online_Turns_Idle_Without_Activity_And_Back_With_It()
    {
        using var context = new MatrixTestContext();
        var now = Noon;
        var presence = new OwnPresenceViewModel(context.Client, () => now, _ => { }, _ => { }, CancellationToken.None);
        presence.Start(new PresenceSettings { IdleMinutes = 5 });

        now = Noon.AddMinutes(4);
        presence.CheckIdle();
        await Assert.That(presence.IsIdle).IsFalse();

        now = Noon.AddMinutes(5);
        presence.CheckIdle();
        await Assert.That(presence.StateText).IsEqualTo("Idle");
        await Assert.That(presence.IsAway).IsTrue();

        presence.ReportActivity();
        await Assert.That(presence.StateText).IsEqualTo("Online");
        await Assert.That(context.Requests.First().Body).Contains("unavailable");
        await Assert.That(context.Requests.Last().Body).Contains("online");
    }

    [Test]
    public async Task Away_And_Invisible_Stay_Until_Changed()
    {
        using var context = new MatrixTestContext();
        var now = Noon;
        var presence = new OwnPresenceViewModel(context.Client, () => now, _ => { }, _ => { }, CancellationToken.None);
        presence.Start(new PresenceSettings { Mode = PresenceMode.Invisible, IdleMinutes = 1 });

        presence.IsAwayMode = true;
        now = Noon.AddHours(1);
        presence.CheckIdle();
        presence.ReportActivity();

        await Assert.That(presence.StateText).IsEqualTo("Away");
        await Assert.That(context.Requests.Count).IsEqualTo(2);
    }

    [Test]
    public async Task HeaderShowsAccountPresenceButKeepsDevicePreferenceUntilReset()
    {
        using var context = new MatrixTestContext();
        var reply = new TaskCompletionSource<HttpResponseMessage>();
        context.Send = (request, _) => request.Method == HttpMethod.Get ? reply.Task : Task.FromResult(MatrixTestContext.Json("{}"));
        var presence = new OwnPresenceViewModel(context.Client, () => Noon, _ => { }, _ => { }, context.Lifetime.Token)
        {
            ConfirmationDelay = TimeSpan.Zero,
        };
        presence.ApplyReported(new ChatPresence(Models.Presence.Online, "lunch"));
        presence.IsInvisibleMode = true;
        await Assert.That(presence.IsPending).IsTrue();
        await Assert.That(presence.LineText).IsEqualTo("Invisible · lunch");
        await Assert.That(presence.CanReset).IsFalse();

        reply.SetResult(MatrixTestContext.Json("""{"presence":"online"}"""));
        await Wait.UntilAsync(() => !presence.IsPending);
        await Assert.That(presence.LineText).IsEqualTo("Online · lunch");
        await Assert.That(presence.IsOnline).IsTrue();
        await Assert.That(presence.IsInvisibleMode).IsTrue();
        await Assert.That(presence.CanReset).IsTrue();
        presence.ResetStatusCommand.Execute(null);
        await Assert.That(presence.IsOnlineMode).IsTrue();
        await Assert.That(presence.CanReset).IsFalse();
        await Assert.That(presence.StatusMessage).IsEqualTo("lunch");
        await Assert.That(context.Requests.Last().Body).Contains("online");
    }

    [Test]
    public async Task SyncConfirmsChangeAndLaterUpdatesOnlyTheHeader()
    {
        using var context = new MatrixTestContext();
        var presence = new OwnPresenceViewModel(context.Client, () => Noon, _ => { }, _ => { }, context.Lifetime.Token);
        presence.IsInvisibleMode = true;
        presence.ApplyReported(new ChatPresence(Models.Presence.Offline));
        await Assert.That(presence.IsPending).IsFalse();
        await Assert.That(presence.StateText).IsEqualTo("Invisible");
        presence.ApplyReported(new ChatPresence(Models.Presence.Unavailable));
        await Assert.That(presence.StateText).IsEqualTo("Away");
        await Assert.That(presence.IsInvisibleMode).IsTrue();
        await Assert.That(presence.CanReset).IsTrue();
        await Assert.That(context.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task RepeatedOfflineWhileRequestingOnlineHidesPresenceUntilSyncShowsActivity()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"presence":"offline"}"""));
        await context.Client.FetchOwnPresenceAsync();
        var presence = new OwnPresenceViewModel(context.Client, () => Noon, _ => { }, _ => { }, context.Lifetime.Token)
        {
            ConfirmationDelay = TimeSpan.Zero,
        };
        presence.Start(new PresenceSettings { Mode = PresenceMode.Online });
        await Wait.UntilAsync(() => presence.IsUnavailable);
        await Assert.That(context.Requests.Count).IsEqualTo(2);
        presence.ApplyReported(new ChatPresence(Models.Presence.Online));
        await Assert.That(presence.IsUnavailable).IsFalse();
        await Assert.That(presence.StateText).IsEqualTo("Online");
    }

    [Test]
    public async Task The_Status_Text_Is_Trimmed_And_Cleared()
    {
        using var context = new MatrixTestContext();
        var presence = new OwnPresenceViewModel(context.Client, () => Noon, _ => { }, _ => { }, CancellationToken.None);
        presence.StatusDraft = "  lunch ";
        presence.SaveStatusCommand.Execute(null);
        await Assert.That(presence.LineText).IsEqualTo("Online · lunch");

        presence.ClearStatusCommand.Execute(null);
        await Assert.That(presence.LineText).IsEqualTo("Online");
        await Assert.That(context.Requests.First().Body).Contains("lunch");
        await Assert.That(context.Requests.Last().Body).DoesNotContain("lunch");
    }

    [Test]
    public async Task Members_Follow_Presence_Changes()
    {
        using var session = new DesktopTestContext();
        var daveUser = new ChatUser("@dave:example.org", "Dave");
        var user = session.Client.GetOrAddUser(daveUser.MatrixId);
        user.UpdatePresence(Models.Presence.Offline, null, false, 0);
        var now = user.LastActiveAt!.Value.ToLocalTime().AddDays(1);
        await using var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => now);
        chat.Join(new TestRoom("!general:example.org", "General") { Members = [daveUser], InvitedMembers = [new("@frank:example.org", "Frank")] });
        chat.SelectedConversation = chat.Rooms.Single();
        chat.MainPane.ToggleMemberListCommand.Execute(null);
        await Wait.UntilAsync(() => chat.MainPane.Members.Count > 0);

        var dave = chat.MainPane.Members.Single(m => m.User.DisplayName == "Dave");
        await Assert.That(dave.IsOffline).IsTrue();
        await Assert.That(dave.PresenceLine).IsEqualTo("Offline, last seen yesterday");

        user.UpdatePresence(Models.Presence.Online, "back", true, 0);
        chat.Apply(new Models.PresenceChanged(user));
        await Assert.That(dave.IsOnline).IsTrue();
        await Assert.That(dave.StatusMessage).IsEqualTo("back");
        await Assert.That(chat.MainPane.Members.Single(m => m.User.DisplayName == "Frank").HasPresence).IsFalse();
    }
}
