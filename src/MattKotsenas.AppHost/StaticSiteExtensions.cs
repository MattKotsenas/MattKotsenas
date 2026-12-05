using Aspire.Hosting.Azure;
using Aspire.Hosting.Pipelines;
using Azure.Provisioning.AppService;
using Microsoft.Extensions.Configuration;

namespace MattKotsenas.AppHost;

#pragma warning disable ASPIREPIPELINES001
internal static class StaticSiteExtensions
{
    internal const string Target = "publish-static-site";
    internal const string ResourceName = "static-site";
    internal const string LegacyTarget = "publish-static-site-candidate";
    internal const string SiteName = "blog-4d762af4a80641ef91e3588f5ab5fed4";
    internal const string DefaultHostname = "witty-wave-019bd971e.4.azurestaticapps.net";

    internal static void AddStaticSite(this IDistributedApplicationBuilder builder)
    {
        var reference = builder.AddAzureInfrastructure(ResourceName, infrastructure =>
        {
            var site = StaticSite.FromExisting("site");
            site.Name = SiteName;
            infrastructure.Add(site);
        });

        reference.WithPipelineConfiguration(context =>
        {
            // Content publication reads the existing resource directly; it does not run an ARM deployment.
            var provision = context.GetSteps(reference.Resource, WellKnownPipelineTags.ProvisionInfrastructure).Single();
            provision.RequiredBySteps.Remove(AzureEnvironmentResource.ProvisionInfrastructureStepName);
        });

        builder.Pipeline.AddStep(Target, async context =>
        {
            var artifact = builder.Configuration["StaticSite:ArtifactDirectory"] ??
                builder.Configuration["StaticSiteCandidate:ArtifactDirectory"] ??
                throw new InvalidOperationException("Specify StaticSite:ArtifactDirectory using the prebuilt Hugo artifact.");
            var subscription = builder.Configuration["Azure:SubscriptionId"];
            if (!Guid.TryParse(subscription, out var subscriptionId))
            {
                throw new InvalidOperationException("Specify the production site's Azure subscription ID.");
            }

            await StaticSitePublication.PublishAsync(subscriptionId, artifact, context.CancellationToken);
            context.Summary.Add("Verified static site", DefaultHostname);
        });
        builder.Pipeline.AddStep(LegacyTarget, _ => Task.CompletedTask, dependsOn: Target);
    }
}
#pragma warning restore ASPIREPIPELINES001
