using Microsoft.Extensions.DependencyInjection;

namespace apps.Components.GitHubCli;

/// <summary>Registers the GitHub CLI extension scanner.</summary>
public static class GitHubCliRegistration
{
    /// <summary>Adds the GitHub CLI extension scanner. It uses the <c>github-api</c> client of the macOS slice.</summary>
    public static IServiceCollection AddGitHubCli(this IServiceCollection services)
    {
        services.AddSingleton<IScanner, GitHubCliExtensionScanner>();
        return services;
    }
}
