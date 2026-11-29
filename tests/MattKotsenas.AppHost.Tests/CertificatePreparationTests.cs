using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Azure.Core;
using Azure.Core.Pipeline;
using Azure.ResourceManager;

namespace MattKotsenas.AppHost.Tests;

public sealed class CertificatePreparationTests
{
    private const string Subscription = "362de0a1-6d20-43c5-aec3-79e81ff1dc96";
    private const string OtherSubscription = "730bde3c-55c7-4bd7-b3cd-f848aa320172";
    private const string ApplicationId =
        $"/subscriptions/{Subscription}/resourceGroups/blog/providers/Microsoft.App/containerApps/blog";
    private const string EnvironmentId =
        $"/subscriptions/{Subscription}/resourceGroups/blog/providers/Microsoft.App/managedEnvironments/preview";
    private const string Hostname = "www.matt.kotsenas.com";
    private const string ExistingCertificateName = "managed-www-matt-kotsenas-com";
    private const string DefaultZone = "matt.kotsenas.com";
    private const string Owner = "_dnsauth.www";
    private const string Token = " _AbC-123 ";
    private static CancellationToken TestCancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("kotsenas.com", "managed-kotsenas-com-txt", "kotsenas.com")]
    [InlineData("www.kotsenas.com", "managed-www-kotsenas-com-txt", "kotsenas.com")]
    [InlineData("matt.kotsenas.com", "managed-matt-kotsenas-com-txt", "matt.kotsenas.com")]
    [InlineData(Hostname, ExistingCertificateName, DefaultZone)]
    public async Task ReusesAnIssuedHttpCertificateInTheExpectedZoneWithoutAChallengeOwner(
        string hostname, string certificateName, string zone)
    {
        using var arm = new ArmFixture(certificateName, zone)
        {
            ApplicationHostnames = [hostname.ToUpperInvariant()],
        };
        arm.SetCertificate("Succeeded", method: "HTTP", subject: $"CN={hostname.ToUpperInvariant()}");
        var preparation = arm.Create(hostname: hostname, owner: null);

        await preparation.InspectAsync(TestCancellation);
        await preparation.ConfirmAsync(TestCancellation);
        await preparation.ReadChallengeAsync(Task.CompletedTask, TestCancellation);
        await preparation.VerifyIssuedAsync(TestCancellation);

        Assert.Equal(hostname, preparation.Hostname);
        Assert.Equal(certificateName, preparation.CertificateName);
        Assert.Equal(zone, preparation.ZoneName);
        Assert.Equal(new ResourceIdentifier(EnvironmentId), preparation.EnvironmentId);
        Assert.Equal(new ResourceIdentifier(arm.CertificateId), preparation.CertificateId);
        Assert.Equal("westus3", preparation.Location);
        Assert.False(preparation.CreateCertificate);
        Assert.Empty(preparation.ChallengeToken);
        Assert.DoesNotContain(arm.Requests, id => id.ResourceType.Namespace == "Microsoft.Network");
    }

    [Theory]
    [InlineData("other.example.net", true, 5, Owner)]
    [InlineData(Hostname, false, 5, Owner)]
    [InlineData(Hostname, true, 0, Owner)]
    [InlineData(Hostname, true, 31, Owner)]
    [InlineData(Hostname, true, 5, "_dnsauth/other")]
    [InlineData(Hostname, true, 5, "_dnsauth.www.matt.kotsenas.com")]
    [InlineData(Hostname, true, 5, "matt.kotsenas.com")]
    [InlineData(Hostname, true, 5, "_dnsauth.www.")]
    public void RejectsUnsafePreparationInputsBeforeReadingAzure(
        string hostname, bool exclusive, int minutes, string owner)
    {
        using var arm = new ArmFixture();

        Assert.Throws<InvalidOperationException>(
            () => arm.Create(hostname, owner, exclusive, TimeSpan.FromMinutes(minutes)));
        Assert.Empty(arm.Requests);
    }

    [Fact]
    public void AcceptsAConfirmedZoneApexTxtOwner()
    {
        using var arm = new ArmFixture();
        var preparation = arm.Create(owner: "@");
        Assert.Equal("@", preparation.TxtId.Name);
        Assert.Empty(arm.Requests);
    }

    [Theory]
    [InlineData("resource group")]
    [InlineData("subscription")]
    [InlineData("hostname")]
    [InlineData("location")]
    public async Task StopsWhenTheDeployedApplicationDoesNotMatchTheTarget(string mismatch)
    {
        using var arm = new ArmFixture();
        switch (mismatch)
        {
            case "resource group":
                arm.AppEnvironmentId = EnvironmentId.Replace("/blog/", "/different-group/", StringComparison.Ordinal);
                break;
            case "subscription":
                arm.AppEnvironmentId = EnvironmentId.Replace(Subscription, OtherSubscription, StringComparison.Ordinal);
                break;
            case "hostname":
                arm.ApplicationHostnames = ["matt.kotsenas.com"];
                break;
            case "location":
                arm.EnvironmentLocation = "East US";
                break;
        }
        var preparation = arm.Create();

        await Assert.ThrowsAsync<InvalidOperationException>(() => preparation.InspectAsync(TestCancellation));
        Assert.False(preparation.CreateCertificate);
    }

    [Fact]
    public async Task RejectsAnApplicationEnvironmentIdOfTheWrongType()
    {
        using var arm = new ArmFixture { AppEnvironmentId = ApplicationId };
        var preparation = arm.Create();

        await Assert.ThrowsAsync<JsonException>(() => preparation.InspectAsync(TestCancellation));
        Assert.False(preparation.CreateCertificate);
    }

    [Fact]
    public async Task AuthorizesCreateForAbsentCertificateAtAnUnoccupiedOwner()
    {
        using var arm = new ArmFixture();
        var preparation = arm.Create();
        Assert.False(preparation.CreateCertificate);

        await preparation.InspectAsync(TestCancellation);
        await preparation.ConfirmAsync(TestCancellation);

        Assert.True(preparation.CreateCertificate);
        Assert.Contains(new ResourceIdentifier(arm.TxtId), arm.Requests);
        Assert.Contains(new ResourceIdentifier(arm.CnameId), arm.Requests);
    }

    [Fact]
    public async Task RequiresAConfirmedChallengeOwnerBeforeRequestingAnAbsentCertificate()
    {
        using var arm = new ArmFixture();
        var preparation = arm.Create(owner: null);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => preparation.InspectAsync(TestCancellation));

        Assert.Contains("ValidationRecordName", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResumesPendingTxtWithoutAuthorizingCreate()
    {
        using var arm = new ArmFixture();
        arm.SetCertificate("Pending");
        var preparation = arm.Create();

        await preparation.InspectAsync(TestCancellation);
        await preparation.ConfirmAsync(TestCancellation);

        Assert.False(preparation.CreateCertificate);
    }

    [Theory]
    [InlineData("Failed", "TXT", Hostname)]
    [InlineData("Canceled", "TXT", Hostname)]
    [InlineData("Pending", "other-method", Hostname)]
    [InlineData("Succeeded", "HTTP", "CN=other.example.net")]
    public async Task StopsRatherThanOverwritingAnIncompatibleCertificate(string state, string method, string subject)
    {
        using var arm = new ArmFixture();
        arm.SetCertificate(state, method, subject: subject);
        var preparation = arm.Create();

        await Assert.ThrowsAsync<InvalidOperationException>(() => preparation.InspectAsync(TestCancellation));
        Assert.False(preparation.CreateCertificate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopsWhenDnsOwnerIsOccupiedByUnrelatedData(bool cname)
    {
        using var arm = new ArmFixture { HasCname = cname };
        if (!cname)
        {
            arm.SetTxt(3600, "unrelated verification");
        }
        var preparation = arm.Create();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => preparation.InspectAsync(TestCancellation));

        Assert.Contains(cname ? "CNAME" : "unrelated TXT", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PreservesTtlOfAnExistingExactChallenge()
    {
        using var arm = new ArmFixture();
        arm.SetCertificate("Pending", token: Token);
        arm.SetTxt(3600, Token);
        var preparation = arm.Create();

        await preparation.InspectAsync(TestCancellation);
        await preparation.ConfirmAsync(TestCancellation);
        var provisioning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await preparation.ReadChallengeAsync(provisioning.Task, TestCancellation);

        Assert.False(preparation.CreateCertificate);
        Assert.Equal(Token, preparation.ChallengeToken);
        Assert.Equal(3600L, preparation.ChallengeTtl);
        Assert.Empty(preparation.ChallengeTokenToPublish);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusesUnapprovedOrChangedTokensBeforeEnablingDnsPublication(bool changesAfterApproval)
    {
        using var arm = new ArmFixture();
        var preparation = arm.Create();
        await preparation.InspectAsync(TestCancellation);
        arm.SetCertificate("Pending", token: Token);
        await preparation.ReadChallengeAsync(Task.CompletedTask, TestCancellation);
        Assert.True(preparation.NeedsDnsWrite);
        Assert.Empty(preparation.ChallengeTokenToPublish);
        if (changesAfterApproval)
        {
            arm.SetCertificate("Pending", token: "rotated-token");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            preparation.ApproveChallengeAsync(changesAfterApproval ? Token : "unapproved-token", TestCancellation));
        Assert.Empty(preparation.ChallengeTokenToPublish);
    }

    [Fact]
    public async Task StopsIfACertificateAppearsBetweenInspectionAndConfirmation()
    {
        using var arm = new ArmFixture();
        var preparation = arm.Create();
        await preparation.InspectAsync(TestCancellation);
        Assert.True(preparation.CreateCertificate);

        arm.SetCertificate("Pending", token: Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => preparation.ConfirmAsync(TestCancellation));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Pending")]
    public async Task StopsIfAnIssuedCertificateDisappearsOrRegressesBeforeConfirmation(string? newState)
    {
        using var arm = new ArmFixture();
        arm.SetCertificate("Succeeded", method: "HTTP");
        var preparation = arm.Create(owner: null);
        await preparation.InspectAsync(TestCancellation);
        Assert.False(preparation.CreateCertificate);

        arm.SetCertificate(newState);
        await Assert.ThrowsAsync<InvalidOperationException>(() => preparation.ConfirmAsync(TestCancellation));
    }

    [Fact]
    public async Task RefusesAChallengeIfAnIssuedCertificateRegressesAfterConfirmation()
    {
        using var arm = new ArmFixture();
        arm.SetCertificate("Succeeded", method: "HTTP");
        var preparation = arm.Create(owner: null);
        await preparation.InspectAsync(TestCancellation);
        await preparation.ConfirmAsync(TestCancellation);
        Assert.Empty(preparation.ChallengeToken);

        arm.SetCertificate("Pending", token: Token);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => preparation.ReadChallengeAsync(Task.CompletedTask, TestCancellation));

        Assert.Contains("issued certificate changed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(preparation.ChallengeToken);
        Assert.DoesNotContain(arm.Requests, id => id.ResourceType.Namespace == "Microsoft.Network");
    }

    [Fact]
    public async Task ReadsTheVerbatimChallengeWhileProvisioningIsIncomplete()
    {
        using var arm = new ArmFixture();
        var preparation = arm.Create();
        await preparation.InspectAsync(TestCancellation);
        await preparation.ConfirmAsync(TestCancellation);
        Assert.True(preparation.CreateCertificate);
        Assert.Empty(preparation.ChallengeToken);
        arm.SetCertificate("Pending", token: Token);

        var provisioning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(provisioning.Task.IsCompleted);
        await preparation.ReadChallengeAsync(provisioning.Task, TestCancellation)
            .WaitAsync(TimeSpan.FromSeconds(5), TestCancellation);

        Assert.False(provisioning.Task.IsCompleted);
        Assert.Equal(Token, preparation.ChallengeToken);
        Assert.Equal(300L, preparation.ChallengeTtl);
        Assert.Empty(preparation.ChallengeTokenToPublish);
        await preparation.ApproveChallengeAsync(Token, TestCancellation);
        Assert.Equal(Token, preparation.ChallengeTokenToPublish);
    }

    [Fact]
    public async Task WaitsForAMissingTokenUntilTheCallerCancels()
    {
        using var arm = new ArmFixture();
        arm.SetCertificate("Pending");
        var preparation = arm.Create();
        await preparation.InspectAsync(TestCancellation);
        await preparation.ConfirmAsync(TestCancellation);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        var provisioning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var polls = 0;
        arm.OnRequest = id =>
        {
            if (id == arm.CertificateId && ++polls == 2)
            {
                cancellation.Cancel();
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => preparation.ReadChallengeAsync(provisioning.Task, cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
        Assert.False(provisioning.Task.IsCompleted);
        Assert.Empty(preparation.ChallengeToken);
    }

    [Fact]
    public async Task SurfacesTheProvisioningFaultInsteadOfWaitingForAToken()
    {
        using var arm = new ArmFixture();
        var preparation = arm.Create();
        await preparation.InspectAsync(TestCancellation);
        await preparation.ConfirmAsync(TestCancellation);
        var failure = new InvalidOperationException("Synthetic provisioning failure.");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => preparation.ReadChallengeAsync(Task.FromException(failure), TestCancellation));

        Assert.Same(failure, error);
        Assert.Empty(preparation.ChallengeToken);
    }

    [Theory]
    [InlineData("Succeeded", 3600, Token, true)]
    [InlineData("Succeeded", 300, Token, false)]
    [InlineData("Succeeded", 3600, "_different-token", false)]
    public async Task VerifiesIssuanceAndTheDeclaredTxtValueAndTtl(
        string finalState, int finalTtl, string finalToken, bool succeeds)
    {
        using var arm = new ArmFixture();
        arm.SetCertificate("Pending", token: Token);
        arm.SetTxt(3600, Token);
        var preparation = arm.Create();
        await preparation.InspectAsync(TestCancellation);
        await preparation.ConfirmAsync(TestCancellation);
        await preparation.ReadChallengeAsync(Task.CompletedTask, TestCancellation);
        Assert.Equal(Token, preparation.ChallengeToken);
        Assert.Equal(3600L, preparation.ChallengeTtl);
        arm.SetCertificate(finalState, token: Token);
        arm.SetTxt(finalTtl, finalToken);

        if (succeeds)
        {
            await preparation.VerifyIssuedAsync(TestCancellation);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => preparation.VerifyIssuedAsync(TestCancellation));
        }
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("ttl")]
    [InlineData("token only")]
    public void UnattendedApprovalMustIdentifyTheExactDnsWrite(string mismatch)
    {
        using var arm = new ArmFixture();
        var owner = mismatch == "owner" ? "_dnsauth.other" : Owner;
        Assert.Throws<InvalidOperationException>(() => arm.Create(
            owner: owner, approvedToken: Token,
            approvedRecordId: mismatch == "token only" ? null : arm.TxtId,
            approvedTtl: mismatch == "ttl" ? 3600 : 300));
        Assert.Empty(arm.Requests);
    }

    [Fact]
    public async Task IssuanceReadbackWaitsForAPendingCertificateWithoutAuthorizingAnotherPut()
    {
        using var arm = new ArmFixture();
        arm.SetCertificate("Pending", token: Token);
        var preparation = arm.Create();
        await preparation.InspectAsync(TestCancellation);
        Assert.False(preparation.CreateCertificate);
        var reads = 0;
        arm.OnRequest = id =>
        {
            if (id == arm.CertificateId)
            {
                reads++;
                arm.SetCertificate("Succeeded");
            }
        };

        await preparation.VerifyIssuedAsync(TestCancellation);

        Assert.True(reads >= 2);
        Assert.False(preparation.CreateCertificate);
    }

    [Fact]
    public async Task PendingIssuanceReadbackHonorsCancellation()
    {
        using var arm = new ArmFixture();
        arm.SetCertificate("Pending", token: Token);
        var preparation = arm.Create();
        await preparation.InspectAsync(TestCancellation);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        arm.OnRequest = id =>
        {
            if (id == arm.CertificateId)
            {
                cancellation.Cancel();
            }
        };
        Assert.False(cancellation.IsCancellationRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparation.VerifyIssuedAsync(cancellation.Token));
    }

    internal sealed class ArmFixture : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions ResponseJson = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private readonly HttpClient _http;
        private readonly CertificatePreparationReader _reader;
        private string? _certificateProperties;
        private string? _txtProperties;

        internal ArmFixture(string certificateName = ExistingCertificateName, string zone = DefaultZone, string dnsGroup = "dns")
        {
            CertificateId = EnvironmentId + "/managedCertificates/" + certificateName;
            var zoneId = $"/subscriptions/{Subscription}/resourceGroups/{dnsGroup}/providers/Microsoft.Network/dnsZones/{zone}";
            TxtId = zoneId + "/TXT/" + Owner;
            CnameId = zoneId + "/CNAME/" + Owner;
            _http = new(this, disposeHandler: false);
            _reader = CertificatePreparationReader.Create(
                new FakeCredential(),
                Subscription,
                new ArmClientOptions
                {
                    Transport = new HttpClientTransport(_http),
                    Retry = { MaxRetries = 0 },
                });
        }

        internal CertificatePreparationReader Reader => _reader;
        internal string CertificateId { get; }
        internal string TxtId { get; }
        internal string CnameId { get; }
        internal string AppEnvironmentId { get; set; } = EnvironmentId;
        internal string[] ApplicationHostnames { get; set; } = [Hostname];
        internal string EnvironmentLocation { get; set; } = "West US 3";
        internal bool HasCname { get; set; }
        internal Action<string>? OnRequest { get; set; }
        internal List<ResourceIdentifier> Requests { get; } = [];

        internal CertificatePreparation Create(
            string hostname = Hostname, string? owner = Owner, bool exclusive = true, TimeSpan? timeout = null,
            string? approvedToken = null, string? approvedRecordId = null, int? approvedTtl = null)
        {
            var azure = new AzureDeploymentOptions
            {
                SubscriptionId = Subscription,
                ResourceGroup = "blog",
                Location = "westus3",
            };
            Assert.True(new AzureDeploymentOptionsValidator().Validate(null, azure).Succeeded);
            var options = new CertificatePreparationOptions
            {
                Hostname = hostname,
                ValidationRecordName = owner,
                ExclusiveNamesConfirmed = exclusive,
                ChallengeTimeout = timeout ?? TimeSpan.FromMinutes(5),
                ApprovedValidationToken = approvedToken,
                ApprovedValidationRecordId = approvedRecordId,
                ApprovedValidationTtl = approvedTtl,
            };
            return new(_reader, azure, options, "dns", pollInterval: TimeSpan.Zero);
        }

        internal void SetCertificate(string? state, string method = "TXT", string? token = null, string subject = Hostname) =>
            _certificateProperties = state is null ? null : JsonSerializer.Serialize(new
            {
                subjectName = subject,
                provisioningState = state,
                domainControlValidation = method,
                validationToken = token,
            });

        internal void SetTxt(int ttl, params string[] values) =>
            _txtProperties = JsonSerializer.Serialize(new
            {
                TTL = ttl,
                TXTRecords = values.Select(value => new { value = new[] { value } }),
            });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = Assert.IsType<Uri>(request.RequestUri);
            Assert.Equal("https://management.azure.com", uri.GetLeftPart(UriPartial.Authority));
            var id = uri.AbsolutePath;
            var (properties, location, version) = id switch
            {
                ApplicationId => (ApplicationProperties(), "West US 3", "2025-07-01"),
                EnvironmentId => ("{}", EnvironmentLocation, "2025-07-01"),
                _ when id == CertificateId => (_certificateProperties, "West US 3", "2025-07-01"),
                _ when id == TxtId => (_txtProperties, null, "2018-05-01"),
                _ when id == CnameId => (HasCname ? """{"TTL":3600,"CNAMERecord":{"cname":"legacy.example.net."}}""" : null, null, "2018-05-01"),
                _ => throw new InvalidOperationException($"Unexpected ARM fixture path: {id}"),
            };
            Assert.Equal($"?api-version={version}", uri.Query);
            var resourceId = new ResourceIdentifier(id);
            Requests.Add(resourceId);
            OnRequest?.Invoke(id);

            using var json = properties is null ? null : JsonDocument.Parse(properties);
            var body = json is null
                ? """{"error":{"code":"ResourceNotFound","message":"Synthetic missing resource."}}"""
                : JsonSerializer.Serialize(new
                {
                    id,
                    name = resourceId.Name,
                    type = resourceId.ResourceType.ToString(),
                    location,
                    properties = json.RootElement,
                }, ResponseJson);
            return Task.FromResult(new HttpResponseMessage(json is null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }

        private string ApplicationProperties() => JsonSerializer.Serialize(new
        {
            environmentId = AppEnvironmentId,
            configuration = new
            {
                ingress = new
                {
                    customDomains = ApplicationHostnames.Select(name => new { name, bindingType = "Disabled" }),
                },
            },
        });

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _http.Dispose();
            }
            base.Dispose(disposing);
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
