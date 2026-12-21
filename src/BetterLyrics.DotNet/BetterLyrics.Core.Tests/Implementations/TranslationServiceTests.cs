using BetterLyrics.Core.Implementations.Services;
using BetterLyrics.Core.Models.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;

namespace BetterLyrics.Core.Tests.Implementations;

[TestClass]
public sealed class TranslationServiceTests
{
    [TestMethod]
    [DataRow("{\"error\":\"zt is not supported\"}", "zt is not supported")]
    [DataRow("<html>proxy page</html>", "Bad Request")]
    public async Task LibreTranslateErrorPreservesStatusAndLanguagePair(string body, string reason)
    {
        var settings = new TestBootstrap.TestSettingsService { AppSettings = new AppSettings() };
        settings.AppSettings.TranslationSettings.IsLibreTranslateEnabled = true;
        settings.AppSettings.TranslationSettings.LibreTranslateServer = "https://example.invalid";
        using var handler = new RejectedRequest(body);
        var service = new TranslationService(settings, null!, handler, NullLogger<TranslationService>.Instance);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => service.TranslateTextAsync(
            "This is a plain English sentence used for language detection.", "fr", CancellationToken.None));
        Assert.AreEqual(HttpStatusCode.BadRequest, error.StatusCode);
        StringAssert.Contains(error.Message, "en → fr");
        StringAssert.Contains(error.Message, reason);
        Assert.IsFalse(error.Message.Contains("proxy page"));
    }

    private sealed class RejectedRequest(string body) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(body) });
    }
}
