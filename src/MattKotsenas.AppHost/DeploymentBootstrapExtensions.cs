using Aspire.Hosting.Pipelines;
using Azure.Provisioning;
using Azure.Provisioning.Authorization;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.Resources;
using Azure.Provisioning.Roles;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MattKotsenas.AppHost;

#pragma warning disable ASPIREPIPELINES001
internal static class DeploymentBootstrapExtensions
{
    internal static IDistributedApplicationBuilder AddDeploymentBootstrap(
        this IDistributedApplicationBuilder builder)
    {
        string? verifiedTenantId = null;

        var bootstrap = builder.AddAzureInfrastructure("deployment-bootstrap", infrastructure =>
        {
            var identity = new UserAssignedIdentity("deploymentIdentity")
            {
                Name = BootstrapPreflight.IdentityName,
            };
            infrastructure.Add(identity);
            infrastructure.Add(new FederatedIdentityCredential("githubMain")
            {
                Parent = identity,
                Name = BootstrapPreflight.CredentialName,
                // Keep the issuer literal: Uri serialization appends a trailing slash.
                IssuerUri = new BicepValue<Uri>(new StringLiteralExpression(BootstrapPreflight.Issuer)),
                Audiences = [BootstrapPreflight.Audience],
                Subject = BootstrapPreflight.Subject,
            });
            var contributor = ArmBuiltInRole.Contributor;
            infrastructure.Add(new RoleAssignment(ArmBuiltInRole.GetBuiltInRoleName(contributor))
            {
                Name = BicepFunction.CreateGuid(BicepFunction.GetResourceGroup().Id, identity.Id, contributor.ToString()),
                PrincipalId = identity.PrincipalId,
                PrincipalType = RoleManagementPrincipalType.ServicePrincipal,
                RoleDefinitionId = BicepFunction.GetSubscriptionResourceId("Microsoft.Authorization/roleDefinitions", contributor.ToString()),
            });
            infrastructure.Add(new ProvisioningOutput("clientId", typeof(string)) { Value = identity.ClientId });
            infrastructure.Add(new ProvisioningOutput("principalId", typeof(string)) { Value = identity.PrincipalId });
            infrastructure.Add(new ProvisioningOutput("tenantId", typeof(string)) { Value = identity.TenantId });
            infrastructure.Add(new ProvisioningOutput("subscriptionId", typeof(string)) { Value = BicepFunction.GetSubscription().SubscriptionId });
        });

        builder.Pipeline.AddStep(
            "bootstrap-preflight",
            async context =>
            {
                var provisionsBootstrap = context.PipelineContext.SelectedSteps.Any(step =>
                    step.Tags.Contains(WellKnownPipelineTags.ProvisionInfrastructure) &&
                    ReferenceEquals(bootstrap.Resource, step.Resource));
                if (!provisionsBootstrap)
                {
                    return;
                }

                var options = context.Services.GetRequiredService<IOptions<AzureDeploymentOptions>>();
                verifiedTenantId = await BootstrapPreflight.VerifyAsync(options, context.CancellationToken);
                context.Summary.Add("Bootstrap target", $"{options.Value.SubscriptionId}/{options.Value.ResourceGroup}");
                context.Summary.Add("GitHub subject", BootstrapPreflight.Subject);
            },
            requiredBy: WellKnownPipelineSteps.DeployPrereq);

        builder.Pipeline.AddStep(
            "bootstrap",
            async context =>
            {
                var cancellationToken = context.CancellationToken;
                var clientId = await bootstrap.GetOutput("clientId").GetValueAsync(cancellationToken);
                var tenantId = await bootstrap.GetOutput("tenantId").GetValueAsync(cancellationToken);
                var subscriptionId = await bootstrap.GetOutput("subscriptionId").GetValueAsync(cancellationToken);
                await GitHubBootstrap.ConfigureAsync(
                    clientId, tenantId, subscriptionId,
                    context.Services.GetRequiredService<IOptions<AzureDeploymentOptions>>().Value.SubscriptionId, verifiedTenantId, cancellationToken);
                context.Summary.Add("GitHub repository variables", "AZURE_CLIENT_ID, AZURE_TENANT_ID, AZURE_SUBSCRIPTION_ID");
            });

        bootstrap.WithPipelineConfiguration(context =>
        {
            var target = context.Steps.Single(step => step.Name == "bootstrap");
            var provision = context.GetSteps(bootstrap.Resource, WellKnownPipelineTags.ProvisionInfrastructure).Single();
            provision.RequiredBySteps.Remove(AzureEnvironmentResource.ProvisionInfrastructureStepName);
            target.DependsOn(provision);
        });

        return builder;
    }
}
#pragma warning restore ASPIREPIPELINES001
