using Microsoft.Extensions.DependencyInjection;

namespace apps.Components.AgentPlugins;

/// <summary>Registers the plugin scanners of the coding agents and their shared HTTP client.</summary>
public static class AgentPluginsRegistration
{
    /// <summary>Adds the Claude Code, Codex and Copilot CLI plugin scanners.</summary>
    public static IServiceCollection AddAgentPlugins(this IServiceCollection services)
    {
        services.AddCheckerClient("github-raw", "https://raw.githubusercontent.com", 10, useETags: true);

        services.AddSingleton<IScanner, ClaudeCodePluginScanner>();
        services.AddSingleton<IScanner, CodexPluginScanner>();
        services.AddSingleton<IScanner, CopilotPluginScanner>();
        return services;
    }
}
