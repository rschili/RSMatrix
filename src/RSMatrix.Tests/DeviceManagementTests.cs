using System.Net;
using RSMatrix.Models;

namespace RSMatrix.Tests;

public class DeviceManagementTests
{
    private const string PasswordChallenge = """{"session":"uia-session","flows":[{"stages":["m.login.password"]}],"params":{}}""";

    [Test]
    public async Task GetDevices_ListsThisDeviceFirst_ThenTheMostRecentlyUsed()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""
            {"devices":[
              {"device_id":"OLD","display_name":"Old phone","last_seen_ip":"1.2.3.4","last_seen_ts":1000},
              {"device_id":"BOT","display_name":"RSMatrix on Fedora Linux","last_seen_ts":2000},
              {"device_id":"NEW","display_name":"","last_seen_ts":3000},
              {"device_id":"NEVER"}
            ]}
            """));

        var devices = await context.Client.GetDevicesAsync();

        await Assert.That(devices.Select(d => d.DeviceId)).IsEquivalentTo(["BOT", "NEW", "OLD", "NEVER"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(devices[0].IsCurrent).IsTrue();
        await Assert.That(devices[1].DisplayName).IsNull();
        await Assert.That(devices[2]).IsEqualTo(new Device("OLD", "Old phone", DateTimeOffset.FromUnixTimeMilliseconds(1000), "1.2.3.4",
            IsCurrent: false, IsVerified: false));
        await Assert.That(devices[3].LastSeen).IsNull();
    }

    [Test]
    public async Task RenameDevice_PutsTheNewName()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("{}"));

        await context.Client.RenameDeviceAsync("OLD", " Work laptop ");

        await Assert.That(context.Requests.Single()).IsEqualTo(("/_matrix/client/v3/devices/OLD", """{"display_name":"Work laptop"}"""));
    }

    [Test]
    public async Task DeleteDevice_AnswersThePasswordChallenge()
    {
        using var context = new MatrixTestContext();
        context.Send = (request, _) => Task.FromResult(context.Requests[^1].Body.Contains("\"auth\"")
            ? MatrixTestContext.Json("{}")
            : MatrixTestContext.Json(PasswordChallenge, HttpStatusCode.Unauthorized));

        await context.Client.DeleteDeviceAsync("OLD", "secret");

        await Assert.That(context.Requests.Count).IsEqualTo(2);
        await Assert.That(context.Requests[1].Path).IsEqualTo("/_matrix/client/v3/devices/OLD");
        await Assert.That(context.Requests[1].Body).IsEqualTo("""
            {"auth":{"type":"m.login.password","identifier":{"type":"m.id.user","user":"@bot:example.org"},"password":"secret","session":"uia-session"}}
            """);
    }

    [Test]
    public async Task DeleteDevice_WithAWrongPassword_SaysSo()
    {
        using var context = new MatrixTestContext();
        context.Send = (request, _) => Task.FromResult(context.Requests[^1].Body.Contains("\"auth\"")
            ? MatrixTestContext.Json("""{"errcode":"M_FORBIDDEN","error":"Invalid password","session":"uia-session","flows":[{"stages":["m.login.password"]}]}""",
                HttpStatusCode.Unauthorized)
            : MatrixTestContext.Json(PasswordChallenge, HttpStatusCode.Unauthorized));

        await Assert.That(async () => await context.Client.DeleteDeviceAsync("OLD", "wrong"))
            .Throws<ArgumentException>().WithMessageContaining("The password is wrong.");
    }

    [Test]
    public async Task DeleteDevice_ThatIsGoneAlready_Succeeds()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"errcode":"M_NOT_FOUND","error":"Unknown device"}""", HttpStatusCode.NotFound));

        await context.Client.DeleteDeviceAsync("GONE", "secret");
    }

    [Test]
    public async Task DeleteDevice_OfThisDevice_PointsToLogout()
    {
        using var context = new MatrixTestContext();

        await Assert.That(async () => await context.Client.DeleteDeviceAsync("BOT", "secret"))
            .Throws<InvalidOperationException>().WithMessageContaining("LogoutAsync");
        await Assert.That(context.Requests).IsEmpty();
    }

    [Test]
    public async Task DeleteDevice_WhenTheServerWantsTheBrowser_SaysItIsNotSupported()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"session":"s","flows":[{"stages":["m.oauth"]}],"params":{}}""",
            HttpStatusCode.Unauthorized));

        await Assert.That(async () => await context.Client.DeleteDeviceAsync("OLD", "secret"))
            .Throws<InvalidOperationException>().WithMessageContaining("m.oauth");
    }

    [Test]
    public async Task ChangePassword_AnswersThePasswordChallenge()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(context.Requests[^1].Body.Contains("\"auth\"")
            ? MatrixTestContext.Json("{}")
            : MatrixTestContext.Json(PasswordChallenge, HttpStatusCode.Unauthorized));

        await context.Client.ChangePasswordAsync("old-secret", "new-secret", signOutOtherDevices: false);

        await Assert.That(context.Requests.Count).IsEqualTo(2);
        await Assert.That(context.Requests[1].Path).IsEqualTo("/_matrix/client/v3/account/password");
        await Assert.That(context.Requests[1].Body).IsEqualTo("""
            {"new_password":"new-secret","logout_devices":false,"auth":{"type":"m.login.password","identifier":{"type":"m.id.user","user":"@bot:example.org"},"password":"old-secret","session":"uia-session"}}
            """);
    }

    [Test]
    public async Task ChangePassword_WithAWrongPassword_SaysSo()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(context.Requests[^1].Body.Contains("\"auth\"")
            ? MatrixTestContext.Json("""{"errcode":"M_FORBIDDEN","error":"Invalid password","session":"uia-session","flows":[{"stages":["m.login.password"]}]}""",
                HttpStatusCode.Unauthorized)
            : MatrixTestContext.Json(PasswordChallenge, HttpStatusCode.Unauthorized));

        await Assert.That(async () => await context.Client.ChangePasswordAsync("wrong", "new-secret"))
            .Throws<ArgumentException>().WithMessageContaining("The password is wrong.");
    }

    [Test]
    public async Task SetInvitesBlocked_WritesAccountData_PreservingOtherFields()
    {
        using var context = new MatrixTestContext();
        var stored = """{"other_field":123}""";
        context.Send = (request, _) =>
        {
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(MatrixTestContext.Json(stored));
            stored = context.Requests[^1].Body;
            return Task.FromResult(MatrixTestContext.Json("{}"));
        };

        await context.Client.SetInvitesBlockedAsync(true);
        await Assert.That(context.Client.InvitesBlocked).IsTrue();
        await Assert.That(stored).IsEqualTo("""{"other_field":123,"default_action":"block"}""");

        await context.Client.SetInvitesBlockedAsync(false);
        await Assert.That(context.Client.InvitesBlocked).IsFalse();
        await Assert.That(stored).IsEqualTo("""{"other_field":123}""");
    }

    [Test]
    public async Task InvitesBlocked_FromSync_ReportsChangeFromOtherApp_NotOwnChange()
    {
        using var context = new MatrixTestContext();
        await context.Process("""
            {"next_batch":"t1","account_data":{"events":[{"type":"m.invite_permission_config","content":{"default_action":"block"}}]}}
            """);
        await Assert.That(context.Client.InvitesBlocked).IsTrue();
        // First sync sets the value without reporting a change.
        await Assert.That(context.ReadUpdates().OfType<Update>().Any(u => u.Value is InvitesBlockedChanged)).IsFalse();

        // Another app unblocks invites.
        await context.Process("""
            {"next_batch":"t2","account_data":{"events":[{"type":"m.invite_permission_config","content":{}}]}}
            """);
        await Assert.That(context.Client.InvitesBlocked).IsFalse();
        await Assert.That(context.ReadUpdates().OfType<Update>().Count(u => u.Value is InvitesBlockedChanged)).IsEqualTo(1);

        // Echoing our own change doesn't report again.
        context.Send = (request, _) => Task.FromResult(request.Method == HttpMethod.Get
            ? MatrixTestContext.Json("""{"errcode":"M_NOT_FOUND"}""", HttpStatusCode.NotFound)
            : MatrixTestContext.Json("{}"));
        await context.Client.SetInvitesBlockedAsync(true);
        await context.Process("""
            {"next_batch":"t3","account_data":{"events":[{"type":"m.invite_permission_config","content":{"default_action":"block"}}]}}
            """);
        await Assert.That(context.ReadUpdates().OfType<Update>().Any(u => u.Value is InvitesBlockedChanged)).IsFalse();
    }
}
