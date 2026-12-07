using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using TradeControl.Tax.UK.Adapters.Submission.TransactionEngine;

namespace TradeControl.Web.AppServices.TaxHub.CorporationTax;

/// <summary>
/// Process-local state owned by the development fake authority, not the product
/// workflow. It simulates HMRC retaining a transaction after the application has
/// durably moved to SubmissionUncertain.
/// </summary>
internal sealed class CorporationTaxFakeAuthorityState
{
    private sealed record Transaction(
        string CorrelationId,
        CorporationTaxFakeAuthorityScenario Scenario,
        int PollCount = 0,
        int DeleteCount = 0);

    private readonly ConcurrentDictionary<string, Transaction> _transactions =
        new(StringComparer.Ordinal);

    internal string Accept(string transactionId, CorporationTaxFakeAuthorityScenario scenario) =>
        _transactions.GetOrAdd(transactionId, value => new(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32], scenario))
        .CorrelationId;

    /// <summary>
    /// Recreates the fake authority's retained side of a deliberately uncertain
    /// development exchange after the web process has restarted. The product
    /// conversation remains the source of the durable transaction ID; this does
    /// not create or resend a submission.
    /// </summary>
    internal string RestoreLostAcknowledgement(string transactionId) =>
        Accept(transactionId, CorporationTaxFakeAuthorityScenario.LostAcknowledgement);

    internal IReadOnlyList<KeyValuePair<string, string>> Transactions() =>
        _transactions.OrderByDescending(value => value.Key).Take(100)
            .Select(value => new KeyValuePair<string, string>(value.Key,
                value.Value.CorrelationId)).ToArray();

    internal CorporationTaxFakeAuthorityScenario Scenario(string correlationId) =>
        _transactions.Values.Single(value => value.CorrelationId == correlationId).Scenario;

    internal int Poll(string correlationId) => Update(correlationId,
        value => value with { PollCount = value.PollCount + 1 }).PollCount;

    internal int Delete(string correlationId) => Update(correlationId,
        value => value with { DeleteCount = value.DeleteCount + 1 }).DeleteCount;

    private Transaction Update(string correlationId, Func<Transaction, Transaction> update)
    {
        var pair = _transactions.Single(value => value.Value.CorrelationId == correlationId);
        return _transactions.AddOrUpdate(pair.Key, _ => throw new InvalidOperationException(),
            (_, current) => update(current));
    }
}

internal enum CorporationTaxFakeAuthorityScenario
{
    Accept,
    CredentialReject,
    BusinessReject,
    PendingThenAccept,
    LostAcknowledgement,
    DeleteFailsOnce
}

internal static class CorporationTaxFakeAuthorityScenarios
{
    internal const string Accept = "accept";
    internal const string CredentialReject = "credential-reject";
    internal const string BusinessReject = "business-reject";
    internal const string PendingThenAccept = "pending-then-accept";
    internal const string LostAcknowledgement = "lost-acknowledgement";
    internal const string DeleteFailsOnce = "delete-fails-once";

    internal static string SenderId(string scenario, string senderId) =>
        $"{scenario}:{senderId}";

    internal static (CorporationTaxFakeAuthorityScenario Scenario, string SenderId) Parse(
        string value)
    {
        var separator = value.IndexOf(':');
        if (separator < 1 || separator == value.Length - 1)
            return (CorporationTaxFakeAuthorityScenario.Accept, value);
        var scenario = value[..separator] switch
        {
            Accept => CorporationTaxFakeAuthorityScenario.Accept,
            CredentialReject => CorporationTaxFakeAuthorityScenario.CredentialReject,
            BusinessReject => CorporationTaxFakeAuthorityScenario.BusinessReject,
            PendingThenAccept => CorporationTaxFakeAuthorityScenario.PendingThenAccept,
            LostAcknowledgement => CorporationTaxFakeAuthorityScenario.LostAcknowledgement,
            DeleteFailsOnce => CorporationTaxFakeAuthorityScenario.DeleteFailsOnce,
            _ => CorporationTaxFakeAuthorityScenario.Accept
        };
        return (scenario, value[(separator + 1)..]);
    }
}

/// <summary>
/// Development-only in-process Transaction Engine double. The named HttpClient
/// receives this handler only in DevelopmentFake mode, so a realistic production-
/// shaped wire exchange is exercised without opening a network connection.
/// </summary>
internal sealed class CorporationTaxFakeAuthorityHandler(
    CorporationTaxFakeAuthorityState state) : HttpMessageHandler
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const string Endpoint =
        "https://transaction-engine.tax.service.gov.uk/submission";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Post
            || request.RequestUri?.AbsoluteUri != Endpoint
            || request.Content is null)
            throw new InvalidOperationException(
                "The development fake authority accepts only the pinned production-shaped request.");

        var bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var document = Load(bytes);
        XNamespace gov = TransactionEngineWire.GovTalkNamespace;
        var function = Required(document, gov + "Function");
        var qualifier = Required(document, gov + "Qualifier");
        var correlation = document.Descendants(gov + "CorrelationID")
            .Select(value => value.Value.Trim()).SingleOrDefault();

        byte[] response = (qualifier, function) switch
        {
            ("request", "submit") => Acknowledge(document, gov),
            ("request", "list") => DataResponse(),
            ("poll", "submit") => Poll(Required(correlation, "CorrelationID")),
            ("request", "delete") => Delete(Required(correlation, "CorrelationID")),
            _ => throw new InvalidOperationException(
                "The development fake authority received an unsupported protocol operation.")
        };
        var result = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(response)
        };
        result.Content.Headers.ContentType = new("application/xml") { CharSet = "utf-8" };
        result.Headers.Add("X-TradeControl-Fake-Authority", "true");
        return result;
    }

    private byte[] Acknowledge(XDocument request, XNamespace gov)
    {
        var transactionId = Required(request, gov + "TransactionID");
        var sender = CorporationTaxFakeAuthorityScenarios.Parse(
            Required(request, gov + "SenderID"));
        if (sender.Scenario == CorporationTaxFakeAuthorityScenario.CredentialReject)
            return GatewayError();
        var correlation = state.Accept(transactionId, sender.Scenario);
        if (sender.Scenario == CorporationTaxFakeAuthorityScenario.LostAcknowledgement)
            throw new HttpRequestException(
                "The development authority retained the submission but its acknowledgement was lost.");
        return Message("acknowledgement", "submit", correlation,
            $"<ResponseEndPoint PollInterval=\"1\">{Endpoint}</ResponseEndPoint>");
    }

    private byte[] DataResponse()
    {
        var records = string.Concat(state.Transactions().Select(value =>
            $"<StatusRecord><TimeStamp>2026-01-01T00:00:00Z</TimeStamp>" +
            $"<CorrelationID>{value.Value}</CorrelationID>" +
            $"<TransactionID>{value.Key}</TransactionID>" +
            "<Status>SUBMISSION_ACKNOWLEDGE</Status></StatusRecord>"));
        return Message("response", "list", null, body:
            "<StatusReport xmlns=\"urn:gateway/statusrequest\">" + records +
            "</StatusReport><FakeAuthorityResponse xmlns=\"urn:tradecontrol:ct:fake-authority\">true</FakeAuthorityResponse>");
    }

    private byte[] Poll(string correlation)
    {
        var scenario = state.Scenario(correlation);
        var count = state.Poll(correlation);
        if (scenario == CorporationTaxFakeAuthorityScenario.BusinessReject)
            return BusinessError(correlation);
        if (scenario == CorporationTaxFakeAuthorityScenario.PendingThenAccept && count == 1)
            return Message("acknowledgement", "submit", correlation,
                $"<ResponseEndPoint PollInterval=\"1\">{Endpoint}</ResponseEndPoint>");
        return Terminal(correlation);
    }

    private static byte[] Terminal(string correlation) => Message("response", "submit",
        correlation,
        $"<ResponseEndPoint PollInterval=\"1\">{Endpoint}</ResponseEndPoint>",
        "<SuccessResponse xmlns=\"http://www.inlandrevenue.gov.uk/SuccessResponse\">" +
        "<IRmarkReceipt><Signature xmlns=\"http://www.w3.org/2000/09/xmldsig#\" />" +
        "</IRmarkReceipt></SuccessResponse>" +
        "<FakeAuthorityResponse xmlns=\"urn:tradecontrol:ct:fake-authority\">true</FakeAuthorityResponse>");

    private byte[] Delete(string correlation)
    {
        if (state.Scenario(correlation) == CorporationTaxFakeAuthorityScenario.DeleteFailsOnce
            && state.Delete(correlation) == 1)
            throw new HttpRequestException(
                "The development authority interrupted the first delete request.");
        return Message("response", "delete", correlation, body:
            "<FakeAuthorityResponse xmlns=\"urn:tradecontrol:ct:fake-authority\">true</FakeAuthorityResponse>");
    }

    private static byte[] GatewayError() => Message("error", "submit", null, body:
        "<GovTalkErrors><Error><RaisedBy>Gateway</RaisedBy><Number>1046</Number>" +
        "<Type>fatal</Type><Text>Authentication failed</Text></Error></GovTalkErrors>");

    private static byte[] BusinessError(string correlation) => Message("error", "submit",
        correlation,
        $"<ResponseEndPoint PollInterval=\"1\">{Endpoint}</ResponseEndPoint>",
        "<GovTalkErrors><Error><RaisedBy>department</RaisedBy><Number>3001</Number>" +
        "<Type>business</Type><Text>The development return was rejected.</Text></Error></GovTalkErrors>" +
        "<ErrorResponse xmlns=\"http://www.govtalk.gov.uk/CM/errorresponse\"><Error>" +
        "<RaisedBy>ChRIS</RaisedBy><Number>2022</Number><Type>business</Type>" +
        "<Text>Development business rejection.</Text></Error></ErrorResponse>");

    private static byte[] Message(string qualifier, string function, string? correlation,
        string details = "", string body = "") => Utf8.GetBytes($"""
        <?xml version="1.0" encoding="utf-8"?><GovTalkMessage xmlns="http://www.govtalk.gov.uk/CM/envelope"><EnvelopeVersion>2.0</EnvelopeVersion><Header><MessageDetails><Class>HMRC-CT-CT600</Class><Qualifier>{qualifier}</Qualifier><Function>{function}</Function>{(correlation is null ? "" : $"<CorrelationID>{correlation}</CorrelationID>")}{details}</MessageDetails><SenderDetails /></Header><GovTalkDetails><Keys /></GovTalkDetails><Body>{body}</Body></GovTalkMessage>
        """);

    private static XDocument Load(ReadOnlySpan<byte> bytes)
    {
        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 8 * 1024 * 1024
        });
        return XDocument.Load(reader, LoadOptions.None);
    }

    private static string Required(XDocument document, XName name) =>
        Required(document.Descendants(name).Select(value => value.Value.Trim()).SingleOrDefault(),
            name.LocalName);

    private static string Required(string? value, string name) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new InvalidDataException($"The fake-authority request has no {name}.")
            : value;
}
