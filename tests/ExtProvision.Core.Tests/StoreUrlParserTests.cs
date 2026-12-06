using System.Net;
using System.Text;
using ExtProvision.Core.Models;
using ExtProvision.Core.Parsers;
using Xunit;

namespace ExtProvision.Core.Tests;

public sealed class StoreUrlParserTests
{
    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }

    [Fact]
    public async Task ResolvesChromeAndEdgeStoreUrlsAndBareIds()
    {
        var parser = new StoreUrlParser(new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));

        string id = "cjpalhdlnbpafiamejdnhcphjbkeiagm";
        var chromeRes = await parser.ResolveAsync(
            BrowserFamily.Chrome,
            $"https://chromewebstore.google.com/detail/ublock-origin/{id}?hl=zh-CN");

        Assert.True(chromeRes.Success);
        Assert.Equal(id, chromeRes.ExtensionId);
        Assert.Equal(StoreUrlParser.ChromeWebStoreUpdateUrl, chromeRes.UpdateOrInstallUrl);

        var edgeRes = await parser.ResolveAsync(
            BrowserFamily.Edge,
            $"https://microsoftedge.microsoft.com/addons/detail/ublock-origin/{id}");

        Assert.True(edgeRes.Success);
        Assert.Equal(id, edgeRes.ExtensionId);
        Assert.Equal(StoreUrlParser.EdgeAddonsUpdateUrl, edgeRes.UpdateOrInstallUrl);
    }

    [Fact]
    public async Task ResolvesFirefoxAmoUrlViaApiV5_AndFallsBackGracefullyWhenOffline()
    {
        var okClient = new HttpClient(new StubHttpMessageHandler(req =>
        {
            Assert.Contains("/api/v5/addons/addon/ublock-origin/", req.RequestUri!.ToString());
            const string payload = """
            {
              "guid": "uBlock0@raymondhill.net",
              "name": { "zh-CN": "uBlock Origin" },
              "current_version": {
                "file": { "url": "https://addons.mozilla.org/firefox/downloads/file/4321/ublock_origin.xpi" }
              }
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
        }));

        var okParser = new StoreUrlParser(okClient);
        var okRes = await okParser.ResolveAsync(BrowserFamily.Firefox, "https://addons.mozilla.org/zh-CN/firefox/addon/ublock-origin/");
        Assert.True(okRes.Success);
        Assert.Equal("uBlock0@raymondhill.net", okRes.ExtensionId);
        Assert.Equal("uBlock Origin", okRes.Name);
        Assert.Equal("https://addons.mozilla.org/firefox/downloads/file/4321/ublock_origin.xpi", okRes.UpdateOrInstallUrl);

        var offlineClient = new HttpClient(new StubHttpMessageHandler(_ => throw new HttpRequestException("offline")));
        var offlineParser = new StoreUrlParser(offlineClient);
        var offlineRes = await offlineParser.ResolveAsync(BrowserFamily.Firefox, "https://addons.mozilla.org/en-US/firefox/addon/darkreader/");

        Assert.False(offlineRes.Success);
        Assert.True(offlineRes.RequiresManualGeckoId);
        Assert.Equal("darkreader", offlineRes.ExtractedSlug);
    }
}
