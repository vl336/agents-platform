using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Shared.Protocol;

namespace PodRunner.Integrations;

public sealed record GoogleDocContent(
    string DocumentId,
    string Title,
    string PlainText);

public interface IGoogleDocsClient
{
    Task<GoogleDocContent> GetDocumentAsync(string documentId, CancellationToken cancellationToken = default);
    Task AppendTextAsync(string documentId, string text, CancellationToken cancellationToken = default);
    Task ReplaceAllTextAsync(string documentId, string findText, string replaceText, CancellationToken cancellationToken = default);
}

/// <summary>
/// Google Docs REST API client used inside sandbox Pods with the ephemeral OAuth access token
/// issued by ControlPlane (completely independent from the <c>agy</c> harness account).
/// Routes HTTP traffic through the validated proxy environment (<c>sing-box</c>) when configured.
/// </summary>
public sealed partial class GoogleDocsClient : IGoogleDocsClient, IDisposable
{
    private readonly GoogleWorkspacePodConfig _config;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    [GeneratedRegex(@"^[a-zA-Z0-9_-]{4,128}$", RegexOptions.Compiled)]
    private static partial Regex DocumentIdRegex();

    public GoogleDocsClient(
        GoogleWorkspacePodConfig config,
        IReadOnlyDictionary<string, string>? proxyEnvironment = null,
        HttpClient? httpClient = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        ArgumentException.ThrowIfNullOrWhiteSpace(config.AccessToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.DocsApiBaseUrl);

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            };

            try
            {
                if (proxyEnvironment is not null &&
                    (proxyEnvironment.TryGetValue("HTTPS_PROXY", out var proxyRaw) ||
                     proxyEnvironment.TryGetValue("HTTP_PROXY", out proxyRaw)) &&
                    !string.IsNullOrWhiteSpace(proxyRaw))
                {
                    if (!Uri.TryCreate(proxyRaw.Trim(), UriKind.Absolute, out var proxyUri))
                    {
                        throw new ArgumentException($"Invalid proxy URI in ProxyEnvironment: '{proxyRaw}'.", nameof(proxyEnvironment));
                    }

                    var (cleanProxyUri, credentials) = SplitProxyCredentials(proxyUri);
                    handler.UseProxy = true;
                    handler.Proxy = new WebProxy(cleanProxyUri)
                    {
                        BypassProxyOnLocal = false,
                        Credentials = credentials
                    };
                }
                else
                {
                    handler.UseProxy = false;
                }
            }
            catch
            {
                handler.Dispose();
                throw;
            }

            _httpClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            _ownsHttpClient = true;
        }
    }

    public async Task<GoogleDocContent> GetDocumentAsync(string documentId, CancellationToken cancellationToken = default)
    {
        ValidateDocumentId(documentId);

        var url = $"{_config.DocsApiBaseUrl.TrimEnd('/')}/v1/documents/{documentId}";
        using var request = CreateAuthorizedRequest(HttpMethod.Get, url);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Google Docs GET '{documentId}' failed with HTTP {(int)response.StatusCode}.",
                null,
                response.StatusCode);
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var title = root.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String
            ? titleProp.GetString() ?? string.Empty
            : string.Empty;

        var text = ExtractPlainText(root);
        return new GoogleDocContent(documentId, title, text);
    }

    public async Task AppendTextAsync(string documentId, string text, CancellationToken cancellationToken = default)
    {
        ValidateDocumentId(documentId);
        ArgumentNullException.ThrowIfNull(text);

        var url = $"{_config.DocsApiBaseUrl.TrimEnd('/')}/v1/documents/{documentId}:batchUpdate";
        var payload = new
        {
            requests = new object[]
            {
                new
                {
                    insertText = new
                    {
                        text,
                        endOfSegmentLocation = new { }
                    }
                }
            }
        };

        using var request = CreateAuthorizedRequest(HttpMethod.Post, url);
        request.Content = JsonContent.Create(payload);

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Google Docs batchUpdate (append) on '{documentId}' failed with HTTP {(int)response.StatusCode}.",
                null,
                response.StatusCode);
        }
    }

    public async Task ReplaceAllTextAsync(
        string documentId,
        string findText,
        string replaceText,
        CancellationToken cancellationToken = default)
    {
        ValidateDocumentId(documentId);
        ArgumentException.ThrowIfNullOrEmpty(findText);
        ArgumentNullException.ThrowIfNull(replaceText);

        var url = $"{_config.DocsApiBaseUrl.TrimEnd('/')}/v1/documents/{documentId}:batchUpdate";
        var payload = new
        {
            requests = new object[]
            {
                new
                {
                    replaceAllText = new
                    {
                        containsText = new
                        {
                            text = findText,
                            matchCase = true
                        },
                        replaceText
                    }
                }
            }
        };

        using var request = CreateAuthorizedRequest(HttpMethod.Post, url);
        request.Content = JsonContent.Create(payload);

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Google Docs batchUpdate (replaceAllText) on '{documentId}' failed with HTTP {(int)response.StatusCode}.",
                null,
                response.StatusCode);
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, string url)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.AccessToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }

    private static void ValidateDocumentId(string documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId) || !DocumentIdRegex().IsMatch(documentId))
        {
            throw new ArgumentException($"Invalid Google Docs document ID '{documentId}'.", nameof(documentId));
        }
    }

    private static (Uri CleanUri, NetworkCredential? Credentials) SplitProxyCredentials(Uri proxyUri)
    {
        if (string.IsNullOrEmpty(proxyUri.UserInfo))
        {
            return (proxyUri, null);
        }

        var parts = proxyUri.UserInfo.Split(':', 2);
        var user = Uri.UnescapeDataString(parts[0]);
        var pass = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
        var builder = new UriBuilder(proxyUri) { UserName = string.Empty, Password = string.Empty };
        return (builder.Uri, new NetworkCredential(user, pass));
    }

    private static string ExtractPlainText(JsonElement root)
    {
        if (!root.TryGetProperty("body", out var body) ||
            body.ValueKind != JsonValueKind.Object ||
            !body.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        ExtractStructuralElements(content, sb);
        return sb.ToString();
    }

    private static void ExtractStructuralElements(JsonElement contentArray, StringBuilder sb)
    {
        foreach (var structural in contentArray.EnumerateArray())
        {
            if (structural.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (structural.TryGetProperty("paragraph", out var paragraph) &&
                paragraph.ValueKind == JsonValueKind.Object &&
                paragraph.TryGetProperty("elements", out var elements) &&
                elements.ValueKind == JsonValueKind.Array)
            {
                foreach (var elem in elements.EnumerateArray())
                {
                    if (elem.ValueKind == JsonValueKind.Object &&
                        elem.TryGetProperty("textRun", out var textRun) &&
                        textRun.ValueKind == JsonValueKind.Object &&
                        textRun.TryGetProperty("content", out var textProp) &&
                        textProp.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(textProp.GetString());
                    }
                }
            }
            else if (structural.TryGetProperty("table", out var table) &&
                     table.ValueKind == JsonValueKind.Object &&
                     table.TryGetProperty("tableRows", out var rows) &&
                     rows.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in rows.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Object ||
                        !row.TryGetProperty("tableCells", out var cells) ||
                        cells.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var cell in cells.EnumerateArray())
                    {
                        if (cell.ValueKind == JsonValueKind.Object &&
                            cell.TryGetProperty("content", out var cellContent) &&
                            cellContent.ValueKind == JsonValueKind.Array)
                        {
                            ExtractStructuralElements(cellContent, sb);
                        }
                    }
                }
            }
            else if (structural.TryGetProperty("tableOfContents", out var toc) &&
                     toc.ValueKind == JsonValueKind.Object &&
                     toc.TryGetProperty("content", out var tocContent) &&
                     tocContent.ValueKind == JsonValueKind.Array)
            {
                ExtractStructuralElements(tocContent, sb);
            }
        }
    }
}
