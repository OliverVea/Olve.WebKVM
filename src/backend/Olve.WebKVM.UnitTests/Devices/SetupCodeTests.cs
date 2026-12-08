using Microsoft.Extensions.Time.Testing;
using Olve.WebKVM.Devices;

namespace Olve.WebKVM.UnitTests.Devices;

public sealed class SetupCodeTests
{
    [Test]
    public async Task New_IsEightCrockfordCharacters_ShownAsTwoGroupsOfFour()
    {
        var code = SetupCodes.New();

        await Assert.That(code).Matches("^[0-9A-HJKMNP-TV-Z]{8}$");
        await Assert.That(SetupCodes.Format("ABCD2345")).IsEqualTo("ABCD-2345");
    }

    [Test]
    [Arguments("abcd-2345", "ABCD2345")]
    [Arguments(" ABCD2345 ", "ABCD2345")]
    [Arguments("ab-cd-23-45", "ABCD2345")]
    public async Task Normalize_IgnoresCaseDashesAndSpaces(string typed, string code) =>
        await Assert.That(SetupCodes.Normalize(typed)).IsEqualTo(code);

    [Test]
    [Arguments("ABCD-234")]
    [Arguments("ABCD-23456")]
    [Arguments("ABCI-2345")]
    [Arguments("ABCL-2345")]
    [Arguments("ABCO-2345")]
    [Arguments("ABCU-2345")]
    public async Task Normalize_RefusesWhatCanNotBeACode(string typed) =>
        await Assert.That(SetupCodes.Normalize(typed)).IsNull();

    [Test]
    public async Task Attempts_TenFailuresInAMinute_Limit_UntilTheyAreAMinuteOld()
    {
        var time = new FakeTimeProvider();
        var attempts = new SetupAttempts(time);
        for (var i = 0; i < SetupAttempts.Limit - 1; i++)
        {
            attempts.Fail();
        }

        var belowTheLimit = attempts.IsLimited;
        attempts.Fail();
        var atTheLimit = attempts.IsLimited;
        time.Advance(SetupAttempts.Window);

        await Assert.That(belowTheLimit).IsFalse();
        await Assert.That(atTheLimit).IsTrue();
        await Assert.That(attempts.IsLimited).IsFalse();
    }
}
