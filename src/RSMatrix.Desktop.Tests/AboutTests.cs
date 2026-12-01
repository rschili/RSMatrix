using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class AboutTests
{
    [Test]
    [Arguments("2.0.0+b4cba43a029c4628616b3be5c5d21342a0f39c9f", "2.0.0 (b4cba43)")]
    [Arguments("2.0.0", "2.0.0")]
    [Arguments(null, "unknown")]
    public async Task The_Version_Shows_The_Short_Commit_Hash(string? informationalVersion, string expected)
    {
        await Assert.That(AboutViewModel.FormatVersion(informationalVersion)).IsEqualTo(expected);
    }
}
