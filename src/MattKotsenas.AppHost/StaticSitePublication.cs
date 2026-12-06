using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

using Azure.Core;
using Azure.Identity;

using static MattKotsenas.AppHost.StaticSiteExtensions;

namespace MattKotsenas.AppHost;

internal static class StaticSitePublication
{
    private const string ApiVersion = "2025-03-01";
    private const string ClientUrl = "https://swalocaldeployv2-bndtgugjgqc3dhdx.b01.azurefd.net/downloads/a58ffd5ddfced557500b295844f2490acc313951/linux/StaticSitesClient";
    private const string ClientSha256 = "0a3c8166b05fa427ed57386d9ba3d82d4f3f3e4f66fabc26c1f934fa705458fa";

    internal static async Task PublishAsync(Guid subscriptionId, string artifact, CancellationToken cancellationToken)
    {
        var working = Directory.CreateTempSubdirectory("blog-swa-");
        try
        {
            var site = working.CreateSubdirectory("site").FullName;
            var marker = StaticSiteArtifact.Prepare(Path.GetFullPath(artifact), site);
            var binary = Path.Combine(working.FullName, "StaticSitesClient");
            await DownloadClientAsync(binary, cancellationToken);

            using var arm = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            var accessToken = await new AzureCliCredential().GetTokenAsync(
                new TokenRequestContext(["https://management.azure.com/.default"]), cancellationToken);
            var resourceId = $"/subscriptions/{subscriptionId:D}/resourceGroups/{AzureDeploymentOptions.ResourceGroupName}/providers/Microsoft.Web/staticSites/{SiteName}";

            async Task<JsonDocument> ReadAsync(HttpMethod method, string suffix)
            {
                using var request = new HttpRequestMessage(method, $"https://management.azure.com{resourceId}{suffix}?api-version={ApiVersion}");
                request.Headers.Authorization = new("Bearer", accessToken.Token);
                using var response = await arm.SendAsync(request, cancellationToken);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            }

            using var resource = await ReadAsync(HttpMethod.Get, "");
            using var domains = await ReadAsync(HttpMethod.Get, "/customDomains");
            var address = VerifySite(resource.RootElement, domains.RootElement, resourceId);
            using (var secrets = await ReadAsync(HttpMethod.Post, "/listSecrets"))
            {
                var key = secrets.RootElement.GetProperty("properties").GetProperty("apiKey").GetString();
                if (string.IsNullOrWhiteSpace(key))
                {
                    throw new InvalidOperationException("Azure returned no Static Web Apps deployment key.");
                }

                await UploadAsync(binary, working.FullName, site, key, cancellationToken);
            }

            // Wait only for read-back; a failed verification never repeats the upload.
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await VerifyPublicationAsync(address, site, marker, cancellationToken);
                    break;
                }
                catch (HttpRequestException) when (attempt < 6)
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                }
            }
        }
        finally
        {
            working.Delete(recursive: true);
        }
    }

    internal static IPAddress VerifySite(JsonElement site, JsonElement domains, string resourceId)
    {
        var properties = site.GetProperty("properties");
        if (!string.Equals(site.GetProperty("id").GetString(), resourceId, StringComparison.OrdinalIgnoreCase) ||
            properties.GetProperty("defaultHostname").GetString() != DefaultHostname ||
            site.GetProperty("sku").GetProperty("name").GetString() != "Standard" ||
            properties.GetProperty("publicNetworkAccess").GetString() != "Enabled" ||
            !properties.GetProperty("allowConfigFileUpdates").GetBoolean() ||
            properties.GetProperty("provider").GetString() is not ("Custom" or "SwaCli") ||
            (properties.TryGetProperty("repositoryUrl", out var repository) && !string.IsNullOrEmpty(repository.GetString())) ||
            !IPAddress.TryParse(properties.GetProperty("stableInboundIP").GetString(), out var address) ||
            !MatchesHostnames(properties.GetProperty("customDomains").EnumerateArray().Select(entry => entry.GetString())))
        {
            throw new InvalidOperationException("The Static Web Apps resource does not match the configured production site.");
        }

        if ((domains.TryGetProperty("nextLink", out var next) && !string.IsNullOrEmpty(next.GetString())) ||
            !MatchesHostnames(domains.GetProperty("value").EnumerateArray()
                .Select(entry => entry.GetProperty("properties"))
                .Where(entry => entry.GetProperty("status").GetString() == "Ready")
                .Select(entry => entry.GetProperty("domainName").GetString())) ||
            domains.GetProperty("value").GetArrayLength() != BlogDomains.PublicHostnames.Count())
        {
            throw new InvalidOperationException("The Static Web App must have exactly the four expected Ready custom domains.");
        }

        return address;
    }

    private static bool MatchesHostnames(IEnumerable<string?> names) =>
        names.Order(StringComparer.Ordinal).SequenceEqual(BlogDomains.PublicHostnames.Order(StringComparer.Ordinal));

    private static async Task DownloadClientAsync(string path, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture !=
            System.Runtime.InteropServices.Architecture.X64)
        {
            throw new PlatformNotSupportedException("Publication uses the pinned Linux x64 StaticSitesClient.");
        }

        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        await using (var incoming = await http.GetStreamAsync(ClientUrl, cancellationToken))
        await using (var file = File.Create(path))
        {
            await incoming.CopyToAsync(file, cancellationToken);
        }

        await using var client = File.OpenRead(path);
        if (!Convert.ToHexStringLower(await SHA256.HashDataAsync(client, cancellationToken)).Equals(ClientSha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The downloaded StaticSitesClient does not match its pinned SHA-256.");
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    internal static async Task UploadAsync(string binary, string working, string site, string key, CancellationToken cancellationToken)
    {
        // The shell only attaches /dev/null and execs the pinned client in the same process.
        // Its output may contain signed blob URLs; no output pipe or log file is retained.
        var start = new ProcessStartInfo("/bin/sh") { WorkingDirectory = working };
        foreach (var argument in new[] { "-c", """exec "$1" upload </dev/null >/dev/null 2>&1""", "swa-upload", binary })
        {
            start.ArgumentList.Add(argument);
        }
        start.Environment.Clear();
        start.Environment["HOME"] = working;
        foreach (var name in new[] { "PATH", "LANG", "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "NO_PROXY",
            "https_proxy", "http_proxy", "all_proxy", "no_proxy", "SSL_CERT_FILE", "SSL_CERT_DIR" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
            {
                start.Environment[name] = value;
            }
        }

        start.Environment["DEPLOYMENT_PROVIDER"] = "SwaCli";
        start.Environment["DEPLOYMENT_ACTION"] = "upload";
        start.Environment["APP_LOCATION"] = site;
        start.Environment["CONFIG_FILE_LOCATION"] = site;
        start.Environment["REPOSITORY_BASE"] = working;
        start.Environment["SKIP_APP_BUILD"] = "true";
        start.Environment["SKIP_API_BUILD"] = "true";
        start.Environment["VERBOSE"] = "false";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        timeout.Token.ThrowIfCancellationRequested();
        Process StartClient()
        {
            start.Environment["DEPLOYMENT_TOKEN"] = key;
            try
            {
                return Process.Start(start) ?? throw new InvalidOperationException("Could not start StaticSitesClient.");
            }
            finally
            {
                start.Environment.Remove("DEPLOYMENT_TOKEN");
            }
        }

        using var process = StartClient();
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // The client exited between the check and the kill.
                }

                using var teardown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await process.WaitForExitAsync(teardown.Token);
            }

            throw;
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"StaticSitesClient exited {process.ExitCode}. Check the production site before rerunning; uploader output is suppressed.");
        }
    }

    private static async Task VerifyPublicationAsync(IPAddress address, string site, string marker, CancellationToken cancellationToken)
    {
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                    errors == SslPolicyErrors.None && certificate is X509Certificate2 leaf &&
                    leaf.NotAfter.ToUniversalTime() >= DateTime.UtcNow.AddDays(30),
            },
            ConnectCallback = async (context, token) =>
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(address, context.DnsEndPoint.Port, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        var expected = await File.ReadAllBytesAsync(Path.Combine(site, "index.html"), cancellationToken);
        foreach (var host in BlogDomains.PublicHostnames.Prepend(DefaultHostname))
        {
            var uri = new Uri($"https://{host}/");
            using var head = new HttpRequestMessage(HttpMethod.Head, uri);
            using var header = await client.SendAsync(head, cancellationToken);
            using var page = await client.GetAsync(uri, cancellationToken);
            if (header.StatusCode != HttpStatusCode.OK || page.StatusCode != HttpStatusCode.OK ||
                !page.Headers.TryGetValues(StaticSiteArtifact.MarkerHeader, out var markers) ||
                !markers.SequenceEqual([marker]) ||
                !(await page.Content.ReadAsByteArrayAsync(cancellationToken)).AsSpan().SequenceEqual(expected))
            {
                throw new HttpRequestException($"{host} did not serve the uploaded artifact over trusted HTTPS.");
            }
        }

        await VerifyHistoricalUrlsAsync(client, site, cancellationToken);
    }

    internal static async Task VerifyHistoricalUrlsAsync(HttpClient client, string site, CancellationToken cancellationToken)
    {
        const string query = "?probe=one%20two&x=%2F&x=2";
        var origin = new Uri($"https://{DefaultHostname}/");
        await using var config = File.OpenRead(Path.Combine(site, StaticSiteArtifact.ConfigName));
        using var rules = await JsonDocument.ParseAsync(config, cancellationToken: cancellationToken);
        var aliases = rules.RootElement.GetProperty("routes").EnumerateArray()
            .Where(rule => rule.TryGetProperty("redirect", out _)).ToArray();

        async Task RequirePageAsync(HttpResponseMessage response, Uri url, string path, HttpStatusCode expectedStatus, CancellationToken ct)
        {
            var expected = await File.ReadAllBytesAsync(Path.Combine(site, path), ct);
            if (response.StatusCode != expectedStatus ||
                !(await response.Content.ReadAsByteArrayAsync(ct)).AsSpan().SequenceEqual(expected))
            {
                throw new HttpRequestException($"The Static Web App did not serve the expected response for {url.AbsolutePath}.");
            }
        }

        static bool SameUrl(Uri actual, Uri expected) => actual.AbsoluteUri == expected.AbsoluteUri;

        async Task<Uri> ReadRedirectAsync(Uri from, CancellationToken ct)
        {
            using var response = await client.GetAsync(from, ct);
            if (response.StatusCode != HttpStatusCode.MovedPermanently || response.Headers.Location is not { } location)
            {
                throw new HttpRequestException($"The Static Web App did not permanently redirect {from.AbsolutePath}.");
            }

            return new Uri(from, location);
        }

        await Parallel.ForEachAsync(aliases, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
            async (rule, ct) =>
            {
                var from = new Uri(origin, rule.GetProperty("route").GetString() + query);
                var to = new Uri(origin, rule.GetProperty("redirect").GetString()!);
                var redirected = await ReadRedirectAsync(from, ct);
                if (!SameUrl(redirected, to) && !SameUrl(redirected, new Uri(to, query)))
                {
                    throw new HttpRequestException($"The Static Web App did not preserve the historical URL {from.AbsolutePath}.");
                }

                var canonical = new Uri(to.AbsoluteUri.TrimEnd('/') + "/" + redirected.Query);
                using var landing = await client.GetAsync(redirected, ct);
                var index = Path.Combine(to.AbsolutePath.TrimStart('/'), "index.html");
                if (landing.StatusCode == HttpStatusCode.MovedPermanently &&
                    landing.Headers.Location is { } slashLocation && SameUrl(new Uri(redirected, slashLocation), canonical))
                {
                    using var directory = await client.GetAsync(canonical, ct);
                    await RequirePageAsync(directory, canonical, index, HttpStatusCode.OK, ct);
                }
                else
                {
                    await RequirePageAsync(landing, redirected, index, HttpStatusCode.OK, ct);
                }
            });

        // Raw index paths use SWA's built-in normalization, not the sibling redirect rules.
        var indexPath = "index.html";
        var redirectedIndex = await ReadRedirectAsync(new Uri(origin, indexPath + query), cancellationToken);
        if (!SameUrl(redirectedIndex, new Uri(origin, query)) &&
            !SameUrl(redirectedIndex, new Uri(origin, "index" + query)))
        {
            throw new HttpRequestException("The Static Web App did not preserve the query on the root index redirect.");
        }

        using var indexResponse = await client.GetAsync(redirectedIndex, cancellationToken);
        await RequirePageAsync(indexResponse, redirectedIndex, indexPath, HttpStatusCode.OK, cancellationToken);

        var missingPath = new Uri(origin, "/__swa-candidate-probe-not-found");
        using var missing = await client.GetAsync(missingPath, cancellationToken);
        await RequirePageAsync(missing, missingPath, "404.html", HttpStatusCode.NotFound, cancellationToken);

        var errorPath = new Uri(origin, "/404.html");
        using var errorPage = await client.GetAsync(errorPath, cancellationToken);
        var normalizedErrorPath = new Uri(origin, "/404");
        if (errorPage.StatusCode == HttpStatusCode.MovedPermanently && errorPage.Headers.Location is { } errorLocation &&
            SameUrl(new Uri(errorPath, errorLocation), normalizedErrorPath))
        {
            using var normalized = await client.GetAsync(normalizedErrorPath, cancellationToken);
            await RequirePageAsync(normalized, normalizedErrorPath, "404.html", HttpStatusCode.NotFound, cancellationToken);
        }
        else
        {
            await RequirePageAsync(errorPage, errorPath, "404.html", HttpStatusCode.NotFound, cancellationToken);
        }

        using var blocked = await client.GetAsync(new Uri(origin, "/web.config"), cancellationToken);
        if (blocked.StatusCode != HttpStatusCode.NotFound)
        {
            throw new HttpRequestException("The Static Web App did not block /web.config.");
        }
    }
}
