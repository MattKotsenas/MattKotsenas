using System.Text;
using System.Text.Json;

using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.ResourceManager;

namespace MattKotsenas.AppHost.Tests;

public sealed class CertificatePreparationReaderTests
{
    private const string Subscription = "362de0a1-6d20-43c5-aec3-79e81ff1dc96";
    private const string EnvironmentId =
        $"/subscriptions/{Subscription}/resourceGroups/apps/providers/Microsoft.App/managedEnvironments/preview";
    private const string ApplicationId =
        $"/subscriptions/{Subscription}/resourceGroups/apps/providers/Microsoft.App/containerApps/blog";
    private const string CertificateId = EnvironmentId + "/managedCertificates/managed-www-example-net";
    private const string CurrentEnvironment = "\"environmentId\": \"" + EnvironmentId + "\",";
    private const string LegacyEnvironment = "\"managedEnvironmentId\": \"" + EnvironmentId + "\",";
    private const string CustomDomains = """
        "customDomains": [
          { "name": "Example.net", "bindingType": "Disabled" },
          { "name": "www.example.net", "bindingType": "Disabled" }
        ]
        """;
    private const string ZoneId =
        $"/subscriptions/{Subscription}/resourceGroups/dns/providers/Microsoft.Network/dnsZones/example.net";
    private const string TxtId = ZoneId + "/TXT/_dnsauth.www";
    private const string CnameId = ZoneId + "/CNAME/www";
    private const string AppsVersion = "2025-07-01";
    private const string DnsVersion = "2018-05-01";

    [Theory]
    [InlineData(CurrentEnvironment)]
    [InlineData(LegacyEnvironment)]
    [InlineData(CurrentEnvironment + LegacyEnvironment)]
    [InlineData(""" "environmentId": "", """ + LegacyEnvironment)]
    public async Task ReadsApplicationEnvironmentAndHostnames(string environmentProperties)
    {
        using var arm = Application(environmentProperties, CustomDomains);
        var application = await arm.Reader.GetApplicationAsync(new(ApplicationId), TestContext.Current.CancellationToken);

        Assert.Equal(new ResourceIdentifier(EnvironmentId), application.EnvironmentId);
        Assert.Equal(["Example.net", "www.example.net"], application.Hostnames);
        arm.AssertSingleGet();
    }

    [Fact]
    public async Task ReadsExplicitlyEmptyApplicationCustomDomains()
    {
        using var arm = Application(CurrentEnvironment, """ "customDomains": [] """);
        var application = await arm.Reader.GetApplicationAsync(new(ApplicationId), TestContext.Current.CancellationToken);

        Assert.Empty(application.Hostnames);
        arm.AssertSingleGet();
    }

    [Theory]
    [InlineData("")]
    [InlineData(CurrentEnvironment + "\"managedEnvironmentId\": \"" + EnvironmentId + "-other\",")]
    [InlineData("\"environmentId\": \"https://management.azure.com" + EnvironmentId + "\",")]
    [InlineData("\"environmentId\": \"" + EnvironmentId + "?api-version=2025-07-01\",")]
    [InlineData("\"environmentId\": \"" + ApplicationId + "\",")]
    [InlineData(""" "environmentId": "/subscriptions/not-a-guid/resourceGroups/apps/providers/Microsoft.App/managedEnvironments/preview", """)]
    public async Task RejectsMissingInvalidOrConflictingApplicationEnvironmentIds(string environmentProperties)
    {
        using var arm = Application(environmentProperties, CustomDomains);

        await Assert.ThrowsAsync<JsonException>(
            () => arm.Reader.GetApplicationAsync(new(ApplicationId), TestContext.Current.CancellationToken));
        arm.AssertSingleGet();
    }

    [Theory]
    [InlineData("")]
    [InlineData(""" "customDomains": null """)]
    [InlineData(""" "customDomains": [{ "bindingType": "Disabled" }] """)]
    [InlineData(""" "customDomains": [{ "name": "  ", "bindingType": "Disabled" }] """)]
    public async Task RejectsMissingOrMalformedApplicationHostnames(string ingressProperties)
    {
        using var arm = Application(CurrentEnvironment, ingressProperties);

        await Assert.ThrowsAsync<JsonException>(
            () => arm.Reader.GetApplicationAsync(new(ApplicationId), TestContext.Current.CancellationToken));
        arm.AssertSingleGet();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task PropagatesApplicationArmFailures(HttpStatusCode status)
    {
        using var arm = Failure(ApplicationId, AppsVersion, status);
        var failure = await Assert.ThrowsAsync<RequestFailedException>(
            () => arm.Reader.GetApplicationAsync(new(ApplicationId), TestContext.Current.CancellationToken));

        Assert.Equal((int)status, failure.Status);
        arm.AssertSingleGet();
    }

    [Theory]
    [InlineData("West US 3", "westus3")]
    [InlineData("East US", "eastus")]
    public async Task GetsPhysicalEnvironmentLocation(string returnedLocation, string expectedLocation)
    {
        using var arm = new ArmFixture(EnvironmentId, AppsVersion, Envelope(
            EnvironmentId, "Microsoft.App/managedEnvironments", "{\"provisioningState\":\"Succeeded\"}", returnedLocation));
        var environment = await arm.Reader.GetEnvironmentAsync(new(EnvironmentId), TestContext.Current.CancellationToken);
        Assert.Equal(expectedLocation, environment.Location);
        arm.AssertSingleGet();
    }

    [Fact]
    public async Task RejectsEnvironmentWithoutLocation()
    {
        using var arm = new ArmFixture(EnvironmentId, AppsVersion, Envelope(
            EnvironmentId, "Microsoft.App/managedEnvironments", """{ "provisioningState": "Succeeded" }"""));
        await Assert.ThrowsAsync<JsonException>(
            () => arm.Reader.GetEnvironmentAsync(new(EnvironmentId), TestContext.Current.CancellationToken));
        arm.AssertSingleGet();
    }

    [Theory]
    [InlineData("""
        "validationMethod":"TXT","domainControlValidation":"HTTP","validationToken":" _AbC-123 "
        """, "TXT", " _AbC-123 ")]
    [InlineData("""
        "validationMethod":null,"domainControlValidation":"TXT"
        """, "TXT", null)]
    [InlineData("""
        "validationToken":null
        """, null, null)]
    public async Task ReadsCertificateMetadataWithoutNormalizingIt(
        string providerProperties,
        string? expectedMethod,
        string? expectedToken)
    {
        using var arm = new ArmFixture(CertificateId, AppsVersion, Envelope(
            CertificateId,
            "Microsoft.App/managedEnvironments/managedCertificates",
            $$"""
            {
              "provisioningState": "Pending",
              "subjectName": "CN=www.Example.net",
              {{providerProperties}}
            }
            """,
            "West US 3"));

        var certificate = await arm.Reader.GetCertificateAsync(new(CertificateId), TestContext.Current.CancellationToken);
        Assert.Equal(new PreparationCertificate("CN=www.Example.net", "Pending", expectedMethod, expectedToken), certificate);
        arm.AssertSingleGet();
    }

    [Fact]
    public async Task ConcatenatesChunksWithinEachTxtEntry()
    {
        using var arm = new ArmFixture(TxtId, DnsVersion, Envelope(
            TxtId,
            "Microsoft.Network/dnsZones/TXT",
            """
            {
              "fqdn": "_dnsauth.www.example.net.",
              "TTL": 3600,
              "TXTRecords": [
                { "value": ["existing=", "record"] },
                { "value": ["_Ab", "Cd-123"] },
                { "value": ["a single string"] }
              ]
            }
            """));

        var record = await arm.Reader.GetTxtAsync(new(TxtId), TestContext.Current.CancellationToken);
        Assert.NotNull(record);
        Assert.Equal(3600L, record.TimeToLive);
        Assert.Equal(["existing=record", "_AbCd-123", "a single string"], record.Values);
        arm.AssertSingleGet();
    }

    [Fact]
    public async Task RecognizesExistingCname()
    {
        using var arm = new ArmFixture(CnameId, DnsVersion, Envelope(
            CnameId, "Microsoft.Network/dnsZones/CNAME",
            """
            { "fqdn": "www.example.net.", "TTL": 3600, "CNAMERecord": { "cname": "legacy.azurewebsites.net." } }
            """));
        Assert.True(await arm.Reader.HasCnameAsync(new(CnameId), TestContext.Current.CancellationToken));
        arm.AssertSingleGet();
    }

    [Fact]
    public async Task Treats404AsMissingOnlyForOptionalResources()
    {
        using var certificate = Failure(CertificateId, AppsVersion, HttpStatusCode.NotFound);
        using var txt = Failure(TxtId, DnsVersion, HttpStatusCode.NotFound);
        using var cname = Failure(CnameId, DnsVersion, HttpStatusCode.NotFound);
        using var environment = Failure(EnvironmentId, AppsVersion, HttpStatusCode.NotFound);
        var cancellationToken = TestContext.Current.CancellationToken;

        Assert.Null(await certificate.Reader.GetCertificateAsync(new(CertificateId), cancellationToken));
        Assert.Null(await txt.Reader.GetTxtAsync(new(TxtId), cancellationToken));
        Assert.False(await cname.Reader.HasCnameAsync(new(CnameId), cancellationToken));
        var failure = await Assert.ThrowsAsync<RequestFailedException>(
            () => environment.Reader.GetEnvironmentAsync(new(EnvironmentId), cancellationToken));
        Assert.Equal(404, failure.Status);
        certificate.AssertSingleGet();
        txt.AssertSingleGet();
        cname.AssertSingleGet();
        environment.AssertSingleGet();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task PropagatesArmFailures(HttpStatusCode status)
    {
        using var arm = Failure(CertificateId, AppsVersion, status);
        var failure = await Assert.ThrowsAsync<RequestFailedException>(
            () => arm.Reader.GetCertificateAsync(new(CertificateId), TestContext.Current.CancellationToken));
        Assert.Equal((int)status, failure.Status);
        arm.AssertSingleGet();
    }

    [Fact]
    public async Task RejectsInvalidJson()
    {
        using var arm = new ArmFixture(CertificateId, AppsVersion, "{");
        await Assert.ThrowsAnyAsync<JsonException>(
            () => arm.Reader.GetCertificateAsync(new(CertificateId), TestContext.Current.CancellationToken));
        arm.AssertSingleGet();
    }

    [Fact]
    public async Task RejectsResponseForADifferentResource()
    {
        using var arm = new ArmFixture(CnameId, DnsVersion, Envelope(
            ZoneId + "/CNAME/another-host", "Microsoft.Network/dnsZones/CNAME",
            """
            { "TTL": 300, "CNAMERecord": { "cname": "legacy.azurewebsites.net." } }
            """));

        await Assert.ThrowsAsync<JsonException>(
            () => arm.Reader.HasCnameAsync(new(CnameId), TestContext.Current.CancellationToken));
        arm.AssertSingleGet();
    }

    [Theory]
    [InlineData("""{ "TXTRecords": [{ "value": ["token"] }] }""")]
    [InlineData("[]")]
    [InlineData("""{ "TTL": "3600", "TXTRecords": [{ "value": ["token"] }] }""")]
    [InlineData("""{ "TTL": 3600, "TXTRecords": [{ "value": ["prefix", null] }] }""")]
    public async Task RejectsIncompleteOrMalformedTxtMetadata(string properties)
    {
        using var arm = new ArmFixture(TxtId, DnsVersion, Envelope(TxtId, "Microsoft.Network/dnsZones/TXT", properties));
        await Assert.ThrowsAsync<JsonException>(
            () => arm.Reader.GetTxtAsync(new(TxtId), TestContext.Current.CancellationToken));
        arm.AssertSingleGet();
    }

    [Theory]
    [InlineData("""{ "provisioningState": "Pending" }""")]
    [InlineData("""{ "subjectName": "www.example.net", "provisioningState": null }""")]
    [InlineData("""{ "subjectName": "www.example.net", "provisioningState": "Pending", "validationToken": [] }""")]
    public async Task RejectsIncompleteOrMalformedCertificateMetadata(string properties)
    {
        using var arm = new ArmFixture(CertificateId, AppsVersion, Envelope(
            CertificateId, "Microsoft.App/managedEnvironments/managedCertificates", properties, "West US 3"));

        await Assert.ThrowsAsync<JsonException>(
            () => arm.Reader.GetCertificateAsync(new(CertificateId), TestContext.Current.CancellationToken));
        arm.AssertSingleGet();
    }

    private static ArmFixture Application(string environmentProperties, string ingressProperties) =>
        new(ApplicationId, AppsVersion, Envelope(
            ApplicationId,
            "Microsoft.App/containerApps",
            $$"""
            {
              {{environmentProperties}}
              "provisioningState": "Succeeded",
              "configuration": {
                "ingress": {
                  {{ingressProperties}}
                }
              }
            }
            """,
            "West US 3"));

    private static ArmFixture Failure(string id, string apiVersion, HttpStatusCode status) =>
        new(id, apiVersion, $$$"""{"error":{"code":"{{{status}}}","message":"ARM request failed."}}""", status);

    private static string Envelope(string id, string type, string properties, string? location = null) =>
        $$"""
        {
          "id": "{{id}}",
          "name": "{{id[(id.LastIndexOf('/') + 1)..]}}",
          "type": "{{type}}",
          {{(location is null ? "" : $"\"location\": \"{location}\",")}}
          "properties": {{properties}}
        }
        """;

    private sealed class ArmFixture : IDisposable
    {
        private readonly HttpClient httpClient;
        private readonly ArmHandler handler;

        internal ArmFixture(string id, string apiVersion, string body, HttpStatusCode status = HttpStatusCode.OK)
        {
            handler = new(id, apiVersion, body, status);
            httpClient = new(handler);
            Reader = CertificatePreparationReader.Create(
                new FakeCredential(),
                Subscription,
                new ArmClientOptions
                {
                    Transport = new HttpClientTransport(httpClient),
                    Retry = { MaxRetries = 0 },
                });
        }

        internal CertificatePreparationReader Reader { get; }

        internal void AssertSingleGet() => Assert.Equal(1, handler.Requests);

        public void Dispose() => httpClient.Dispose();
    }

    private sealed class ArmHandler(string id, string apiVersion, string body, HttpStatusCode status)
        : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            ++Requests;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"https://management.azure.com{id}?api-version={apiVersion}", request.RequestUri?.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class FakeCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("fake-test-token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken) => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
