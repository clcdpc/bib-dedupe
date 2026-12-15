using System;
using System.Globalization;
using Clc.BibDedupe.Web.Options;
using Microsoft.Extensions.Options;

namespace Clc.BibDedupe.Web.Services;

public class BibliographicLinkBuilder(
    IOptions<BibliographicRecordLinkOptions> options,
    IHttpContextAccessor accessor) : IBibliographicLinkBuilder
{
    public string? BuildLink(int bibId)
    {
        var template = options.Value.UrlTemplate;

        if (string.IsNullOrWhiteSpace(template))
        {
            return null;
        }

        var link = FormatLink(template, bibId);
        if (link.StartsWith('/') || Uri.TryCreate(link, UriKind.Absolute, out _))
            return link;

        // Resolve as on the canonical Pair List, independent of the current page and its trailing slash.
        var pathBase = accessor.HttpContext?.Request.PathBase.ToUriComponent().TrimEnd('/');
        if (link.StartsWith('?') || link.StartsWith('#'))
            return pathBase + "/Pairs" + link;

        return pathBase + "/" + (link.StartsWith("~/", StringComparison.Ordinal) ? link[2..] : link);
    }

    private static string FormatLink(string template, int bibId)
    {
        var bibIdValue = bibId.ToString(CultureInfo.InvariantCulture);

        if (template.Contains(BibliographicRecordLinkOptions.Placeholder, StringComparison.Ordinal))
        {
            return template.Replace(BibliographicRecordLinkOptions.Placeholder, bibIdValue, StringComparison.Ordinal);
        }

        if (template.Contains("{0}", StringComparison.Ordinal))
        {
            return string.Format(CultureInfo.InvariantCulture, template, bibId);
        }

        return string.Concat(template, bibIdValue);
    }
}
