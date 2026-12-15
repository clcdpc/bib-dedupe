using System.Net;
using System.Text.Json;
using Clc.BibDedupe.Web.Models;
using Clc.Polaris.Api;
using Clc.Polaris.Api.Models;

namespace Clc.BibDedupe.Web.Services;

public class PapiRecordLoader(IPapiClient papi) : IRecordLoader
{
    public Task<(RecordData Left, RecordData Right)> LoadAsync(int leftBibId, int rightBibId)
    {
        var bibRows = papi.Synch_BibsByIdGet(new[] { leftBibId, rightBibId }, includeItems: false).Data.GetBibsByIDRows;
        return Task.FromResult((LoadRecord(leftBibId, bibRows.First().BibliographicRecordXML),
            LoadRecord(rightBibId, bibRows.Last().BibliographicRecordXML)));
    }

    public HoldingsOutcome CheckHoldings(int bibId) => ReadHoldings(bibId).Outcome;

    private RecordData LoadRecord(int bibId, string xml)
    {
        var (outcome, rows) = ReadHoldings(bibId);
        return new RecordData
        {
            BibXml = xml,
            Holdings = outcome,
            Items = rows.Select(r => new Dictionary<string, string>
            {
                ["AssignedBranch"] = r.LocationName ?? string.Empty,
                ["Collection"] = r.CollectionName ?? string.Empty,
                ["MaterialType"] = r.MaterialType ?? string.Empty,
                ["ShelfLocation"] = r.ShelfLocation ?? string.Empty,
                ["CallNumber"] = r.CallNumber ?? string.Empty,
                ["CircStatus"] = r.CircStatus ?? string.Empty,
                ["Barcode"] = r.Barcode ?? string.Empty
            }).ToList()
        };
    }

    private (HoldingsOutcome Outcome, List<BibHoldingsGetRow> Rows) ReadHoldings(int bibId)
    {
        try
        {
            var response = papi.HoldingsGet(bibId);
            if (response is
                {
                    Exception: null, Response: { StatusCode: HttpStatusCode.OK, IsSuccessStatusCode: true } http,
                    Data: { BibHoldingsGetRows: { } rows } data
                } &&
                string.IsNullOrWhiteSpace(data.ErrorMessage) && rows.All(row => row is not null) &&
                (data.PAPIErrorCode == 0 || data.PAPIErrorCode == rows.Count) &&
                CompleteResponse(http.Content, data.PAPIErrorCode, rows.Count))
            {
                return (rows.Count == 0 ? HoldingsOutcome.Empty : HoldingsOutcome.HasItems, rows);
            }
        }
        catch (Exception)
        {
            // The synchronous PAPI client can throw instead of returning a failed response.
            // Keep the other pane usable and never grant eligibility from fallback data.
        }

        return (HoldingsOutcome.Unknown, []);
    }

    // The client defaults missing integer properties to zero and accepts repeated JSON keys.
    private static bool CompleteResponse(string? content, int code, int count)
    {
        if (string.IsNullOrWhiteSpace(content)) return false;
        using var json = JsonDocument.Parse(content);
        var root = json.RootElement;
        return root.ValueKind == JsonValueKind.Object &&
            root.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() ==
                root.EnumerateObject().Count() &&
            root.TryGetProperty("PAPIErrorCode", out var status) && status.ValueKind == JsonValueKind.Number &&
            status.TryGetInt32(out var value) && value == code &&
            root.TryGetProperty("BibHoldingsGetRows", out var rows) && rows.ValueKind == JsonValueKind.Array &&
            rows.GetArrayLength() == count;
    }
}
