// File: OpenModulePlatform.Web.ContentWebAppModule/Services/ContentRenderer.cs
using Markdig;
using Microsoft.Extensions.Localization;
using OpenModulePlatform.Web.ContentWebAppModule.Localization;
using OpenModulePlatform.Web.ContentWebAppModule.Models;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;

namespace OpenModulePlatform.Web.ContentWebAppModule.Services;

public sealed partial class ContentRenderer
{
    private static readonly MarkdownPipeline MarkdownPipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();

    private static readonly HtmlEncoder DefaultHtmlEncoder = HtmlEncoder.Default;

    private readonly HtmlContentFileLoader _htmlFileLoader;
    private readonly ServerReportRenderer _serverReportRenderer;
    private readonly IStringLocalizer<ContentWebAppModuleResource> _localizer;

    public ContentRenderer(
        HtmlContentFileLoader htmlFileLoader,
        ServerReportRenderer serverReportRenderer,
        IStringLocalizer<ContentWebAppModuleResource> localizer)
    {
        _htmlFileLoader = htmlFileLoader;
        _serverReportRenderer = serverReportRenderer;
        _localizer = localizer;
    }

    public async Task<string> RenderToHtmlAsync(
        string content,
        string? contentType,
        string? serverReportKey,
        string serverReportScriptUrl,
        CancellationToken ct)
    {
        var format = ContentTypes.Normalize(contentType);
        if (format == ContentTypes.ServerReport)
        {
            return await _serverReportRenderer.RenderAsync(serverReportKey, ct);
        }

        if (format == ContentTypes.HtmlFile)
        {
            return await RenderHtmlFileAsync(serverReportKey, serverReportScriptUrl, ct);
        }

        var expandedContent = await ExpandServerReportShortcodesAsync(content ?? string.Empty, serverReportScriptUrl, ct);
        return format switch
        {
            ContentTypes.Html => expandedContent,
            _ => Markdown.ToHtml(expandedContent, MarkdownPipeline)
        };
    }

    /// <summary>
    /// The keys of the server reports the page shows when it is rendered,
    /// directly or through shortcodes in its body or HTML file.
    /// </summary>
    public async Task<IReadOnlyCollection<string>> GetReferencedReportKeysAsync(
        string? content,
        string? contentType,
        string? contentKey,
        CancellationToken ct)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var format = ContentTypes.Normalize(contentType);
        if (format == ContentTypes.ServerReport)
        {
            if (!string.IsNullOrWhiteSpace(contentKey))
            {
                keys.Add(contentKey.Trim());
            }

            return keys;
        }

        if (format == ContentTypes.HtmlFile)
        {
            try
            {
                content = await _htmlFileLoader.LoadAsync(contentKey, ct).ConfigureAwait(false);
            }
            catch (HtmlContentFileException)
            {
                // Rendering shows an error for such a page and no report.
                return keys;
            }
        }

        foreach (Match match in ServerReportShortcodeRegex().Matches(content ?? string.Empty))
        {
            keys.Add(match.Groups["key"].Value);
        }

        return keys;
    }

    private async Task<string> RenderHtmlFileAsync(string? htmlFileKey, string serverReportScriptUrl, CancellationToken ct)
    {
        try
        {
            var content = await _htmlFileLoader.LoadAsync(htmlFileKey, ct).ConfigureAwait(false);
            return await ExpandServerReportShortcodesAsync(content, serverReportScriptUrl, ct).ConfigureAwait(false);
        }
        catch (HtmlContentFileException ex)
        {
            // R8-P5-4: end users see this block, and both the heading and the message
            // were English regardless of the requested culture.
            return "<section class=\"server-report server-report--error\"><h2>"
                + DefaultHtmlEncoder.Encode(_localizer["HTML content file unavailable"].Value)
                + "</h2><p>"
                + DefaultHtmlEncoder.Encode(ContentWebAppTextLocalizer.Display(_localizer, ex.Message))
                + "</p></section>";
        }
    }

    private async Task<string> ExpandServerReportShortcodesAsync(string content, string serverReportScriptUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(content)
            || content.IndexOf("[DB", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return content;
        }

        var matches = ServerReportShortcodeRegex().Matches(content);
        if (matches.Count == 0)
        {
            return content;
        }

        var result = new StringBuilder(content.Length);
        var lastIndex = 0;
        foreach (Match match in matches)
        {
            result.Append(content, lastIndex, match.Index - lastIndex);
            result.AppendLine();
            var key = match.Groups["key"].Value;
            if (match.Groups["script"].Success)
            {
                result.Append(await _serverReportRenderer.RenderJavaScriptAsync(
                    key,
                    match.Groups["variable"].Success ? match.Groups["variable"].Value : null,
                    serverReportScriptUrl,
                    ct));
            }
            else
            {
                result.Append(await _serverReportRenderer.RenderAsync(key, ct));
            }

            result.AppendLine();
            lastIndex = match.Index + match.Length;
        }

        result.Append(content, lastIndex, content.Length - lastIndex);
        return result.ToString();
    }

    [GeneratedRegex("""\[\s*DB\\?_JSON(?<script>\\?_SCRIPT)?\s*=\s*["'](?<key>[a-zA-Z0-9_-]+)["'](?:\s+(?:variable|var|name)\s*=\s*["'](?<variable>[A-Za-z_][A-Za-z0-9_]{0,127})["'])?\s*\]""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServerReportShortcodeRegex();
}
