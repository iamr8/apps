using System.Security.Authentication;

using Microsoft.Extensions.DependencyInjection;

namespace apps.Tests;

/// <summary>
/// Tests the retry rules of the resilience pipeline that <c>AddCheckerClient</c> builds.
/// </summary>
public class HttpClientRegistrationTests
{
    [Test]
    public async Task Retry_UntrustedCertificate_FailsOnFirstAttempt()
    {
        // Breaks if a TLS trust failure is retried: it never heals between attempts, and each retry adds a backoff.
        var handler = new FailingHandler(() => new HttpRequestException(
            HttpRequestError.SecureConnectionError,
            "The SSL connection could not be established.",
            new AuthenticationException("The remote certificate is invalid.")));
        using var client = BuildClient(handler);

        await Assert.That(async () => await client.GetAsync("/")).Throws<HttpRequestException>();

        await Assert.That(handler.Attempts).IsEqualTo(1);
    }

    [Test]
    public async Task Retry_ConnectionError_IsRetried()
    {
        var handler = new FailingHandler(() => new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused"));
        using var client = BuildClient(handler);

        await Assert.That(async () => await client.GetAsync("/")).Throws<HttpRequestException>();

        await Assert.That(handler.Attempts).IsEqualTo(4);
    }

    private static HttpClient BuildClient(HttpMessageHandler primary)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCheckerClient("test", "https://stub.test", 4);
        services.AddHttpClient("test").ConfigurePrimaryHttpMessageHandler(() => primary);
        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient("test");
    }

    private sealed class FailingHandler(Func<Exception> failure) : HttpMessageHandler
    {
        private int _attempts;

        public int Attempts => _attempts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);
            return Task.FromException<HttpResponseMessage>(failure());
        }
    }
}
