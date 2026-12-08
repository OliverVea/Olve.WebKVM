using System.Net;

namespace Olve.WebKVM.ApiTests;

// A service on the ESPHome driver without credentials (a deployment without the optional Secret) starts, and its
// ESPHome switches stay unavailable: no press, and nothing sent to their XIAOs.
[ClassDataSource<EspHomeWithoutCredentialsTarget>(Shared = SharedType.PerTestSession)]
public class EspHomeWithoutCredentialsTests(EspHomeWithoutCredentialsTarget target)
{
    [Test]
    public async Task AnEspHomeSwitch_StaysUnavailable_AndARequestAnswers503_WithoutContactingItsXiao()
    {
        target.SkipUnlessInProcess();
        using var client = target.CreateAuthenticatedClient();
        await using var xiao = FakeXiao.Start(activeInput: "1");

        await using var kvm = await TestSwitch.CreateAsync(client, address: xiao.Url);
        using var posted = await client.PostJsonAsync($"/api/switches/{kvm.Id}/requests", new { input = 2 });
        using var read = await client.GetAsync($"/api/switches/{kvm.Id}");
        using var health = await client.GetAsync("/health");

        await Assert.That(health.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await read.ReadAsync<SwitchBody>()).State).IsEqualTo("unavailable");
        await Assert.That(posted.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That((await posted.ReadProblemsAsync()).Single().Message).IsEqualTo($"The XIAO of switch '{kvm.Key}' is not answering.");
        await Assert.That(xiao.Requests).IsEmpty();
    }
}
