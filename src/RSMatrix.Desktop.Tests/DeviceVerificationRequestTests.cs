using RSMatrix.Desktop.ViewModels;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Tests;

public class DeviceVerificationRequestTests
{
    [Test]
    public async Task Open_Request_Ignores_Other_Requests_And_Closes_On_Expiry()
    {
        using var context = new RSMatrix.Tests.MatrixTestContext();
        await using var chat = new ChatViewModel(context.Client, _ => { });
        var from = TestRoomExtensions.ToRoomUser(context.Room(), chat.CurrentUser);
        DeviceVerificationRequest CreateRequest(string deviceId) => new(null!, from,
            new(chat.CurrentUser.UserId, deviceId, "", ""), "txn", TimeSpan.FromMinutes(1), chat.Lifetime);
        var first = CreateRequest("PHONE");
        chat.Apply((Request)first);
        chat.Apply((Request)CreateRequest("TABLET"));
        await Assert.That(chat.DeviceVerificationRequest!.DeviceId).IsEqualTo("PHONE");
        first.Expire();
        await Wait.UntilAsync(() => chat.DeviceVerificationRequest == null);
        chat.Apply((Request)first);
        await Assert.That(chat.DeviceVerificationRequest).IsNull();
    }
}
