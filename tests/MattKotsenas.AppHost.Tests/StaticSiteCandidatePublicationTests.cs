using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;

namespace MattKotsenas.AppHost.Tests;

public sealed class StaticSiteCandidatePublicationTests
{
    private const string ResourceId = "/subscriptions/269c9734-b273-4b64-ae6c-4e8877fb5f52/resourceGroups/blog/providers/Microsoft.Web/staticSites/" + StaticSiteCandidateExtensions.SiteName;
    private static readonly string[] Names = BlogDomains.PublicHostnames.ToArray();

    [Theory]
    [InlineData("Custom")]
    [InlineData("SwaCli")]
    public void AcceptsExistingCandidateBeforeAndAfterAnUpload(string provider)
    {
        var (site, domains) = Candidate();
        site["properties"]!["provider"] = provider;
        Assert.Equal(IPAddress.Parse("20.64.189.4"), Verify(site, domains));
    }

    [Theory]
    [InlineData("wrong-site")]
    [InlineData("wrong-hostname")]
    [InlineData("repository-linked")]
    [InlineData("config-locked")]
    [InlineData("missing-parent-binding")]
    [InlineData("binding-adding")]
    [InlineData("extra-binding")]
    [InlineData("paged-list")]
    public void RejectsUnexpectedCandidateState(string drift)
    {
        var (site, domains) = Candidate();
        Assert.Equal(IPAddress.Parse("20.64.189.4"), Verify(site, domains));
        switch (drift)
        {
            case "wrong-site": site["id"] = ResourceId + "-other"; break;
            case "wrong-hostname": site["properties"]!["defaultHostname"] = "different.azurestaticapps.net"; break;
            case "repository-linked": site["properties"]!["repositoryUrl"] = "https://github.com/example/example"; break;
            case "config-locked": site["properties"]!["allowConfigFileUpdates"] = false; break;
            case "missing-parent-binding": site["properties"]!["customDomains"]!.AsArray().RemoveAt(0); break;
            case "binding-adding": domains["value"]![0]!["properties"]!["status"] = "Adding"; break;
            case "extra-binding": domains["value"]!.AsArray().Add(Binding("other.example.org")); break;
            case "paged-list": domains["nextLink"] = "https://management.azure.com/more"; break;
            default: throw new ArgumentException(drift);
        }

        Assert.Throws<InvalidOperationException>(() => Verify(site, domains));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/two.html")]
    [InlineData("/two.html#unexpected")]
    [InlineData("/index.html")]
    [InlineData("/404")]
    public async Task VerifiesHistoricalRoutesWithSwaNormalization(string? brokenPath)
    {
        var ct = TestContext.Current.CancellationToken;
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var source = temp.CreateSubdirectory("hugo");
            foreach (var post in new[] { "one", "two" })
            {
                await File.WriteAllTextAsync(Path.Combine(source.CreateSubdirectory(post).FullName, "index.html"), post, ct);
            }

            await File.WriteAllTextAsync(Path.Combine(source.FullName, "index.html"), "home", ct);
            await File.WriteAllTextAsync(Path.Combine(source.FullName, "404.html"), "branded", ct);
            var staged = temp.CreateSubdirectory("swa");
            StaticSiteArtifact.Prepare(source.FullName, staged.FullName);
            using var client = new HttpClient(new SwaResponses(brokenPath));

            if (brokenPath is null)
            {
                await StaticSiteCandidatePublication.VerifyHistoricalUrlsAsync(client, staged.FullName, ct);
            }
            else
            {
                await Assert.ThrowsAsync<HttpRequestException>(() =>
                    StaticSiteCandidatePublication.VerifyHistoricalUrlsAsync(client, staged.FullName, ct));
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CancellationStopsTheUploaderBeforeReturning()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("StaticSitesClient publication runs on Linux.");
            return;
        }

        var token = TestContext.Current.CancellationToken;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var client = Path.Combine(temp.FullName, "client with spaces");
            var started = Path.Combine(temp.FullName, "started");
            await File.WriteAllTextAsync(client, """
                #!/bin/sh
                [ "$1" = upload ] && [ "$DEPLOYMENT_TOKEN" = test-key ] && [ "$DEPLOYMENT_ACTION" = upload ] || exit 19
                printf '%s' "$$" > started.tmp && mv started.tmp started
                exec sleep 120
                """, token);
            File.SetUnixFileMode(client, UnixFileMode.UserRead | UnixFileMode.UserExecute);

            Assert.False(File.Exists(started));
            var upload = StaticSiteCandidatePublication.UploadAsync(client, temp.FullName, temp.FullName, "test-key", cancel.Token);
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(5));
            while (!File.Exists(started) && !upload.IsCompleted)
            {
                await Task.Delay(20, startup.Token);
            }

            var pid = int.Parse(await File.ReadAllTextAsync(started, token), CultureInfo.InvariantCulture);
            using var process = Process.GetProcessById(pid);
            Assert.False(process.HasExited);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload);
            Assert.True(process.HasExited);
        }
        finally
        {
            await cancel.CancelAsync();
            temp.Delete(recursive: true);
        }
    }

    private static IPAddress Verify(JsonObject site, JsonObject domains) =>
        StaticSiteCandidatePublication.VerifyCandidate(
            System.Text.Json.JsonSerializer.SerializeToElement(site),
            System.Text.Json.JsonSerializer.SerializeToElement(domains), ResourceId);

    private static (JsonObject Site, JsonObject Domains) Candidate() =>
        (new JsonObject
        {
            ["id"] = ResourceId,
            ["sku"] = new JsonObject { ["name"] = "Standard" },
            ["properties"] = new JsonObject
            {
                ["defaultHostname"] = StaticSiteCandidateExtensions.DefaultHostname,
                ["publicNetworkAccess"] = "Enabled",
                ["allowConfigFileUpdates"] = true,
                ["provider"] = "SwaCli",
                ["repositoryUrl"] = null,
                ["stableInboundIP"] = "20.64.189.4",
                ["customDomains"] = new JsonArray(Names.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
            },
        }, new JsonObject
        {
            ["value"] = new JsonArray(Names.Select(x => (JsonNode?)Binding(x)).ToArray()),
            ["nextLink"] = null,
        });

    private static JsonObject Binding(string name) =>
        new() { ["properties"] = new JsonObject { ["domainName"] = name, ["status"] = "Ready" } };

    private sealed class SwaResponses(string? brokenPath) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;
            return Task.FromResult(path switch
            {
                "/one.html" => Redirect("/one"),
                "/one" => Redirect("/one/"),
                "/one/" => Respond(HttpStatusCode.OK, "one"),
                "/two.html" when brokenPath != path => Redirect("/two" + query + (brokenPath == "/two.html#unexpected" ? "#unexpected" : "")),
                "/two" => Respond(HttpStatusCode.OK, "two"),
                "/index.html" => Redirect("/index" + (brokenPath == path ? "" : query)),
                "/index" => Respond(HttpStatusCode.OK, "home"),
                "/404.html" => Redirect("/404"),
                "/404" => Respond(HttpStatusCode.NotFound, brokenPath == path ? "wrong page" : "branded"),
                "/web.config" => Respond(HttpStatusCode.NotFound, "platform 404"),
                "/__swa-candidate-probe-not-found" => Respond(HttpStatusCode.NotFound, "branded"),
                _ => Respond(HttpStatusCode.NotFound, ""),
            });
        }

        private static HttpResponseMessage Redirect(string path) =>
            new(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri(path, UriKind.Relative) } };

        private static HttpResponseMessage Respond(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body) };
    }
}
