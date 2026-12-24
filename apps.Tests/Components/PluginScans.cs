using apps.Components;

namespace apps.Tests.Components;

/// <summary>Runs a plugin scanner the way the app does.</summary>
internal static class PluginScans
{
    internal static async Task<List<DiscoveredApp>> ScanAsync(IScanner scanner)
    {
        var found = new List<DiscoveredApp>();
        await foreach (var app in scanner.ScanAsync())
        {
            found.Add(app);
        }

        return found;
    }

    internal static async Task<List<(AppRecord App, bool Error)>> CheckAsync(IScanner scanner)
    {
        var records = (await ScanAsync(scanner)).Select(a => new AppRecord(a)).ToArray();
        var results = new List<(AppRecord App, bool Error)>();
        await foreach (var result in scanner.CheckAsync(records))
        {
            scanner.ClassifyResult(result.App, result.Error);
            results.Add(result);
        }

        return results;
    }
}
