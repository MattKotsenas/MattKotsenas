using System.Text.Json;

using Azure;
using Azure.Core;
using Azure.ResourceManager;
using Azure.ResourceManager.Resources;

namespace MattKotsenas.AppHost;

internal sealed class CertificatePreparationReader(ArmClient client)
{
    private const string ContainerAppsApiVersion = "2025-07-01";
    private const string DnsApiVersion = "2018-05-01";
    private static readonly ResourceType ApplicationType = "Microsoft.App/containerApps";
    private static readonly ResourceType EnvironmentType = "Microsoft.App/managedEnvironments";
    private static readonly ResourceType CertificateType = "Microsoft.App/managedEnvironments/managedCertificates";
    private static readonly ResourceType TxtType = "Microsoft.Network/dnsZones/TXT";
    private static readonly ResourceType CnameType = "Microsoft.Network/dnsZones/CNAME";

    internal static CertificatePreparationReader Create(
        TokenCredential credential,
        string subscriptionId,
        ArmClientOptions? options = null)
    {
        options ??= new ArmClientOptions();
        options.SetApiVersion(ApplicationType, ContainerAppsApiVersion);
        options.SetApiVersion(EnvironmentType, ContainerAppsApiVersion);
        options.SetApiVersion(CertificateType, ContainerAppsApiVersion);
        options.SetApiVersion(TxtType, DnsApiVersion);
        options.SetApiVersion(CnameType, DnsApiVersion);
        return new(new ArmClient(credential, subscriptionId, options));
    }

    internal async Task<CertificateApplication> GetApplicationAsync(
        ResourceIdentifier id,
        CancellationToken cancellationToken)
    {
        var data = await ReadAsync(id, ApplicationType, allowMissing: false, cancellationToken);
        using var properties = ReadProperties(data!);
        var root = properties.RootElement;
        var environmentId = ReadEnvironmentId(root, "environmentId");
        var legacyEnvironmentId = ReadEnvironmentId(root, "managedEnvironmentId");
        if (environmentId is not null && legacyEnvironmentId is not null &&
            !environmentId.Equals(legacyEnvironmentId))
        {
            throw new JsonException("Azure application response contains different environment IDs.");
        }

        var environment = environmentId ?? legacyEnvironmentId
            ?? throw new JsonException("Azure application response is missing an environment ID.");
        var ingress = RequireObject(RequireObject(root, "configuration"), "ingress");
        var hostnames = new List<string>();
        foreach (var domain in ReadArray(ingress, "customDomains"))
        {
            hostnames.Add(RequireString(domain, "name"));
        }

        return new(environment, hostnames);
    }

    internal async Task<CertificateEnvironment> GetEnvironmentAsync(
        ResourceIdentifier id,
        CancellationToken cancellationToken)
    {
        var data = await ReadAsync(id, EnvironmentType, allowMissing: false, cancellationToken);
        var location = data!.Location.Name;
        if (string.IsNullOrWhiteSpace(location))
        {
            throw new JsonException("Azure environment response is missing a location.");
        }

        return new(location);
    }

    internal async Task<PreparationCertificate?> GetCertificateAsync(
        ResourceIdentifier id,
        CancellationToken cancellationToken)
    {
        var data = await ReadAsync(id, CertificateType, allowMissing: true, cancellationToken);
        if (data is null)
        {
            return null;
        }

        using var properties = ReadProperties(data);
        var root = properties.RootElement;
        return new(
            RequireString(root, "subjectName"),
            RequireString(root, "provisioningState"),
            ReadString(root, "validationMethod") ?? ReadString(root, "domainControlValidation"),
            ReadString(root, "validationToken"));
    }

    internal async Task<PreparationTxt?> GetTxtAsync(
        ResourceIdentifier id,
        CancellationToken cancellationToken)
    {
        var data = await ReadAsync(id, TxtType, allowMissing: true, cancellationToken);
        if (data is null)
        {
            return null;
        }

        using var properties = ReadProperties(data);
        var root = properties.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("TTL", out var ttl) ||
            ttl.ValueKind != JsonValueKind.Number ||
            !ttl.TryGetInt64(out var seconds) || seconds < 0)
        {
            throw new JsonException("Azure TXT response is missing a valid TTL.");
        }

        var values = new List<string>();
        foreach (var entry in ReadArray(root, "TXTRecords"))
        {
            values.Add(string.Concat(ReadArray(entry, "value").Select(chunk =>
                chunk.ValueKind == JsonValueKind.String
                    ? chunk.GetString()
                    : throw new JsonException("Azure TXT entry contains a non-string chunk."))));
        }

        return new(seconds, values);
    }

    internal async Task<bool> HasCnameAsync(
        ResourceIdentifier id,
        CancellationToken cancellationToken) =>
        await ReadAsync(id, CnameType, allowMissing: true, cancellationToken) is not null;

    private async Task<GenericResourceData?> ReadAsync(
        ResourceIdentifier id,
        ResourceType resourceType,
        bool allowMissing,
        CancellationToken cancellationToken)
    {
        if (id.ResourceType != resourceType)
        {
            throw new ArgumentException($"Expected an Azure resource ID of type '{resourceType}'.", nameof(id));
        }

        try
        {
            var response = await client.GetGenericResource(id).GetAsync(cancellationToken);
            var data = response.Value.Data;
            if (!id.Equals(data.Id))
            {
                throw new JsonException("Azure response resource ID differs from the requested ID.");
            }

            return data;
        }
        catch (RequestFailedException exception) when (allowMissing && exception.Status == 404)
        {
            return null;
        }
    }

    private static JsonDocument ReadProperties(GenericResourceData data) =>
        data.Properties is { } properties
            ? JsonDocument.Parse(properties.ToMemory())
            : throw new JsonException("Azure resource response is missing properties.");

    private static ResourceIdentifier? ReadEnvironmentId(JsonElement parent, string name)
    {
        var value = ReadString(parent, name);
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (!value.StartsWith("/subscriptions/", StringComparison.OrdinalIgnoreCase) ||
            value.AsSpan().ContainsAny("?#\\%") ||
            !ResourceIdentifier.TryParse(value, out var id) ||
            id is null ||
            id.ResourceType != EnvironmentType ||
            id.Parent?.ResourceType != ResourceGroupResource.ResourceType ||
            string.IsNullOrWhiteSpace(id.Name) || id.Name is "." or ".." ||
            string.IsNullOrWhiteSpace(id.ResourceGroupName) || id.ResourceGroupName is "." or "..")
        {
            throw new JsonException($"Azure application response contains an invalid resource ID for '{name}'.");
        }

        return id;
    }

    private static JsonElement RequireObject(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object &&
        parent.TryGetProperty(name, out var child) &&
        child.ValueKind == JsonValueKind.Object
            ? child
            : throw new JsonException($"Expected an object for '{name}' in the Azure resource response.");

    private static string RequireString(JsonElement parent, string name) =>
        ReadString(parent, name) is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new JsonException($"Azure resource response is missing '{name}'.");

    private static string? ReadString(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Expected an object in the Azure resource response.");
        }

        return !parent.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null
            ? null
            : value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : throw new JsonException($"Expected a string for '{name}' in the Azure resource response.");
    }

    private static JsonElement.ArrayEnumerator ReadArray(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object &&
        parent.TryGetProperty(name, out var array) &&
        array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray()
            : throw new JsonException($"Expected an array for '{name}' in the Azure resource response.");
}

internal sealed record CertificateApplication(ResourceIdentifier EnvironmentId, IReadOnlyList<string> Hostnames);

internal sealed record CertificateEnvironment(string Location);

internal sealed record PreparationCertificate(
    string SubjectName,
    string State,
    string? ValidationMethod,
    string? Token);

internal sealed record PreparationTxt(long TimeToLive, IReadOnlyList<string> Values);
