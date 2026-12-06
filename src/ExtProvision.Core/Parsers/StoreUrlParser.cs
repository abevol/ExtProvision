using System.Text.Json;
using System.Text.RegularExpressions;
using ExtProvision.Core.Models;

namespace ExtProvision.Core.Parsers;

/// <summary>
/// 浏览器官方商店详情页 URL 与扩展 ID 解析器（支持 Chrome、Edge 与 Firefox AMO API v5）。
/// </summary>
public sealed partial class StoreUrlParser
{
    public const string ChromeWebStoreUpdateUrl = "https://clients2.google.com/service/update2/crx";
    public const string EdgeAddonsUpdateUrl = "https://edge.microsoft.com/extensionwebstorebase/v1/crx";

    private readonly HttpClient _httpClient;

    public StoreUrlParser(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
    }

    [GeneratedRegex(@"^[a-p]{32}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BareChromiumIdRegex();

    [GeneratedRegex(@"^https?://(chromewebstore\.google\.com|chrome\.google\.com/webstore)/detail/(?:[^/]+/)?(?<id>[a-p]{32})(?:[/?#]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChromeStoreUrlRegex();

    [GeneratedRegex(@"^https?://microsoftedge\.microsoft\.com/addons/detail/(?:[^/]+/)?(?<id>[a-p]{32})(?:[/?#]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EdgeStoreUrlRegex();

    [GeneratedRegex(@"^https?://addons\.mozilla\.org/(?:[^/]+/)?(?:firefox|android)/addon/(?<slug>[^/?#]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FirefoxAmoUrlRegex();

    [GeneratedRegex(@"^(\{[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\}|[a-zA-Z0-9._-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,})$", RegexOptions.CultureInvariant)]
    private static partial Regex GeckoIdRegex();

    /// <summary>
    /// 判断是否为合法的 32 位 Chromium 扩展 ID（a-p 字符集）。
    /// </summary>
    public static bool IsValidChromiumId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && BareChromiumIdRegex().IsMatch(id.Trim());

    /// <summary>
    /// 判断是否为合法的 Firefox Gecko ID（email 风格或大括号 UUID）。
    /// </summary>
    public static bool IsValidGeckoId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && GeckoIdRegex().IsMatch(id.Trim());

    /// <summary>
    /// 根据目标浏览器与输入内容（详情页 URL 或扩展 ID）解析扩展标识与商店更新地址。
    /// </summary>
    public async Task<StoreResolutionResult> ResolveAsync(
        BrowserFamily targetFamily,
        string input,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return new StoreResolutionResult
            {
                Success = false,
                TargetFamily = targetFamily,
                ErrorMessage = "输入不能为空。"
            };
        }

        string trimmed = input.Trim();

        if (targetFamily == BrowserFamily.Chrome)
        {
            return ResolveChromium(BrowserFamily.Chrome, trimmed, ChromeStoreUrlRegex(), ChromeWebStoreUpdateUrl, "Chrome 应用商店");
        }

        if (targetFamily == BrowserFamily.Edge)
        {
            return ResolveChromium(BrowserFamily.Edge, trimmed, EdgeStoreUrlRegex(), EdgeAddonsUpdateUrl, "Edge 外接程序商店");
        }

        return await ResolveFirefoxAsync(trimmed, cancellationToken).ConfigureAwait(false);
    }

    private static StoreResolutionResult ResolveChromium(
        BrowserFamily family,
        string trimmed,
        Regex urlRegex,
        string defaultUpdateUrl,
        string storeLabel)
    {
        if (BareChromiumIdRegex().IsMatch(trimmed))
        {
            return new StoreResolutionResult
            {
                Success = true,
                TargetFamily = family,
                ExtensionId = trimmed.ToLowerInvariant(),
                UpdateOrInstallUrl = defaultUpdateUrl
            };
        }

        var match = urlRegex.Match(trimmed);
        if (match.Success)
        {
            return new StoreResolutionResult
            {
                Success = true,
                TargetFamily = family,
                ExtensionId = match.Groups["id"].Value.ToLowerInvariant(),
                UpdateOrInstallUrl = defaultUpdateUrl
            };
        }

        return new StoreResolutionResult
        {
            Success = false,
            TargetFamily = family,
            ErrorMessage = $"无法从输入中提取有效的 32 位扩展 ID，请提供 {storeLabel} 详情页 URL 或 32 位 a-p 扩展 ID。"
        };
    }

    private async Task<StoreResolutionResult> ResolveFirefoxAsync(string trimmed, CancellationToken cancellationToken)
    {
        if (IsValidGeckoId(trimmed))
        {
            return new StoreResolutionResult
            {
                Success = true,
                TargetFamily = BrowserFamily.Firefox,
                ExtensionId = trimmed,
                UpdateOrInstallUrl = $"https://addons.mozilla.org/firefox/downloads/latest/{Uri.EscapeDataString(trimmed)}/latest.xpi"
            };
        }

        var amoMatch = FirefoxAmoUrlRegex().Match(trimmed);
        if (!amoMatch.Success)
        {
            return new StoreResolutionResult
            {
                Success = false,
                TargetFamily = BrowserFamily.Firefox,
                ErrorMessage = "请输入有效的 Firefox Add-ons 详情页 URL 或 Gecko ID（如 uBlock0@raymondhill.net 或 {UUID}）。"
            };
        }

        string slug = Uri.UnescapeDataString(amoMatch.Groups["slug"].Value);
        string apiUrl = $"https://addons.mozilla.org/api/v5/addons/addon/{Uri.EscapeDataString(slug)}/";

        try
        {
            using var response = await _httpClient.GetAsync(apiUrl, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new StoreResolutionResult
                {
                    Success = false,
                    RequiresManualGeckoId = true,
                    TargetFamily = BrowserFamily.Firefox,
                    ExtractedSlug = slug,
                    UpdateOrInstallUrl = $"https://addons.mozilla.org/firefox/downloads/latest/{Uri.EscapeDataString(slug)}/latest.xpi",
                    ErrorMessage = $"AMO API 查询失败（HTTP {(int)response.StatusCode}），已提取 slug“{slug}”，请手动补充 Gecko ID。"
                };
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = doc.RootElement;

            string? guid = root.TryGetProperty("guid", out var guidEl) ? guidEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(guid))
            {
                return new StoreResolutionResult
                {
                    Success = false,
                    RequiresManualGeckoId = true,
                    TargetFamily = BrowserFamily.Firefox,
                    ExtractedSlug = slug,
                    ErrorMessage = $"AMO 返回数据缺少 guid，请手动填写 slug“{slug}”对应的 Gecko ID。"
                };
            }

            string? name = ExtractAmoLocalizedText(root, "name");
            string installUrl = ExtractAmoLatestXpiUrl(root)
                ?? $"https://addons.mozilla.org/firefox/downloads/latest/{Uri.EscapeDataString(slug)}/latest.xpi";

            return new StoreResolutionResult
            {
                Success = true,
                TargetFamily = BrowserFamily.Firefox,
                ExtensionId = guid,
                Name = name,
                ExtractedSlug = slug,
                UpdateOrInstallUrl = installUrl
            };
        }
        catch (Exception ex)
        {
            return new StoreResolutionResult
            {
                Success = false,
                RequiresManualGeckoId = true,
                TargetFamily = BrowserFamily.Firefox,
                ExtractedSlug = slug,
                UpdateOrInstallUrl = $"https://addons.mozilla.org/firefox/downloads/latest/{Uri.EscapeDataString(slug)}/latest.xpi",
                ErrorMessage = $"离线或网络异常（{ex.Message}），已提取 slug“{slug}”，请手动输入 Gecko ID 兜底。"
            };
        }
    }

    private static string? ExtractAmoLocalizedText(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var el))
        {
            return null;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            return el.GetString();
        }

        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "zh-CN", "en-US" })
            {
                if (el.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
                {
                    return val.GetString();
                }
            }

            foreach (var prop in el.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    return prop.Value.GetString();
                }
            }
        }

        return null;
    }

    private static string? ExtractAmoLatestXpiUrl(JsonElement root)
    {
        if (root.TryGetProperty("current_version", out var ver) &&
            ver.ValueKind == JsonValueKind.Object &&
            ver.TryGetProperty("file", out var fileEl) &&
            fileEl.ValueKind == JsonValueKind.Object &&
            fileEl.TryGetProperty("url", out var urlEl))
        {
            return urlEl.GetString();
        }

        return null;
    }
}
