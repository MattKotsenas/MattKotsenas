namespace MattKotsenas.AppHost;

internal static class BlogDomains
{
    public const string Root = "kotsenas.com";
    public const string Blog = "matt.kotsenas.com";

    public static string ManagedCertificateName(string hostname) =>
        hostname == $"www.{Blog}"
            ? "managed-www-matt-kotsenas-com"
            : $"managed-{hostname.Replace('.', '-')}-txt";

    public static IEnumerable<string> PublicHostnames =>
    [
        Root,
        $"www.{Root}",
        Blog,
        $"www.{Blog}",
    ];
}
