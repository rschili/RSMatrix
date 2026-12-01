using RSMatrix.Desktop.Matrix;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class LoginTests
{
    [Test]
    [Arguments(" @alice:example.org ", "@alice:example.org")]
    [Arguments("alice:example.org", "@alice:example.org")]
    [Arguments("alice", "alice")]
    public async Task A_Missing_At_Sign_Is_Added(string input, string expected)
    {
        await Assert.That(LoginViewModel.NormalizeUserId(input)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("ID=fedora\nNAME=\"Fedora Linux\"\nVERSION_ID=45", "Fedora Linux")]
    [Arguments("NAME=Ubuntu\n", "Ubuntu")]
    [Arguments("NAME=\"\"\n", null)]
    [Arguments("ID=arch\n", null)]
    public async Task The_Login_Name_Uses_The_Distribution_Name(string osRelease, string? expected)
    {
        await Assert.That(DefaultDeviceName.ReadDistributionName(osRelease)).IsEqualTo(expected);
    }
}
