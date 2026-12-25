using System.Net;
using System.Net.Http.Headers;
using System.Text;

using apps.Tests.Fakes;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace apps.Tests;

/// <summary>
/// Covers <see cref="ETagHandler"/> and <see cref="HttpResponseStore"/>: when an ETag is sent, what a
/// <c>304</c> returns, and what must never reach the disk.
/// </summary>
public sealed class ETagHandlerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private readonly FakeServer _server = new();
    private string _dir = null!;

    [Before(Test)]
    public void SetDir()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"apps-http-{Guid.NewGuid():N}");
    }

    [After(Test)]
    public void DeleteDir()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Test]
    public async Task Get_UnchangedResponse_ReturnsTheStoredBodyInALaterRun()
    {
        // Breaks if the ETag is not kept between runs, or if the caller sees the 304 or loses the body or its type.
        await GetAsync();

        var (status, body, contentType) = await GetAsync();

        await Assert.That(_server.SentETags).IsEquivalentTo(new[] { "", "W/\"1\"" });
        await Assert.That((status, body, contentType)).IsEqualTo((HttpStatusCode.OK, "v1 ü", "application/json; charset=utf-8"));
    }

    [Test]
    public async Task Get_ETagWithoutQuotes_IsSentBackUnchanged()
    {
        // Breaks if only valid ETags are used: Azure Blob storage (NuGet, .NET releases) sends them without quotes.
        _server.ETag = "0x8DF555AB27C2A7B";
        await GetAsync();

        var (_, body, _) = await GetAsync();

        await Assert.That(body).IsEqualTo("v1 ü");
        await Assert.That(_server.SentETags).IsEquivalentTo(new[] { "", "0x8DF555AB27C2A7B" });
    }

    [Test]
    public async Task Get_ChangedResponse_ReturnsAndStoresTheNewBody()
    {
        // Breaks if an old body is returned after a change: a new release would stay hidden.
        await GetAsync();
        _server.Body = "v2";
        _server.ETag = "W/\"2\"";

        var changed = await GetAsync();
        var unchanged = await GetAsync();

        await Assert.That(changed.Body).IsEqualTo("v2");
        await Assert.That(unchanged.Body).IsEqualTo("v2");
        await Assert.That(_server.SentETags).IsEquivalentTo(new[] { "", "W/\"1\"", "W/\"2\"" });
    }

    [Test]
    public async Task Get_SameUrlFromAnotherClient_HasItsOwnEntry()
    {
        await GetAsync();

        await GetAsync(client: "other");

        await Assert.That(_server.SentETags).IsEquivalentTo(new[] { "", "" });
    }

    [Test]
    [Arguments("authorization")]
    [Arguments("request no-store")]
    [Arguments("response no-store")]
    public async Task Get_PrivateRequestOrResponse_IsNotStored(string reason)
    {
        // Breaks if a body that needs a login, or that one side marked no-store, is written to disk.
        _server.NoStore = reason == "response no-store";

        await GetAsync(configure: request =>
        {
            if (reason == "authorization")
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "token");
            }
            else if (reason == "request no-store")
            {
                request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            }
        });

        await Assert.That(Directory.Exists(_dir)).IsFalse();
    }

    [Test]
    [Arguments(2)]
    [Arguments(-1)]
    public async Task Get_DamagedFile_IsDownloadedAgain(int keptBytes)
    {
        // Breaks if a damaged file throws, or if its ETag is sent and the 304 then returns a cut body.
        await GetAsync();
        var file = Directory.GetFiles(_dir).Single();
        var content = await File.ReadAllBytesAsync(file);
        await File.WriteAllBytesAsync(file, keptBytes < 0 ? content[..^1] : content[..keptBytes]);

        var (_, body, _) = await GetAsync();

        await Assert.That(body).IsEqualTo("v1 ü");
        await Assert.That(_server.SentETags).IsEquivalentTo(new[] { "", "" });
    }

    [Test]
    public async Task Prune_DeletesOnlyResponsesUnusedFor30Days()
    {
        // Breaks if files of removed apps stay forever, or if a 304 does not count as use.
        await GetAsync(path: "/used");
        await GetAsync(path: "/unused");
        _clock.Now = Start.AddDays(20);
        await GetAsync(path: "/used");
        _clock.Now = Start.AddDays(31);

        NewStore().Prune();

        await Assert.That(Directory.GetFiles(_dir).Length).IsEqualTo(1);
        _server.SentETags.Clear();
        await GetAsync(path: "/used");
        await Assert.That(_server.SentETags).IsEquivalentTo(new[] { "W/\"1\"" });
    }

    [Test]
    public async Task Prune_UnreadableFolder_DoesNotThrow()
    {
        // Breaks if a problem with the store stops the run: Prune runs before the table is printed.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await GetAsync();
        File.SetUnixFileMode(_dir, UnixFileMode.None);
        try
        {
            await Assert.That(() => NewStore().Prune()).ThrowsNothing();
        }
        finally
        {
            File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    [Arguments(true, "W/\"1\"")]
    [Arguments(false, "")]
    public async Task AddCheckerClient_SendsETagsOnlyWhenAsked(bool useETags, string expectedSecondETag)
    {
        // Breaks if the option is not wired, or if clients that did not ask for it store responses.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(NewStore());
        services.AddCheckerClient("test", "https://stub.test", 4, useETags: useETags);
        services.AddHttpClient("test").ConfigurePrimaryHttpMessageHandler(_server.NewHandler);
        await using var provider = services.BuildServiceProvider();
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("test");

        await client.GetStringAsync("/x");
        var body = await client.GetStringAsync("/x");

        await Assert.That(body).IsEqualTo("v1 ü");
        await Assert.That(_server.SentETags).IsEquivalentTo(new[] { "", expectedSecondETag });
    }

    private async Task<(HttpStatusCode Status, string Body, string? ContentType)> GetAsync(
        string path = "/x",
        string client = "test",
        Action<HttpRequestMessage>? configure = null)
    {
        // A new store and handler per call, like a new run of the app.
        using var http = new HttpClient(new ETagHandler(client, NewStore()) { InnerHandler = _server.NewHandler() });
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://stub.test{path}");
        configure?.Invoke(request);
        using var response = await http.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response.Content.Headers.ContentType?.ToString());
    }

    private HttpResponseStore NewStore() => new(_dir, _clock, NullLogger.Instance);

    /// <summary>A server with one resource that answers <c>304</c> when the request has its current ETag.</summary>
    private sealed class FakeServer
    {
        public string Body { get; set; } = "v1 ü";

        public string ETag { get; set; } = "W/\"1\"";

        public bool NoStore { get; set; }

        /// <summary>The <c>If-None-Match</c> value of every request, empty when it had none.</summary>
        public List<string> SentETags { get; } = [];

        public StubHttpMessageHandler NewHandler() =>
            new StubHttpMessageHandler()
                .WithResponder("/x", Answer)
                .WithResponder("/used", Answer)
                .WithResponder("/unused", Answer);

        private HttpResponseMessage Answer(HttpRequestMessage request)
        {
            var sent = request.Headers.TryGetValues("If-None-Match", out var values) ? string.Join(", ", values) : "";
            SentETags.Add(sent);
            var response = sent == ETag
                ? new HttpResponseMessage(HttpStatusCode.NotModified)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };
            response.Headers.TryAddWithoutValidation("ETag", ETag);
            response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = NoStore };
            return response;
        }
    }
}
