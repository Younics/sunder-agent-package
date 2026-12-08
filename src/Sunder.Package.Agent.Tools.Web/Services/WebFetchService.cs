using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Json;
using AngleSharp.Html.Parser;

namespace Sunder.Package.Agent.Tools.Web.Services;

public sealed class WebFetchService
{
    private const int DefaultTimeoutSeconds = 30;
    private const int MaxTimeoutSeconds = 120;
    private const int MaxRedirects = 5;
    private const int MaxResponseBytes = 5 * 1024 * 1024;
    private const int MaxContentLength = 20000;

    private readonly WebUrlNetworkPolicy _networkPolicy;
    private readonly IWebFetchHttpClientFactory _httpClientFactory;

    public WebFetchService()
        : this(
            new WebUrlNetworkPolicy(new SystemWebHostResolver()),
            new PinnedWebFetchHttpClientFactory())
    {
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal WebFetchService(WebUrlNetworkPolicy networkPolicy, IWebFetchHttpClientFactory httpClientFactory)
    {
        _networkPolicy = networkPolicy;
        _httpClientFactory = httpClientFactory;
    }

    public async Task<WebFetchResult> FetchAsync(string url, string format, int? timeoutSeconds, CancellationToken cancellationToken)
    {
        var originalUri = new Uri(url, UriKind.Absolute);
        var currentUri = originalUri;
        var redirectCount = 0;
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds ?? DefaultTimeoutSeconds, 1, MaxTimeoutSeconds)));
        var requestCancellationToken = timeoutSource.Token;

        while (true)
        {
            var destination = await _networkPolicy.ValidateAndResolveAsync(currentUri, requestCancellationToken).ConfigureAwait(false);
            using var httpClient = _httpClientFactory.CreateClient(destination);
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.TryAddWithoutValidation("User-Agent", "Sunder/1.0");

            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                requestCancellationToken).ConfigureAwait(false);

            if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
            {
                if (redirectCount >= MaxRedirects)
                {
                    throw new WebNetworkPolicyException($"The web fetch exceeded the maximum of {MaxRedirects} redirects.");
                }

                currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                redirectCount++;
                continue;
            }

            response.EnsureSuccessStatusCode();

            var declaredType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            if (declaredType is not null && !IsTextual(declaredType))
                throw new UnsupportedWebContentException(declaredType);

            await using var stream = await response.Content.ReadAsStreamAsync(requestCancellationToken).ConfigureAwait(false);
            using var memoryStream = new MemoryStream();
            var buffer = new byte[8192];
            var wasTruncated = false;
            while (true)
            {
                var read = await stream.ReadAsync(buffer, requestCancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (memoryStream.Length + read > MaxResponseBytes)
                {
                    memoryStream.Write(buffer, 0, MaxResponseBytes - (int)memoryStream.Length);
                    wasTruncated = true;
                    break;
                }

                memoryStream.Write(buffer, 0, read);
            }

            var bytes = memoryStream.GetBuffer().AsSpan(0, (int)memoryStream.Length);
            if (bytes.Contains((byte)0) || bytes.StartsWith("%PDF-"u8) || bytes.StartsWith("GIF89a"u8)
                || bytes.StartsWith("GIF87a"u8) || bytes is [0xff, 0xd8, 0xff, ..])
                throw new UnsupportedWebContentException($"{declaredType ?? "unspecified"} (binary body)");
            var rawContent = declaredType is null ? ReadUndeclaredText(bytes, wasTruncated) : Encoding.UTF8.GetString(bytes);
            var contentType = declaredType ?? "text/plain";
            string? title = null;
            var renderedContent = rawContent;
            if (contentType is "text/html" or "application/xhtml+xml")
            {
                // Parse only the received bytes; subresources and scripts must never make another request.
                using var document = await new HtmlParser().ParseDocumentAsync(rawContent, requestCancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(document.Title))
                    title = document.Title.Length <= 256 ? document.Title : document.Title[..256];
                if (!format.Equals("html", StringComparison.OrdinalIgnoreCase))
                    renderedContent = WebPageText.Render(document.Body, currentUri, title,
                        format.Equals("markdown", StringComparison.OrdinalIgnoreCase), MaxContentLength + 1, requestCancellationToken);
            }
            else if (format.Equals("markdown", StringComparison.OrdinalIgnoreCase))
                renderedContent = WebPageText.CodeBlock(rawContent, "text");

            if (renderedContent.Length > MaxContentLength)
            {
                wasTruncated = true;
                renderedContent = renderedContent[..MaxContentLength];
                if (char.IsHighSurrogate(renderedContent[^1])) renderedContent = renderedContent[..^1];
            }

            var finalUrl = currentUri.ToString();
            var payload = JsonSerializer.Serialize(new
            {
                url,
                finalUrl,
                title,
                contentType,
                format,
                wasTruncated,
                content = renderedContent,
            });

            return new WebFetchResult(
                Summary: string.IsNullOrWhiteSpace(title) ? $"Fetched {finalUrl}" : $"Fetched '{title}'",
                Content: renderedContent,
                StructuredPayloadJson: payload,
                Title: title,
                FinalUrl: finalUrl,
                ContentType: contentType,
                WasTruncated: wasTruncated);
        }
    }

    private static bool IsRedirect(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.MultipleChoices
            or HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool IsTextual(string type)
        => type.StartsWith("text/", StringComparison.Ordinal)
           || type is "application/json" or "application/xml" or "application/javascript"
               or "application/yaml" or "application/x-yaml" or "application/x-www-form-urlencoded"
           || type.StartsWith("application/", StringComparison.Ordinal)
                && (type.EndsWith("+json", StringComparison.Ordinal) || type.EndsWith("+xml", StringComparison.Ordinal));

    private static string ReadUndeclaredText(ReadOnlySpan<byte> bytes, bool truncated)
    {
        var offset = 0;
        while (offset < bytes.Length)
        {
            var status = Rune.DecodeFromUtf8(bytes[offset..], out var rune, out var length);
            if (truncated && status == OperationStatus.NeedMoreData) break;
            if (status != OperationStatus.Done || (Rune.IsControl(rune) && rune.Value is not ('\t' or '\r' or '\n' or '\f')))
                throw new UnsupportedWebContentException("unspecified (binary body)");
            offset += length;
        }
        return Encoding.UTF8.GetString(bytes[..offset]);
    }
}

internal sealed class UnsupportedWebContentException(string mediaType)
    : Exception($"Web fetch does not support content type {mediaType}.");

public sealed record WebFetchResult(
    string Summary,
    string Content,
    string StructuredPayloadJson,
    string? Title,
    string FinalUrl,
    string ContentType,
    bool WasTruncated);
