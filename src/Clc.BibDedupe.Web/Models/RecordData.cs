using System.Collections.Generic;

namespace Clc.BibDedupe.Web.Models;

public enum HoldingsOutcome { Unknown, Empty, HasItems }

public class RecordData
{
    public HoldingsOutcome Holdings { get; set; }
    public string BibXml { get; set; } = string.Empty;
    public List<Dictionary<string, string>> Items { get; set; } = new();
}
