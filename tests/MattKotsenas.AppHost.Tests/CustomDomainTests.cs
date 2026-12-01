using Aspire.Hosting;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.Configuration;

namespace MattKotsenas.AppHost.Tests;

public sealed class CustomDomainTests
{
    [Theory]
    [InlineData("rootCustomDomainCertificateName", "managed-kotsenas-com-txt")]
    [InlineData("rootWwwCustomDomainCertificateName", "")]
    [InlineData("blogCustomDomainCertificateName", "")]
    [InlineData("blogWwwCustomDomainCertificateName", "")]
    public async Task DefaultBindingsUseSharedCertificateIdentity(string name, string expectedCertificate)
    {
        var token = TestContext.Current.CancellationToken;
        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<Projects.MattKotsenas_AppHost>(
            ["--operation", "publish"], token);
        appHost.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Parameters:{name}"] = null,
        });
        appHost.Services.Configure<PipelineOptions>(options => options.Step = WellKnownPipelineSteps.BeforeStart);
        await using var app = await appHost.BuildAsync(token);
        await app.StartAsync(token);
        var parameters = app.Services.GetRequiredService<DistributedApplicationModel>().Resources.OfType<ParameterResource>();
        var certificate = Assert.Single(parameters, parameter => parameter.Name == name);

        Assert.Equal(expectedCertificate, await certificate.GetValueAsync(token));

        await app.Services.GetRequiredService<ParameterProcessor>().InitializeParametersAsync([certificate]);

        Assert.Equal(expectedCertificate, await certificate.GetValueAsync(token));
    }

    [Theory]
    [InlineData("rootCustomDomainCertificateName", "managed-apex-alternate")]
    [InlineData("rootWwwCustomDomainCertificateName", "managed-www-kotsenas-com-txt")]
    [InlineData("blogCustomDomainCertificateName", "managed-matt-kotsenas-com-txt")]
    [InlineData("blogWwwCustomDomainCertificateName", "managed-www-matt-kotsenas-com")]
    public async Task ApprovedCertificateConfigurationSurvivesParameterInitialization(string name, string certificateName)
    {
        var token = TestContext.Current.CancellationToken;
        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<Projects.MattKotsenas_AppHost>(
            ["--operation", "publish"], token);
        using var configuration = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["Parameters"] = new Dictionary<string, string> { [name] = certificateName },
            })));
        appHost.Configuration.AddJsonStream(configuration);
        appHost.Services.Configure<PipelineOptions>(options => options.Step = WellKnownPipelineSteps.BeforeStart);
        await using var app = await appHost.BuildAsync(token);
        await app.StartAsync(token);
        var parameters = app.Services.GetRequiredService<DistributedApplicationModel>().Resources.OfType<ParameterResource>();
        var certificate = Assert.Single(parameters, parameter => parameter.Name == name);
        Assert.Equal(certificateName, await certificate.GetValueAsync(token));

        await app.Services.GetRequiredService<ParameterProcessor>().InitializeParametersAsync([certificate]);

        Assert.Equal(certificateName, await certificate.GetValueAsync(token));
    }

    [Theory]
    [InlineData("rootCustomDomain", "kotsenas.com")]
    [InlineData("rootWwwCustomDomain", "www.kotsenas.com")]
    [InlineData("blogCustomDomain", "matt.kotsenas.com")]
    [InlineData("blogWwwCustomDomain", "www.matt.kotsenas.com")]
    public async Task CertificateBindingRemainsDisabledUntilCertificateIsAssigned(
        string domainParameterName,
        string hostname)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var appHost = await DistributedApplicationTestingBuilder
            .CreateAsync<Projects.MattKotsenas_AppHost>(
                [
                    "--operation", "publish",
                ],
                cancellationToken);
        appHost.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Parameters:{domainParameterName}CertificateName"] = string.Empty,
        });
        appHost.Services.Configure<PipelineOptions>(
            options => options.Step = WellKnownPipelineSteps.BeforeStart);
        await using var app = await appHost.BuildAsync(cancellationToken);
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        await app.StartAsync(cancellationToken);
        var domain = Assert.Single(
            model.Resources.OfType<ParameterResource>(),
            parameter => parameter.Name == domainParameterName);
        var certificate = Assert.Single(
            model.Resources.OfType<ParameterResource>(),
            parameter => parameter.Name == $"{domainParameterName}CertificateName");

        Assert.Equal(
            hostname,
            await domain.GetValueAsync(cancellationToken));
        Assert.Equal(
            string.Empty,
            await certificate.GetValueAsync(cancellationToken));

        await app.Services.GetRequiredService<ParameterProcessor>()
            .InitializeParametersAsync([domain, certificate]);
        Assert.Equal(
            string.Empty,
            await certificate.GetValueAsync(cancellationToken));

        var blog = Assert.Single(
            model.Resources,
            resource => resource.Name == "blog");
        var target = Assert.Single(
            blog.Annotations.OfType<DeploymentTargetAnnotation>());
        var template = Assert
            .IsAssignableFrom<AzureBicepResource>(target.DeploymentTarget)
            .GetBicepTemplateString();

        Assert.Contains($"name: {domain.Name}", template);
        Assert.Contains(
            $"bindingType: ({certificate.Name} != '') ? 'SniEnabled' : 'Disabled'",
            template);
        Assert.Contains(
            $"certificateId: ({certificate.Name} != '') ? '${{container_apps_outputs_azure_container_apps_environment_id}}/managedCertificates/${{{certificate.Name}}}' : null",
            template);

        var certificateName = $"{hostname}-certificate";
        await certificate.SetValueAsync(certificateName, cancellationToken);
        Assert.Equal(
            certificateName,
            await certificate.GetValueAsync(cancellationToken));

        await certificate.SetValueAsync(string.Empty, cancellationToken);
        Assert.Equal(
            string.Empty,
            await certificate.GetValueAsync(cancellationToken));
    }
}
