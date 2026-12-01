using RSMatrix.Models;

namespace RSMatrix.IntegrationTests;

public class DeviceManagementTests
{
    [Test]
    public async Task Devices_AreListedWithTheirState_RenamedAndSignedOutWithThePassword()
    {
        await using var server = new LocalHomeserver();
        var user = await server.RegisterUserAsync("frank");
        var storeRoot = Path.Combine(Path.GetTempPath(), $"rsmatrix-devices-{Guid.NewGuid():N}");
        try
        {
            var first = await server.LoginClientAsync(user, Path.Combine(storeRoot, "first"), $"FIRST{Guid.NewGuid():N}");
            var verifiedDevice = $"VERIFIED{Guid.NewGuid():N}";
            await server.LoginClientAsync(user, Path.Combine(storeRoot, "verified"), verifiedDevice);
            var unverifiedDevice = $"UNVERIFIED{Guid.NewGuid():N}";
            await server.LoginClientAsync(user, Path.Combine(storeRoot, "unverified"), unverifiedDevice, crossSign: false);

            var devices = await first.GetDevicesAsync();
            await Assert.That(devices[0].IsCurrent).IsTrue();
            await Assert.That(devices[0].IsVerified).IsTrue();
            await Assert.That(devices[0].LastSeen).IsNotNull();
            await Assert.That(devices.Single(d => d.DeviceId == verifiedDevice).IsVerified).IsTrue();
            await Assert.That(devices.Single(d => d.DeviceId == unverifiedDevice).IsVerified).IsFalse();

            await first.RenameDeviceAsync(unverifiedDevice, "Old laptop");
            devices = await first.GetDevicesAsync();
            await Assert.That(devices.Single(d => d.DeviceId == unverifiedDevice).DisplayName).IsEqualTo("Old laptop");

            await Assert.That(async () => await first.DeleteDeviceAsync(unverifiedDevice, "wrong-password"))
                .Throws<ArgumentException>().WithMessageContaining("The password is wrong.");
            await first.DeleteDeviceAsync(unverifiedDevice, LocalHomeserver.Password);
            devices = await first.GetDevicesAsync();
            await Assert.That(devices.Select(d => d.DeviceId)).DoesNotContain(unverifiedDevice);
            await Assert.That(devices.Select(d => d.DeviceId)).Contains(verifiedDevice);
        }
        finally
        {
            if (Directory.Exists(storeRoot))
                Directory.Delete(storeRoot, true);
        }
    }
}
