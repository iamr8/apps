using System.Security.Cryptography;
using System.Text;

using Microsoft.Extensions.Logging;

namespace apps;

/// <summary>A stored HTTP response body with the <c>ETag</c> that identifies it.</summary>
public sealed record StoredResponse(string ETag, string? ContentType, byte[] Body);

/// <summary>
/// Keeps response bodies between runs, one file per request, in <c>~/.local/share/apps/http-cache/</c>.
/// </summary>
/// <remarks>File names are hashes, so this store does not write the URL of a request to disk.</remarks>
public sealed class HttpResponseStore
{
    internal static readonly TimeSpan UnusedFor = TimeSpan.FromDays(30);

    private static readonly string DefaultDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".local", "share", "apps", "http-cache");

    private readonly string _directory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    /// <summary>Creates a store in the default user folder.</summary>
    public HttpResponseStore(TimeProvider timeProvider, ILogger<HttpResponseStore> logger)
        : this(DefaultDirectory, timeProvider, logger)
    {
    }

    /// <summary>Creates a store in a specific folder. Used by tests to isolate state.</summary>
    internal HttpResponseStore(
        string directory,
        TimeProvider timeProvider,
        ILogger logger)
    {
        _directory = directory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>Returns the response stored for <paramref name="key"/>, or <see langword="null"/> when there is no readable one.</summary>
    public async Task<StoredResponse?> ReadAsync(string key, CancellationToken cancellationToken = default)
    {
        var path = PathFor(key);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var reader = new BinaryReader(new MemoryStream(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false)));
            var etag = reader.ReadString();
            var contentType = reader.ReadString();
            var length = reader.ReadInt32();
            if (length != reader.BaseStream.Length - reader.BaseStream.Position)
            {
                _logger.LogWarning("Ignoring incomplete stored response {Path}", path);
                return null;
            }

            return new StoredResponse(etag, contentType.Length > 0 ? contentType : null, reader.ReadBytes(length));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            _logger.LogWarning(ex, "Ignoring unreadable stored response {Path}", path);
            return null;
        }
    }

    /// <summary>Stores a response. A temp file is renamed over the old one, so a stopped run never leaves half a body.</summary>
    public async Task WriteAsync(string key, StoredResponse response, CancellationToken cancellationToken = default)
    {
        var path = PathFor(key);
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using var buffer = new MemoryStream();
            await using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(response.ETag);
                writer.Write(response.ContentType ?? "");
                writer.Write(response.Body.Length);
                writer.Write(response.Body);
            }

            Directory.CreateDirectory(_directory);
            await File.WriteAllBytesAsync(tempPath, buffer.ToArray(), cancellationToken).ConfigureAwait(false);
            File.SetLastWriteTimeUtc(tempPath, _timeProvider.GetUtcNow().UtcDateTime);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not store a response in {Path}", path);
        }
        finally
        {
            DeleteQuietly(tempPath);
        }
    }

    /// <summary>Marks a stored response as used now, so <see cref="Prune"/> keeps it.</summary>
    public void Touch(string key)
    {
        try
        {
            File.SetLastWriteTimeUtc(PathFor(key), _timeProvider.GetUtcNow().UtcDateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not mark a stored response as used");
        }
    }

    /// <summary>Deletes responses that no run used for 30 days, for example those of removed apps.</summary>
    public void Prune()
    {
        if (!Directory.Exists(_directory))
        {
            return;
        }

        try
        {
            var oldest = _timeProvider.GetUtcNow().UtcDateTime - UnusedFor;
            foreach (var path in Directory.EnumerateFiles(_directory))
            {
                if (File.GetLastWriteTimeUtc(path) < oldest)
                {
                    DeleteQuietly(path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not clean up stored responses in {Path}", _directory);
        }
    }

    private string PathFor(string key) =>
        Path.Combine(_directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key))));

    private void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not delete {Path}", path);
        }
    }
}
