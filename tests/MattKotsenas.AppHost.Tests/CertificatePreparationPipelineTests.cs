using Aspire.Hosting;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MattKotsenas.AppHost.Tests;

#pragma warning disable ASPIREPIPELINES001
public sealed class CertificatePreparationPipelineTests
{
    private static readonly string[] PreparationModules = ["certificate-request", "certificate-validation"];
    [Fact]
    public async Task PreparationSelectsOnlyCertificateAndChallengeModules()
    {
        await using var app = await CreateAsync();
        var steps = await CaptureAsync(app, "prepare-certificates");
        Assert.Equal(PreparationModules,
            steps.Where(s => s.Tags.Contains(WellKnownPipelineTags.ProvisionInfrastructure))
                .Select(s => s.Resource!.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(steps, s => s.Tags.Any(t => t is WellKnownPipelineTags.BuildCompute or WellKnownPipelineTags.PushContainerImage or WellKnownPipelineTags.DeployCompute));
    }

    [Theory]
    [InlineData("provision-certificate-request")]
    [InlineData("provision-certificate-validation")]
    [InlineData("confirm-certificate-request")]
    [InlineData("read-certificate-challenge")]
    [InlineData("approve-certificate-challenge")]
    public async Task DetachedStepsCannotBypassPreparation(string target)
    {
        await using var app = await CreateAsync();
        await CaptureAsync(app, target, runPreflight: true, expectedFailure: "Select prepare-certificates");
    }

    [Fact]
    public async Task DeclarationsContainOnlyConditionalCertificateAndTxtWrites()
    {
        await using var app = await CreateAsync();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var request = Assert.Single(model.Resources.OfType<AzureBicepResource>(), r => r.Name == "certificate-request").GetBicepTemplateString();
        var validation = Assert.Single(model.Resources.OfType<AzureBicepResource>(), r => r.Name == "certificate-validation").GetBicepTemplateString();
        Assert.Contains("Microsoft.App/managedEnvironments/managedCertificates@", request, StringComparison.Ordinal);
        Assert.Contains("if ((createMode != ''))", request, StringComparison.Ordinal);
        Assert.Contains("domainControlValidation: 'TXT'", request, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.App/containerApps@", request, StringComparison.Ordinal);
        Assert.Contains("Microsoft.Network/dnsZones/TXT@", validation, StringComparison.Ordinal);
        Assert.Contains("if ((token != ''))", validation, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.Network/dnsZones/CNAME@", validation, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("deploy")]
    [InlineData("bootstrap")]
    [InlineData("check-public-https")]
    public async Task OtherTargetsExcludeCertificatePreparation(string target)
    {
        await using var app = await CreateAsync();
        var steps = await CaptureAsync(app, target, runPreflight: true);
        Assert.DoesNotContain(steps, s => s.Resource?.Name is "certificate-request" or "certificate-validation");
        Assert.DoesNotContain(steps, s => s.Name is "read-certificate-challenge" or "prepare-certificates");
    }

    private static async Task<DistributedApplication> CreateAsync()
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.MattKotsenas_AppHost>(["--operation", "publish"], TestContext.Current.CancellationToken);
        builder.Configuration["Pipeline:ListSteps"] = "true";
        builder.Configuration["Azure:SubscriptionId"] = "invalid";
        builder.Configuration["Azure:Location"] = string.Empty;
        builder.Configuration["CertificatePreparation:Hostname"] = "invalid";
        builder.Configuration["AppHost:DeploymentStatePathSha256"] = string.Empty;
        builder.Configuration["AppHost:LegacyDeploymentStatePathSha256"] = string.Empty;
        builder.Services.Configure<PipelineOptions>(o => o.Step = WellKnownPipelineSteps.BeforeStart);
        var app = await builder.BuildAsync(TestContext.Current.CancellationToken);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static async Task<IReadOnlyList<PipelineStep>> CaptureAsync(
        DistributedApplication app, string target, bool runPreflight = false, string? expectedFailure = null)
    {
        var pipeline = app.Services.GetRequiredService<IDistributedApplicationPipeline>();
        pipeline.AddStep("test-stop", _ => throw new StopException(), dependsOn: runPreflight ? "certificate-preflight" : null);
        pipeline.AddPipelineConfiguration(c =>
        {
            foreach (var step in c.Steps.Where(s => s.Name is not "test-stop" and not "publish-and-diff-baseline" &&
                (!runPreflight || s.Name != "certificate-preflight")))
            {
                step.DependsOn("test-stop");
            }
            return Task.CompletedTask;
        });
        app.Services.GetRequiredService<IOptions<PipelineOptions>>().Value.Step = target;
        var context = new PipelineContext(app.Services.GetRequiredService<DistributedApplicationModel>(),
            app.Services.GetRequiredService<DistributedApplicationExecutionContext>(), app.Services, NullLogger.Instance, TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.ExecuteAsync(context));
        if (expectedFailure is null)
        {
            Assert.IsType<StopException>(error.InnerException);
        }
        else
        {
            Assert.Contains(expectedFailure, error.InnerException!.Message, StringComparison.Ordinal);
        }
        return context.SelectedSteps;
    }

    private sealed class StopException : Exception;
}
#pragma warning restore ASPIREPIPELINES001
