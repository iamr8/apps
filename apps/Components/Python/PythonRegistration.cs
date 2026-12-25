using Microsoft.Extensions.DependencyInjection;

namespace apps.Components.Python;

/// <summary>Registers the Python scanner and the HTTP clients it checks for updates with.</summary>
public static class PythonRegistration
{
    /// <summary>Adds the Python scanner (python.org and uv interpreters + requested pip packages).</summary>
    public static IServiceCollection AddPython(this IServiceCollection services)
    {
        services.AddCheckerClient("python-org", "https://www.python.org", 2);
        services.AddCheckerClient("endoflife", "https://endoflife.date", 2, useETags: true);
        services.AddCheckerClient("pypi", "https://pypi.org", 16, useETags: true);

        services.AddSingleton<IScanner, PythonScanner>();
        return services;
    }
}
