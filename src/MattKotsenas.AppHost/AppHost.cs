using MattKotsenas.AppHost;
using MattKotsenas.Hosting.Azure.Dns;

using Aspire.Hosting.Azure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

var builder = DistributedApplication.CreateBuilder(args);
builder.AddPublicHttpsHealthCheckPipeline(
    BlogDomains.PublicHostnames);

if (builder.ExecutionContext.IsRunMode)
{
    var repositoryRoot = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", ".."));
    var configuredPort = builder.Configuration.GetValue<int>("Blog:HostPort");
    builder.AddDockerfile("blog", repositoryRoot, "build/Dockerfile", stage: "dev")
        .WithHttpEndpoint(port: configuredPort is 0 ? null : configuredPort, targetPort: 1313, name: "http")
        .WithHttpHealthCheck("/", endpointName: "http")
        .WithExternalHttpEndpoints()
        .WithBindMount(repositoryRoot, "/src")
        .WithArgs("server", "--bind", "0.0.0.0");
}

if (builder.ExecutionContext.IsPublishMode)
{
    builder.Configuration["Azure:ResourceGroup"] ??= AzureDeploymentOptions.ResourceGroupName;
    builder.Services.AddOptions<AzureDeploymentOptions>()
        .Bind(builder.Configuration.GetSection("Azure"));
    builder.Services.AddSingleton<IValidateOptions<AzureDeploymentOptions>, AzureDeploymentOptionsValidator>();

    var legacyResourceGroup = builder.AddParameter(
        "legacyWebResourceGroupName",
        "Default-Web-WestUS",
        publishValueAsDefault: true);
    var legacyWeb = builder.AddLegacyWebAppReference(legacyResourceGroup);
    var dnsResourceGroup = builder.AddParameter(
        "dnsResourceGroupName",
        () => builder.Configuration["Parameters:dnsResourceGroupName"] ?? "dns",
        publishValueAsDefault: true);
    builder.AddDeploymentBootstrap(dnsResourceGroup, legacyResourceGroup);
    builder.AddStaticSiteCandidate();
    var rootZoneName = builder.AddParameter(
        "rootDnsZoneName",
        BlogDomains.Root,
        publishValueAsDefault: true);
    var blogZoneName = builder.AddParameter(
        "blogDnsZoneName",
        BlogDomains.Blog,
        publishValueAsDefault: true);
    var legacyRootVerificationId = builder.AddParameter(
        "legacyRootVerificationId",
        "F883000E15157DBAA27BE77E3C2BFB8F5B8D3E5BED81331607354AA636C349BE",
        publishValueAsDefault: true);
    var rootZone = builder
        .AddAzureDnsZone("root-zone", BlogDomains.Root)
        .PublishAsExisting(rootZoneName, dnsResourceGroup);
    rootZone.Resource.Scope =
        new AzureBicepResourceScope(dnsResourceGroup.Resource);
    var blogZone = builder
        .AddAzureDnsZone("blog-zone", BlogDomains.Blog)
        .PublishAsExisting(blogZoneName, dnsResourceGroup);
    blogZone.Resource.Scope =
        new AzureBicepResourceScope(dnsResourceGroup.Resource);
    var verificationId =
        legacyWeb.GetOutput("customDomainVerificationId");

    // Production routing changes and rollback are operator-owned, not part of preview deployment.
    rootZone
        .AddTxtRecordSet(
            "root-apex-verification",
            "asuid")
        .WithRecord(verificationId)
        .WithRecord(legacyRootVerificationId);
    rootZone
        .AddTxtRecordSet(
            "root-www-verification",
            "asuid.www")
        .WithRecord(verificationId);
    blogZone
        .AddTxtRecordSet(
            "blog-apex-verification",
            "asuid")
        .WithRecord(verificationId);
    blogZone
        .AddTxtRecordSet(
            "blog-www-verification",
            "asuid.www")
        .WithRecord(verificationId);
}

#pragma warning disable ASPIREPIPELINES005
builder.WithOutputDiffing();
#pragma warning restore ASPIREPIPELINES005

builder.Build().Run();
