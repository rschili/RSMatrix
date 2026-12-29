using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.Tests;

public class MemberMatcherTests
{
    [Test]
    [Arguments("", 0)]
    [Arguments("cAr", 0)]
    [Arguments("SKY", 0)]
    [Arguments("@sky:example.org", 0)]
    [Arguments("sky:ex", 0)]
    [Arguments("Sinclair", 1)]
    [Arguments("ky", 1)]
    [Arguments(":example.org", 1)]
    [Arguments("example", -1)]
    [Arguments("org", -1)]
    [Arguments("CrS", 2)]
    [Arguments("SY", 2)]
    [Arguments("ys", -1)]
    [Arguments("ss", -1)]
    [Arguments("xmp", -1)]
    public async Task Ranks_Name_And_Id_Matches(string query, int expected)
    {
        var user = new ChatUser("@sky:example.org", "Carol Sinclair");
        await Assert.That(MemberMatcher.Rank(user, query)).IsEqualTo(expected);
    }
}
