namespace apps.Tests;

/// <summary>
/// Covers <see cref="PinManager"/> load/save round-tripping and the pin-suppression rules.
/// Each test uses a unique temp file via the internal path-injecting constructor, so the real
/// user pin file is never touched.
/// </summary>
public sealed class PinManagerTests
{
    private string _pinFile = null!;

    [Before(Test)]
    public void CreateTempPath()
    {
        _pinFile = Path.Combine(Path.GetTempPath(), $"apps-pins-{Guid.NewGuid():N}.json");
    }

    [After(Test)]
    public void DeleteTempFile()
    {
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(_pinFile)!, $"{Path.GetFileName(_pinFile)}*"))
        {
            File.Delete(file);
        }
    }

    [Test]
    public async Task IsPinned_BeforeLoad_ReturnsFalse()
    {
        var manager = new PinManager(_pinFile);
        await Assert.That(manager.IsPinned("anything", "1.0.0")).IsFalse();
    }

    [Test]
    public async Task LoadAsync_MissingFile_LeavesNoPins()
    {
        var manager = new PinManager(_pinFile);
        await manager.LoadAsync();
        await Assert.That(manager.IsPinned("anything", "1.0.0")).IsFalse();
    }

    [Test]
    public async Task PinAsync_ThenIsPinned_AtSameVersion_True()
    {
        var manager = new PinManager(_pinFile);
        await manager.PinAsync("lodash", "1.0.0");

        await Assert.That(manager.IsPinned("lodash", "1.0.0")).IsTrue();
    }

    [Test]
    public async Task PinAsync_VersionSpecific_OnlySuppressesMatchingVersion()
    {
        var manager = new PinManager(_pinFile);
        await manager.PinAsync("lodash", "1.0.0");

        await Assert.That(manager.IsPinned("lodash", "1.0.0")).IsTrue();
        await Assert.That(manager.IsPinned("lodash", "2.0.0")).IsFalse();
    }

    [Test]
    public async Task PinAsync_WithoutVersion_SuppressesAnyVersion()
    {
        var manager = new PinManager(_pinFile);
        await manager.PinAsync("lodash", version: null);

        await Assert.That(manager.IsPinned("lodash", "1.0.0")).IsTrue();
        await Assert.That(manager.IsPinned("lodash", "9.9.9")).IsTrue();
        await Assert.That(manager.IsPinned("lodash", null)).IsTrue();
    }

    [Test]
    public async Task IsPinned_IsCaseInsensitiveOnName()
    {
        var manager = new PinManager(_pinFile);
        await manager.PinAsync("Lodash", "1.0.0");

        await Assert.That(manager.IsPinned("lodash", "1.0.0")).IsTrue();
    }

    [Test]
    public async Task UnpinAsync_RemovesThePin()
    {
        var manager = new PinManager(_pinFile);
        await manager.PinAsync("lodash", "1.0.0");
        await manager.UnpinAsync("lodash");

        await Assert.That(manager.IsPinned("lodash", "1.0.0")).IsFalse();
    }

    [Test]
    public async Task Pins_PersistAcrossInstances()
    {
        var writer = new PinManager(_pinFile);
        await writer.PinAsync("lodash", "1.0.0");
        await writer.PinAsync("react", null);

        var reader = new PinManager(_pinFile);
        await reader.LoadAsync();

        await Assert.That(reader.IsPinned("lodash", "1.0.0")).IsTrue();
        await Assert.That(reader.IsPinned("react", "18.0.0")).IsTrue();
    }

    [Test]
    public async Task UnpinAsync_AfterAnotherProcessPinned_KeepsTheOtherPin()
    {
        // Breaks if a change saves the pins it loaded earlier instead of the pins on disk now.
        var first = new PinManager(_pinFile);
        await first.LoadAsync();
        var second = new PinManager(_pinFile);
        await second.PinAsync("react", null);

        await first.UnpinAsync("lodash");

        var reader = new PinManager(_pinFile);
        await reader.LoadAsync();
        await Assert.That(reader.IsPinned("react", "1.0.0")).IsTrue();
    }

    [Test]
    public async Task PinAsync_FromManyProcessesAtOnce_KeepsEveryPin()
    {
        // Breaks if two read-modify-write cycles overlap: two "apps --pin" commands at once lost a pin in 34 of 40 real tries.
        const int managers = 16;
        var all = Enumerable.Range(0, managers).Select(_ => new PinManager(_pinFile)).ToArray();

        await Task.WhenAll(all.Select((m, i) => Task.Run(() => m.PinAsync($"pkg{i}", null))));

        var reader = new PinManager(_pinFile);
        await reader.LoadAsync();
        var kept = Enumerable.Range(0, managers).Count(i => reader.IsPinned($"pkg{i}", "1.0.0"));
        await Assert.That(kept).IsEqualTo(managers);
    }
}
