using System.Text.RegularExpressions;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Dapper;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
[TestCategory("SqlIntegration")]
public class PairPopulationSqlIntegrationTests
{
    [TestMethod]
    public async Task Population_Chooses_The_First_Eligible_Bib_For_Each_Match_Type()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await db.OpenAsync();
        await db.ExecuteAsync("CREATE SCHEMA BibDedupe;");
        var init = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "BibDedupe_Initialize.sql"));
        var batches = Regex.Split(init, @"(?im)^\s*GO\s*$");
        foreach (var table in new[] { "Pairs", "PairMatches" })
        {
            await db.ExecuteAsync(batches.Single(batch => batch.Contains($"CREATE TABLE BibDedupe.{table} (")));
        }

        await db.ExecuteAsync("CREATE SCHEMA Polaris;");
        await db.ExecuteAsync("""
            CREATE TABLE Polaris.BibliographicRecords (
                BibliographicRecordID INT PRIMARY KEY, BrowseTitle NVARCHAR(100), BrowseAuthor NVARCHAR(100),
                PrimaryMARCTOMID INT, PublicationYear INT, RecordStatusID INT);
            CREATE TABLE Polaris.BibliographicISBNIndex (BibliographicRecordID INT, ISBNString NVARCHAR(32), IsValidISBN BIT);
            CREATE TABLE Polaris.BibliographicUPCIndex (BibliographicRecordID INT, UPCNumber NVARCHAR(32));
            CREATE TABLE Polaris.CircItemRecords (AssociatedBibRecordID INT, RecordStatusID INT);
            CREATE TABLE Polaris.SysHoldRequests (BibliographicRecordID INT, SysHoldStatusID INT);

            -- All bibs match. The lowest and highest IDs have neither items nor holds.
            INSERT INTO Polaris.BibliographicRecords
                SELECT id, N'Orchard', N'Smith', 1, 2026, 1
                FROM (VALUES (10), (20), (30), (40), (50), (60), (70), (80)) AS bibs(id);
            INSERT INTO Polaris.BibliographicISBNIndex SELECT BibliographicRecordID, N'9780306406157', 1 FROM Polaris.BibliographicRecords;
            INSERT INTO Polaris.BibliographicUPCIndex SELECT BibliographicRecordID, N'012345678905' FROM Polaris.BibliographicRecords;

            -- 20 has only a non-Final item and an excluded hold. 30 has items only,
            -- 40 through 60 have holds only, and 70 has both.
            INSERT INTO Polaris.CircItemRecords VALUES (20, 2), (30, 1), (30, 1), (70, 1);
            INSERT INTO Polaris.SysHoldRequests VALUES (20, 2), (40, 1), (50, 3), (60, 4), (70, 1), (70, 3);
            """);

        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "populate_pairs.sql"));
        await db.ExecuteAsync(script.Replace("polaris.polaris.", "Polaris.", StringComparison.OrdinalIgnoreCase));

        var matches = await db.QueryAsync<(int LeftId, int RightId, string MatchType)>("""
            SELECT p.LeftBibId, p.RightBibId, m.MatchType
            FROM BibDedupe.Pairs p
            LEFT JOIN BibDedupe.PairMatches m ON m.PairId = p.PairId
            ORDER BY p.LeftBibId, p.RightBibId, m.MatchType
            """);
        matches.Should().Equal(
            from rightId in new[] { 40, 50, 60, 70 }
            from matchType in new[] { "ISBN", "TITLE", "UPC" }
            select (30, rightId, matchType));
    }
}
