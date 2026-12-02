using System.Text.Json;

namespace MattKotsenas.AppHost.Tests;

public sealed class StaticSiteArtifactTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();
    private string Source => Path.Combine(_temp.FullName, "hugo");
    private string Destination => Path.Combine(_temp.FullName, "swa");

    public StaticSiteArtifactTests()
    {
        Add("index.html", "home");
        Add("404.html", "missing page");
        Add("web.config", "IIS configuration");
    }

    [Theory]
    [InlineData("about")]
    [InlineData("posts/2026-update")]
    [InlineData("tags/aspire/2")]
    public void StagesHugoFilesWithSiblingRedirects(string canonical)
    {
        Add(canonical + "/index.html", "article");
        Add("site.webmanifest", "manifest");
        Assert.False(Directory.Exists(Destination));

        var marker = StaticSiteArtifact.Prepare(Source, Destination);

        Assert.Equal("IIS configuration", File.ReadAllText(Path.Combine(Source, "web.config")));
        Assert.False(File.Exists(Path.Combine(Destination, "web.config")));
        Assert.Equal("article", File.ReadAllText(Path.Combine(Destination, canonical, "index.html")));
        using var config = ReadConfig();
        var root = config.RootElement;
        var routes = root.GetProperty("routes").EnumerateArray().ToArray();
        Assert.Equal(2, routes.Length);
        var alias = Assert.Single(routes, route => route.GetProperty("route").GetString() == "/" + canonical + ".html");
        Assert.Equal("/" + canonical, alias.GetProperty("redirect").GetString());
        Assert.Equal(301, alias.GetProperty("statusCode").GetInt32());
        Assert.Equal("/404.html", root.GetProperty("responseOverrides").GetProperty("404").GetProperty("rewrite").GetString());
        Assert.Equal(404, Assert.Single(routes, route => route.GetProperty("route").GetString() == "/404.html").GetProperty("statusCode").GetInt32());
        Assert.Equal("auto", root.GetProperty("trailingSlash").GetString());
        Assert.Equal("application/manifest+json", root.GetProperty("mimeTypes").GetProperty(".webmanifest").GetString());
        var headers = root.GetProperty("globalHeaders");
        Assert.Equal("nosniff", headers.GetProperty("X-Content-Type-Options").GetString());
        Assert.Equal("max-age=31536000", headers.GetProperty("Strict-Transport-Security").GetString());
        Assert.Equal(marker, headers.GetProperty(StaticSiteArtifact.MarkerHeader).GetString());
        Assert.False(root.TryGetProperty("navigationFallback", out _));
    }

    [Fact]
    public void BuildMarkerChangesWhenAnAssetChangesButNotWhenOnlyIisConfigurationChanges()
    {
        Add("img/logo.svg", "original");
        var original = StaticSiteArtifact.Prepare(Source, Destination);
        Add("web.config", "IIS change");
        Assert.Equal(original, StaticSiteArtifact.Prepare(Source, Path.Combine(_temp.FullName, "iis-change")));
        Add("img/logo.svg", "changed");
        Assert.NotEqual(original, StaticSiteArtifact.Prepare(Source, Path.Combine(_temp.FullName, "asset-change")));
    }

    [Theory]
    [InlineData("404.html", false, "must contain")]
    [InlineData("staticwebapp.config.json", true, "already contains")]
    [InlineData("posts/sibling.html", true, "unambiguous")]
    [InlineData("posts/a+b/index.html", true, "unambiguous")]
    public void RejectsAnArtifactThatCannotBePublishedSafely(string path, bool add, string error)
    {
        Add("posts/sibling/index.html", "article");
        if (add)
        {
            Add(path, "conflict");
        }
        else
        {
            File.Delete(Path.Combine(Source, path));
        }

        Assert.Contains(error, Assert.Throws<InvalidOperationException>(() => StaticSiteArtifact.Prepare(Source, Destination)).Message);
        Assert.False(File.Exists(Path.Combine(Destination, StaticSiteArtifact.ConfigName)));
    }

    [Fact]
    public void RejectsConfigurationTooLargeForSwa()
    {
        for (var i = 0; i < 300; i++)
        {
            Add($"posts/{i:D3}-a-long-article-title/index.html", "article");
        }

        Assert.Contains("exceeds 20480 bytes", Assert.Throws<InvalidOperationException>(() =>
            StaticSiteArtifact.Prepare(Source, Destination)).Message);
    }

    private JsonDocument ReadConfig() =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Destination, StaticSiteArtifact.ConfigName)));

    private void Add(string relative, string content)
    {
        var file = Path.Combine(Source, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
