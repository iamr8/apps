using Microsoft.Extensions.DependencyInjection;

namespace apps.Components.Zed;

/// <summary>Registers the Zed extension scanner and its HTTP client.</summary>
public static class ZedRegistration
{
    /// <summary>Adds the Zed extension scanner.</summary>
    public static IServiceCollection AddZed(this IServiceCollection services)
    {
        services.AddCheckerClient("zed", "https://api.zed.dev", 2);

        services.AddSingleton<IScanner, ZedExtensionScanner>();
        return services;
    }
}
