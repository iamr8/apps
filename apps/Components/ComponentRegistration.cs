using apps.Components.AgentPlugins;
using apps.Components.Chrome;
using apps.Components.Docker;
using apps.Components.Dotnet;
using apps.Components.GitHubCli;
using apps.Components.Go;
using apps.Components.JetBrains;
using apps.Components.MacOs;
using apps.Components.Node;
using apps.Components.StandaloneCli;
using apps.Components.Python;
using apps.Components.VersionedCli;
using apps.Components.VsCode;
using apps.Components.Windows;
using apps.Components.Zed;

using Microsoft.Extensions.DependencyInjection;

namespace apps.Components;

/// <summary>
/// Central entry point that registers all component slices into the DI container.
/// To add a new component, create its folder under <c>Components/</c>, implement
/// an <c>Add{Platform}</c> extension method, and chain it here.
/// </summary>
public static class ComponentRegistration
{
    /// <summary>Registers all component scanners, checkers, and HTTP clients.</summary>
    public static IServiceCollection AddAllComponents(this IServiceCollection services)
    {
        services.AddDotnet();
        services.AddNode();
        services.AddPython();
        services.AddGo();
        services.AddDocker();
        services.AddVsCode();
        services.AddZed();
        services.AddJetBrains();
        services.AddMacOs();
        services.AddWindows();
        services.AddChrome();
        services.AddVersionedCli();
        services.AddGitHubCli();
        services.AddStandaloneCli();
        services.AddAgentPlugins();
        return services;
    }
}