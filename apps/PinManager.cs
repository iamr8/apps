using System.Text.Json;
using System.Text.Json.Serialization;

namespace apps;

/// <summary>
/// Manages pinned packages. Pinned packages are excluded from update-available reporting.
/// Pin data is stored in <c>~/.local/share/apps/pinned.json</c>.
/// </summary>
public sealed class PinManager
{
    private static readonly string DefaultPinFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".local", "share", "apps", "pinned.json");

    private readonly string _pinFilePath;

    private Dictionary<string, PinEntry>? _pins;

    /// <summary>Creates a pin manager backed by the default user pin file.</summary>
    public PinManager() : this(DefaultPinFilePath)
    {
    }

    /// <summary>Creates a pin manager backed by a specific pin file. Used by tests to isolate state.</summary>
    internal PinManager(string pinFilePath) => _pinFilePath = pinFilePath;

    /// <summary>Loads the pin file from disk. Safe to call multiple times.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (_pins is not null)
        {
            return;
        }

        if (!File.Exists(_pinFilePath))
        {
            _pins = new Dictionary<string, PinEntry>(StringComparer.OrdinalIgnoreCase);
            return;
        }

        await using var stream = File.OpenRead(_pinFilePath);
        var data = await JsonSerializer.DeserializeAsync(stream, PinJsonContext.Default.PinFile, cancellationToken).ConfigureAwait(false);

        _pins = new Dictionary<string, PinEntry>(StringComparer.OrdinalIgnoreCase);
        if (data?.Pins is not null)
        {
            foreach (var pin in data.Pins)
            {
                _pins[pin.Name] = pin;
            }
        }
    }

    /// <summary>Returns <c>true</c> if the given app name is pinned at its current version.</summary>
    public bool IsPinned(string name, string? installedVersion)
    {
        if (_pins is null || !_pins.TryGetValue(name, out var entry))
        {
            return false;
        }

        // If pinned at a specific version, only suppress when installed matches.
        if (entry.Version is not null)
        {
            return string.Equals(entry.Version, installedVersion, StringComparison.OrdinalIgnoreCase);
        }

        // Pinned without a version = always suppress updates.
        return true;
    }

    /// <summary>Pins a package at its current version (or indefinitely when version is null).</summary>
    public Task PinAsync(string name, string? version, CancellationToken cancellationToken = default) =>
        UpdateAsync(pins => pins[name] = new PinEntry
        {
            Name = name,
            Version = version,
            PinnedAt = DateTimeOffset.UtcNow
        }, cancellationToken);

    /// <summary>Removes a pin for the specified package.</summary>
    public Task UnpinAsync(string name, CancellationToken cancellationToken = default) =>
        UpdateAsync(pins => pins.Remove(name), cancellationToken);

    /// <summary>
    /// Applies <paramref name="change"/> to the pins on disk now, not to the pins loaded earlier.
    /// </summary>
    /// <remarks>
    /// A lock file keeps two <c>apps --pin</c> or <c>--unpin</c> commands from saving over each other.
    /// </remarks>
    private async Task UpdateAsync(Action<Dictionary<string, PinEntry>> change, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_pinFilePath)!);
        await using var fileLock = await AcquireLockAsync($"{_pinFilePath}.lock", cancellationToken).ConfigureAwait(false);

        _pins = null;
        await LoadAsync(cancellationToken).ConfigureAwait(false);
        change(_pins!);
        await SaveAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a temp file and renames it over the pin file, so a run that loads the pins never reads a half-written file.
    /// </summary>
    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        var data = new PinFile { Pins = _pins!.Values.ToArray() };
        var tempPath = $"{_pinFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, data, PinJsonContext.Default.PinFile, cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, _pinFilePath, overwrite: true);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    /// <summary>Waits until this process holds the exclusive lock on <paramref name="lockPath"/>.</summary>
    /// <remarks>The OS drops the lock when the holder exits, so a crashed command never blocks the next one.</remarks>
    private static async Task<FileStream> AcquireLockAsync(string lockPath, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsHeldByAnotherProcess(ex))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// <see langword="true"/> for EWOULDBLOCK (35 on macOS, 11 on Linux) and the Windows sharing violation.
    /// Any other I/O error is real and must not be retried forever.
    /// </summary>
    private static bool IsHeldByAnotherProcess(IOException ex) => ex.HResult is 35 or 11 or unchecked((int)0x80070020);
}

/// <summary>A single pinned package entry.</summary>
public sealed class PinEntry
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("version")]
    public string? Version { get; init; }

    [JsonPropertyName("pinned_at")]
    public DateTimeOffset PinnedAt { get; init; }
}

/// <summary>Root object for the pinned.json file.</summary>
public sealed class PinFile
{
    [JsonPropertyName("pins")]
    public IReadOnlyList<PinEntry> Pins { get; init; } = [];
}

[JsonSerializable(typeof(PinFile))]
[JsonSerializable(typeof(PinEntry))]
internal sealed partial class PinJsonContext : JsonSerializerContext;