using System.Reflection;
using Olve.Results;
using Olve.TypeSpec;
using Olve.WebKVM.Configuration;

namespace Olve.WebKVM.Distribution;

/// <summary>
/// Where the image keeps the <c>wkvm</c> and <c>olve</c> binaries built from its own commit: <c>Cli:Directory</c>, else
/// <c>cli/</c> beside the app. A local <c>dotnet run</c> has none, so downloads answer 404 there.
/// </summary>
public sealed class CliFiles(IConfiguration configuration)
{
    /// <summary>One per <c>bun build --compile</c> target.</summary>
    public static readonly IReadOnlySet<string> Assets = new HashSet<string>(StringComparer.Ordinal)
    {
        "wkvm-linux-x64", "wkvm-linux-arm64", "wkvm-darwin-arm64", "wkvm-darwin-x64", "wkvm-win-x64.exe",
        // olve: the shared sign-in of the Olve CLIs, for instances on the central Dex (src/olve/).
        "olve-linux-x64", "olve-linux-arm64", "olve-darwin-arm64", "olve-darwin-x64", "olve-win-x64.exe",
    };

    public string Directory => configuration["Cli:Directory"] is { Length: > 0 } configured
        ? configured
        : Path.Combine(AppContext.BaseDirectory, "cli");
}

/// <summary>
/// The origin the install scripts download from: <c>PublicUrl</c> (e.g. <c>https://kvm-private.ovea.pro</c>) when
/// set, else the current request's own scheme and host.
/// </summary>
public sealed class PublicUrl(IConfiguration configuration, IHttpContextAccessor http)
{
    public string Base => configuration["PublicUrl"] is { Length: > 0 } configured
        ? configured.TrimEnd('/')
        : http.HttpContext is { } context ? $"{context.Request.Scheme}://{context.Request.Host}" : "http://localhost";
}

/// <summary>Anonymous downloads of <c>wkvm</c> and <c>olve</c>, so they can be installed before there is a token.</summary>
[OperationHandler]
public sealed class DownloadCliHandler(CliFiles files) : Contract.ICliDownloadsDownloadHandler
{
    public Task<Contract.CliDownloadsDownloadResponse> HandleAsync(Contract.CliDownloadsDownloadRequest request, CancellationToken cancellationToken)
    {
        var path = Path.Combine(files.Directory, request.Asset);
        if (!CliFiles.Assets.Contains(request.Asset) || !File.Exists(path))
        {
            ResultProblem[] notFound = [new NotFoundProblem("No CLI download named '{0}'.", request.Asset)];
            return Task.FromResult<Contract.CliDownloadsDownloadResponse>(new Contract.CliDownloadsDownloadResponse.NotFound(notFound.ToContract()));
        }

        Stream binary = File.OpenRead(path);
        return Task.FromResult<Contract.CliDownloadsDownloadResponse>(
            new Contract.CliDownloadsDownloadResponse.Ok(binary, $"attachment; filename=\"{request.Asset}\""));
    }
}

/// <summary>
/// The install scripts (<c>install.sh</c>, <c>install.ps1</c> beside this file, embedded), with
/// <c>__WKVM_BASE_URL__</c> replaced by this server's public origin.
/// </summary>
public static class InstallScripts
{
    public static string Render(string name, string baseUrl)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Olve.WebKVM.Distribution.{name}")
            ?? throw new InvalidOperationException($"The install script {name} is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("__WKVM_BASE_URL__", baseUrl, StringComparison.Ordinal);
    }
}

/// <summary><c>curl -fsSL &lt;host&gt;/install.sh | sh</c>: Linux and macOS.</summary>
[OperationHandler]
public sealed class ShellInstallHandler(PublicUrl publicUrl) : Contract.ICliInstallShellHandler
{
    public Task<Contract.CliInstallShellResponse> HandleAsync(Contract.CliInstallShellRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.CliInstallShellResponse>(new Contract.CliInstallShellResponse.Ok(InstallScripts.Render("install.sh", publicUrl.Base)));
}

/// <summary><c>irm &lt;host&gt;/install.ps1 | iex</c>: Windows.</summary>
[OperationHandler]
public sealed class PowerShellInstallHandler(PublicUrl publicUrl) : Contract.ICliInstallPowerShellHandler
{
    public Task<Contract.CliInstallPowerShellResponse> HandleAsync(Contract.CliInstallPowerShellRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.CliInstallPowerShellResponse>(new Contract.CliInstallPowerShellResponse.Ok(InstallScripts.Render("install.ps1", publicUrl.Base)));
}
