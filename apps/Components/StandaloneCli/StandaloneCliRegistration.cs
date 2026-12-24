using Microsoft.Extensions.DependencyInjection;

namespace apps.Components.StandaloneCli;

/// <summary>Registers the scanner for known command-line tools installed without Homebrew.</summary>
public static class StandaloneCliRegistration
{
    /// <summary>Adds the standalone CLI scanner. It needs no HTTP client: it reads Homebrew's local index.</summary>
    public static IServiceCollection AddStandaloneCli(this IServiceCollection services)
    {
        services.AddSingleton<IScanner, StandaloneCliScanner>();
        return services;
    }
}
