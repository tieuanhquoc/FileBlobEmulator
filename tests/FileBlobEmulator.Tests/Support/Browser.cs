using System.Net;
using System.Net.Http.Json;
using Azure.Core.Pipeline;

namespace FileBlobEmulator.Tests.Support;

/// <summary>Sends requests to the port of the web page like the page in a browser, with the cookies it was given.</summary>
internal sealed class Browser : IDisposable
{
    private readonly CookieContainer _cookies = new();
    private readonly Uri _address;

    public Browser(EmulatorProcess server)
    {
        _address = new Uri($"{(server.Https ? "https" : "http")}://127.0.0.1:{server.UiPort}");
        var handler = server.CreateHandler();
        handler.CookieContainer = _cookies;
        Http = new HttpClient(handler) { BaseAddress = _address };
    }

    public HttpClient Http { get; }
    public string Cookie => _cookies.GetCookieHeader(_address);

    public static async Task<Browser> SignedInAsync(EmulatorProcess server)
    {
        var browser = new Browser(server);
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(TestAccount.Key));
        return browser;
    }

    public async Task<HttpStatusCode> SignInAsync(string key, string? account = null)
    {
        using var response = await SendAsync(HttpMethod.Post, "/api/session", JsonContent.Create(new { key, account }));
        return response.StatusCode;
    }

    public async Task<HttpStatusCode> StatusAsync(HttpMethod method, string path, params (string Name, string Value)[] headers)
    {
        using var response = await SendAsync(method, path, null, headers);
        return response.StatusCode;
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = content };
        foreach (var (name, value) in headers is [] ? [("Sec-Fetch-Site", "same-origin")] : headers)
            request.Headers.TryAddWithoutValidation(name, value);
        return await Http.SendAsync(request);
    }

    public Uri Endpoint(string service) => new(_address, $"/api/{service}/{TestAccount.Name}");
    public T Options<T>(T options) where T : Azure.Core.ClientOptions => ClientDefaults.Apply(options, new HttpClientTransport(Http));

    public void Dispose() => Http.Dispose();
}
