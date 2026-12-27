using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ChatFerry.Tests;

/// <summary>A recorded outgoing request, so tests can assert on what the bridge actually sent.</summary>
internal sealed record RecordedRequest(string Method, string Url, string Body, string Authorization)
{
    /// <summary>The trailing path segment — the OneBot action name, or a shim route.</summary>
    public string LastSegment => Url.Split('?')[0].Split('/')[^1];

    public bool UrlContains(string fragment) => Url.Contains(fragment, StringComparison.Ordinal);
}

/// <summary>An <see cref="HttpMessageHandler"/> that answers from a delegate and records requests.</summary>
internal sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _respond;

    public StubHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond)
    {
        _respond = respond ?? throw new ArgumentNullException(nameof(respond));
    }

    public List<RecordedRequest> Requests { get; } = new();

    public RecordedRequest Last => Requests[^1];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null
            ? ""
            : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        Requests.Add(new RecordedRequest(
            request.Method.Method,
            request.RequestUri?.ToString() ?? "",
            body,
            request.Headers.Authorization?.ToString() ?? ""));

        return _respond(request, body);
    }

    public static HttpResponseMessage Json(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }

    public static HttpResponseMessage Status(HttpStatusCode code, string body)
    {
        return new HttpResponseMessage(code)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/plain"),
        };
    }
}
