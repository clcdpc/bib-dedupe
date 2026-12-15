using System.Net;
using System.Text;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Clc.Polaris.Api;
using Clc.Polaris.Api.Models;
using Clc.Rest.Models;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
public class PapiRecordLoaderTests
{
    private const string Empty = """{"PAPIErrorCode":0,"ErrorMessage":"","BibHoldingsGetRows":[]}""";

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Failed_lookup_does_not_hide_the_other_record(bool timeout)
    {
        var papi = new Mock<IPapiClient>(MockBehavior.Strict);
        papi.Setup(x => x.Synch_BibsByIdGet(new[] { 1, 2 }, false)).Returns(new RestResponse<Sync_BibsByIdGetResult>
        {
            Data = new() { GetBibsByIDRows = [new() { BibliographicRecordXML = "left" }, new() { BibliographicRecordXML = "right" }] }
        });
        papi.Setup(x => x.HoldingsGet(1)).Throws(timeout ? new TaskCanceledException() : new HttpRequestException());
        papi.Setup(x => x.HoldingsGet(2)).Returns(() => Client(Empty).HoldingsGet(2));

        var (left, right) = await new PapiRecordLoader(papi.Object).LoadAsync(1, 2);
        Assert.AreEqual("left", left.BibXml);
        Assert.AreEqual(0, left.Items.Count);
        Assert.AreEqual("right", right.BibXml);
        Assert.AreEqual(HoldingsOutcome.Unknown, left.Holdings);
        Assert.AreEqual(HoldingsOutcome.Empty, right.Holdings);
    }

    [DataTestMethod]
    [DataRow(Empty, 200, HoldingsOutcome.Empty)]
    [DataRow("""{"PAPIErrorCode":1,"BibHoldingsGetRows":[{}]}""", 200, HoldingsOutcome.HasItems)]
    [DataRow("""{"PAPIErrorCode":0,"BibHoldingsGetRows":[{},{}]}""", 200, HoldingsOutcome.HasItems)]
    [DataRow(Empty, 401)]
    [DataRow(Empty, 503)]
    [DataRow(Empty, 206)]
    [DataRow("""{"PAPIErrorCode":-1,"BibHoldingsGetRows":[]}""")]
    [DataRow("""{"PAPIErrorCode":2,"BibHoldingsGetRows":[]}""")]
    [DataRow("""{"PAPIErrorCode":0,"ErrorMessage":"Failed","BibHoldingsGetRows":[]}""")]
    [DataRow("""{"PAPIErrorCode":0}""")]
    [DataRow("""{"BibHoldingsGetRows":[]}""")]
    [DataRow("""{"PAPIErrorCode":0,"BibHoldingsGetRows":null}""")]
    [DataRow("""{"PAPIErrorCode":0,"BibHoldingsGetRows":[null]}""")]
    [DataRow("""{"PAPIErrorCode":0,"BibHoldingsGetRows":[{}],"BibHoldingsGetRows":[]}""")]
    [DataRow("""{"PAPIErrorCode":-1,"PAPIErrorCode":0,"BibHoldingsGetRows":[]}""")]
    [DataRow("null")]
    [DataRow("{")]
    public void Only_explicit_success_with_an_empty_array_qualifies(string json, int status = 200,
        HoldingsOutcome expected = HoldingsOutcome.Unknown)
    {
        Assert.AreEqual(expected, new PapiRecordLoader(Client(json, status)).CheckHoldings(1));
        Assert.AreEqual(HoldingsOutcome.Unknown, new RecordData().Holdings);
    }

    private static PapiClient Client(string json, int status = 200) =>
        new(new HttpClient(new ResponseHandler(json, status)), null)
        {
            Hostname = "https://example.invalid",
            AccessID = "fixture",
            AccessKey = "fixture"
        };

    private sealed class ResponseHandler(string json, int status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
                RequestMessage = request
            });
    }
}
