using Aspire.Hosting;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MattKotsenas.AppHost.Tests;

#pragma warning disable ASPIREPIPELINES001
public sealed class StaticSitePipelineTests
{
    [Theory]
    [InlineData(StaticSiteExtensions.Target, true)]
    [InlineData(StaticSiteExtensions.LegacyTarget, true)]
    [InlineData("deploy", false)]
    [InlineData("publish", false)]
    [InlineData("bootstrap", false)]
    [InlineData("check-public-https", false)]
    public async Task PublicationIsExplicitAndDoesNotSelectInfrastructure(string target, bool publishingSite)
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.MattKotsenas_AppHost>(["--operation", "publish"], ct);
        builder.Configuration["Pipeline:ListSteps"] = "true";
        builder.Services.Configure<PipelineOptions>(options => options.Step = WellKnownPipelineSteps.BeforeStart);
        await using var app = await builder.BuildAsync(ct);
        await app.StartAsync(ct);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var pipeline = app.Services.GetRequiredService<IDistributedApplicationPipeline>();
        pipeline.AddStep("stop-before-side-effects", _ => throw new StopException());
        pipeline.AddPipelineConfiguration(context =>
        {
            foreach (var step in context.Steps.Where(step => step.Name is not ("stop-before-side-effects" or "publish-and-diff-baseline")))
            {
                step.DependsOn("stop-before-side-effects");
            }

            return Task.CompletedTask;
        });
        app.Services.GetRequiredService<IOptions<PipelineOptions>>().Value.Step = target;
        var selection = new PipelineContext(model, app.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
            app.Services, NullLogger.Instance, ct);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.ExecuteAsync(selection));
        Assert.IsType<StopException>(error.InnerException);
        Assert.DoesNotContain(selection.SelectedSteps, step =>
            step.Resource?.Name == StaticSiteExtensions.ResourceName &&
            step.Tags.Contains(WellKnownPipelineTags.ProvisionInfrastructure));

        if (publishingSite)
        {
            Assert.Contains(selection.SelectedSteps, step => step.Name == StaticSiteExtensions.Target);
            Assert.DoesNotContain(selection.SelectedSteps, step => step.Tags.Any(tag => tag is
                WellKnownPipelineTags.ProvisionInfrastructure or WellKnownPipelineTags.BuildCompute or
                WellKnownPipelineTags.PushContainerImage or WellKnownPipelineTags.DeployCompute));
        }
        else
        {
            Assert.DoesNotContain(selection.SelectedSteps, step => step.Name == StaticSiteExtensions.Target);
        }
    }

    private sealed class StopException : Exception;
}
#pragma warning restore ASPIREPIPELINES001
