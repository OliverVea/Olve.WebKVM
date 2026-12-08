using System.Reflection;

namespace Olve.WebKVM.Configuration;

/// <summary>
/// The version this build was deployed as: the pipeline run's version, which the image build passes as its
/// <c>VERSION</c> arg to <c>-p:Version</c> (and to <c>wkvm</c>); <c>0.0.0</c> from source.
/// </summary>
public static class AppVersion
{
    public static string Current { get; } =
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0] ?? "0.0.0";
}
