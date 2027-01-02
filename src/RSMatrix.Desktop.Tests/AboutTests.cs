using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class AboutTests
{
    [Test]
    [Arguments("v4.10.0", true)]
    [Arguments("v4.9.2", true)]
    [Arguments("v4.9.1", false)]
    [Arguments("v4.8.9", false)]
    [Arguments("v5.0.0-rc.1", false)]
    [Arguments("invalid", false)]
    public async Task Only_Newer_Stable_Releases_Compare_Above_The_Assembly_Version(string tag, bool expected)
    {
        var running = new Version(4, 9, 1, 0);
        await Assert.That(UpdateChecker.ParseTag(tag) > running).IsEqualTo(expected);
    }

    [Test]
    [Arguments("2.0.0+b4cba43a029c4628616b3be5c5d21342a0f39c9f", "2.0.0 (b4cba43)")]
    [Arguments("2.0.0", "2.0.0")]
    [Arguments(null, "unknown")]
    public async Task The_Version_Shows_The_Short_Commit_Hash(string? informationalVersion, string expected)
    {
        await Assert.That(AboutViewModel.FormatVersion(informationalVersion)).IsEqualTo(expected);
    }
}
