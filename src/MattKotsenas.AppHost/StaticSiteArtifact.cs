using System.Security.Cryptography;
using System.Text.Json;

namespace MattKotsenas.AppHost;

internal static class StaticSiteArtifact
{
    internal const string MarkerHeader = "X-Blog-Artifact";
    internal const string ConfigName = "staticwebapp.config.json";
    internal const int ConfigLimit = 20 * 1024;

    internal static string Prepare(string source, string destination)
    {
        if (!File.Exists(Path.Combine(source, "index.html")) ||
            !File.Exists(Path.Combine(source, "404.html")))
        {
            throw new InvalidOperationException("The Hugo artifact must contain index.html and 404.html.");
        }

        var files = Directory.EnumerateFiles(source, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
        })
            .Select(path => Path.GetRelativePath(source, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(path => !path.Equals("web.config", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToArray();

        if (!files.Contains("index.html") || !files.Contains("404.html") ||
            files.Any(path => path.Equals(ConfigName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("The Hugo artifact is missing required pages or already contains SWA configuration.");
        }

        var routes = new List<object> { new { route = "/404.html", statusCode = 404 } };
        foreach (var path in files.Where(path => path.EndsWith("/index.html", StringComparison.Ordinal)))
        {
            var canonical = path[..^"/index.html".Length];
            var alias = canonical + ".html";
            if (Array.BinarySearch(files, alias, StringComparer.Ordinal) >= 0 ||
                canonical.Split('/').Any(segment => segment.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))))
            {
                throw new InvalidOperationException($"Cannot generate an unambiguous SWA route for {path}.");
            }

            routes.Add(new { route = "/" + alias, redirect = "/" + canonical, statusCode = 301 });
        }

        // Hash the paths and per-file digests, so a changed asset also changes the served marker.
        using var manifest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in files)
        {
            var target = Path.Combine(destination, path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(source, path), target);
            using var file = File.OpenRead(target);
            manifest.AppendData(JsonSerializer.SerializeToUtf8Bytes(path));
            manifest.AppendData(SHA256.HashData(file));
        }

        var headers = new Dictionary<string, string>
        {
            ["Strict-Transport-Security"] = "max-age=31536000",
            ["X-Content-Type-Options"] = "nosniff",
        };
        var routing = new
        {
            routes,
            trailingSlash = "auto",
            globalHeaders = headers,
            responseOverrides = new Dictionary<string, object> { ["404"] = new { rewrite = "/404.html" } },
            mimeTypes = new Dictionary<string, string> { [".webmanifest"] = "application/manifest+json" },
        };
        manifest.AppendData(JsonSerializer.SerializeToUtf8Bytes(routing));
        var marker = Convert.ToHexStringLower(manifest.GetHashAndReset());
        headers.Add(MarkerHeader, marker);

        var config = JsonSerializer.SerializeToUtf8Bytes(routing);

        if (config.Length > ConfigLimit)
        {
            throw new InvalidOperationException($"Generated SWA configuration exceeds {ConfigLimit} bytes.");
        }

        File.WriteAllBytes(Path.Combine(destination, ConfigName), config);
        return marker;
    }
}
