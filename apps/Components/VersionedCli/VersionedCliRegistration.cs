using Microsoft.Extensions.DependencyInjection;

namespace apps.Components.VersionedCli;

/// <summary>Registers the scanner for command-line tools installed into versioned folders.</summary>
public static class VersionedCliRegistration
{
    /// <summary>Adds the versioned CLI scanner.</summary>
    public static IServiceCollection AddVersionedCli(this IServiceCollection services)
    {
        services.AddSingleton<IScanner, VersionedCliScanner>();
        return services;
    }
}
