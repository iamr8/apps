using Microsoft.Extensions.DependencyInjection;

namespace apps.Components.ClaudeCode;

/// <summary>Registers the Claude Code plugin scanner and its HTTP client.</summary>
public static class ClaudeCodeRegistration
{
    /// <summary>Adds the Claude Code plugin scanner.</summary>
    public static IServiceCollection AddClaudeCode(this IServiceCollection services)
    {
        services.AddCheckerClient("github-raw", "https://raw.githubusercontent.com", 10);

        services.AddSingleton<IScanner, ClaudeCodePluginScanner>();
        return services;
    }
}
