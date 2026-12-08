using System.Net;

namespace Olve.WebKVM.ApiTests;

[ClassDataSource<ApiTarget>(Shared = SharedType.PerTestSession)]
public class DistributionTests(ApiTarget target)
{
    [Test]
    public async Task InstallScript_Anonymous_InstallsFromThisHost()
    {
        using var client = target.CreateClient();

        using var response = await client.GetAsync("/install.sh");
        var script = await response.Content.ReadAsStringAsync();

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("text/x-shellscript");
        await Assert.That(script).StartsWith("#!/bin/sh");
        // The host is PublicUrl when set (beta's tests reach it in-cluster), so only the shape is asserted.
        await Assert.That(script).Matches(@"base=""\$\{WKVM_BASE_URL:-https?://[^/""]+\}""");
        await Assert.That(script).Contains("for cli in wkvm olve; do");
        await Assert.That(script).Contains("curl -fsSL \"$base/download/$cli-$platform\"");
    }

    [Test]
    public async Task PowerShellInstallScript_Anonymous_InstallsTheWindowsBuild()
    {
        using var client = target.CreateClient();

        using var response = await client.GetAsync("/install.ps1");
        var script = await response.Content.ReadAsStringAsync();

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(script).Contains("foreach ($cli in 'wkvm', 'olve')");
        await Assert.That(script).Matches(@"-Uri ""https?://[^/""]+/download/\$cli-win-x64\.exe""");
        await Assert.That(script).DoesNotContain("__WKVM_BASE_URL__");
    }

    [Test]
    public async Task Download_UnknownAsset_Anonymous_Returns404()
    {
        using var client = target.CreateClient();

        using var response = await client.GetAsync("/download/wkvm-windows-arm");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await response.ReadProblemsAsync()).Single().Message).IsEqualTo("No CLI download named 'wkvm-windows-arm'.");
    }
}
