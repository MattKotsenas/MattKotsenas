using MattKotsenas.AppHost;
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

    var dnsResourceGroup = builder.AddParameter(
        "dnsResourceGroupName",
        () => builder.Configuration["Parameters:dnsResourceGroupName"] ?? "dns",
        publishValueAsDefault: true);
    builder.AddDeploymentBootstrap(dnsResourceGroup);
    builder.AddStaticSiteCandidate();
}

#pragma warning disable ASPIREPIPELINES005
builder.WithOutputDiffing();
#pragma warning restore ASPIREPIPELINES005

builder.Build().Run();
