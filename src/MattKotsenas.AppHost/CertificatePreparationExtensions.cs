using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Pipelines;
using Azure.Identity;
using Azure.Provisioning;
using Azure.Provisioning.AppContainers;
using Azure.Provisioning.Dns;
using Azure.Provisioning.Expressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MattKotsenas.AppHost;

#pragma warning disable ASPIREPIPELINES001
#pragma warning disable AZPROVISION001
internal static class CertificatePreparationExtensions
{
    internal static IDistributedApplicationBuilder AddCertificatePreparation(
        this IDistributedApplicationBuilder builder,
        IResourceBuilder<ParameterResource> dnsGroup)
    {
        builder.Services.AddOptions<CertificatePreparationOptions>()
            .Bind(builder.Configuration.GetSection("CertificatePreparation"));
        builder.Services.AddSingleton(services =>
        {
            var azure = services.GetRequiredService<IOptions<AzureDeploymentOptions>>().Value;
            return CertificatePreparationReader.Create(
                new AzureCliCredential(new AzureCliCredentialOptions { TenantId = azure.TenantId }),
                azure.SubscriptionId!);
        });
        CertificatePreparation? preparation = null;

        var request = builder.AddAzureInfrastructure("certificate-request", infrastructure =>
        {
            var environmentName = Parameter(infrastructure, "environmentName");
            var certificateName = Parameter(infrastructure, "certificateName");
            var hostname = Parameter(infrastructure, "hostname");
            var location = Parameter(infrastructure, "certificateLocation");
            _ = Parameter(infrastructure, "createMode");
            var environment = ContainerAppManagedEnvironment.FromExisting("environment");
            environment.Name = environmentName;
            infrastructure.Add(environment);
            var certificate = new ContainerAppManagedCertificate("certificate",
                ContainerAppManagedCertificate.ResourceVersions.V2025_07_01)
            {
                Parent = environment,
                Name = certificateName,
                Location = location,
                Properties = new()
                {
                    SubjectName = hostname,
                    DomainControlValidation = ManagedCertificateDomainControlValidation.TXT,
                },
            };
            certificate.BicepMetadata.Condition = NotEmpty("createMode");
            infrastructure.Add(certificate);
        })
            .WithParameter("environmentName", () => preparation?.EnvironmentId.Name ?? "not-requested")
            .WithParameter("certificateName", () => preparation?.CertificateName ?? "not-requested")
            .WithParameter("hostname", () => preparation?.Hostname ?? "not-requested.invalid")
            .WithParameter("certificateLocation", () => preparation?.Location ?? "westus3")
            .WithParameter("createMode", () => preparation?.CreateCertificate is true ? "create" : string.Empty);

        var validation = builder.AddAzureInfrastructure("certificate-validation", infrastructure =>
        {
            var zoneName = Parameter(infrastructure, "zoneName");
            var recordName = Parameter(infrastructure, "recordName");
            var token = Parameter(infrastructure, "token");
            var zone = DnsZone.FromExisting("zone");
            zone.Name = zoneName;
            infrastructure.Add(zone);
            var record = new DnsTxtRecord("challenge")
            {
                Parent = zone,
                Name = recordName,
                TtlInSeconds = 300,
                TxtRecords = { new DnsTxtRecordInfo { Values = { token } } },
            };
            record.BicepMetadata.Condition = NotEmpty("token");
            infrastructure.Add(record);
        })
            .WithParameter("zoneName", () => preparation?.ZoneName ?? BlogDomains.Root)
            .WithParameter("recordName", () => preparation?.RecordName ?? "not-requested")
            .WithParameter("token", () => preparation?.ChallengeTokenToPublish ?? string.Empty);
        validation.Resource.Scope = new AzureBicepResourceScope(dnsGroup.Resource);
        AzureBicepResource[] modules = [request.Resource, validation.Resource];

        builder.Pipeline.AddStep("certificate-preflight", async context =>
        {
            var selected = context.PipelineContext.SelectedSteps;
            if (!selected.Any(step => modules.Contains(step.Resource) ||
                step.Name is "prepare-certificates" or "confirm-certificate-request" or "read-certificate-challenge" or "approve-certificate-challenge"))
            {
                return;
            }
            if (!selected.Any(step => step.Name == "prepare-certificates"))
            {
                throw new InvalidOperationException("Select prepare-certificates; detached certificate steps cannot be run individually.");
            }
            var options = context.Services.GetRequiredService<IOptions<CertificatePreparationOptions>>().Value;
            var inspected = new CertificatePreparation(
                context.Services.GetRequiredService<CertificatePreparationReader>(),
                context.Services.GetRequiredService<IOptions<AzureDeploymentOptions>>().Value,
                options,
                (await dnsGroup.Resource.GetValueAsync(context.CancellationToken))!);
            await inspected.InspectAsync(context.CancellationToken);
            if (inspected.RequiresDnsApproval && string.IsNullOrEmpty(options.ApprovedValidationToken) &&
                !context.Services.GetRequiredService<IInteractionService>().IsAvailable)
            {
                throw new InvalidOperationException("Certificate preparation needs interactive TXT confirmation or an exact CertificatePreparation:ApprovedValidationToken before provisioning.");
            }
            preparation = inspected;
            context.Summary.Add("Certificate preparation", preparation.CertificateId.ToString());
            context.Summary.Add("Safety boundary", "No binding, routing, or cleanup; ARM writes are incremental and nontransactional.");
        }, requiredBy: WellKnownPipelineSteps.DeployPrereq);

        builder.Pipeline.AddStep("confirm-certificate-request",
            context => preparation!.ConfirmAsync(context.CancellationToken),
            dependsOn: WellKnownPipelineSteps.DeployPrereq);
        builder.Pipeline.AddStep("read-certificate-challenge",
            context => preparation!.ReadChallengeAsync(request.Resource.ProvisioningTaskCompletionSource!.Task, context.CancellationToken),
            dependsOn: "confirm-certificate-request");
        builder.Pipeline.AddStep("approve-certificate-challenge", async context =>
        {
            if (!preparation!.NeedsDnsWrite)
            {
                return;
            }
            var approved = context.Services.GetRequiredService<IOptions<CertificatePreparationOptions>>().Value.ApprovedValidationToken;
            if (string.IsNullOrEmpty(approved))
            {
                var interaction = context.Services.GetRequiredService<IInteractionService>();
                if (!interaction.IsAvailable)
                {
                    throw new InvalidOperationException("TXT confirmation is unavailable. No validation record will be published; inspect the pending Azure request.");
                }
                var answer = await interaction.PromptNotificationAsync("Approve certificate validation DNS",
                    $"Publish TXT {preparation.TxtId}, TTL {preparation.ChallengeTtl}, value '{preparation.ChallengeToken}'? The certificate request may remain active if you decline.",
                    new NotificationInteractionOptions
                    {
                        Intent = MessageIntent.Confirmation,
                        ShowSecondaryButton = true,
                        ShowDismiss = false,
                        PrimaryButtonText = "Publish TXT",
                        SecondaryButtonText = "Decline",
                    }, context.CancellationToken);
                if (answer.Canceled || !answer.Data)
                {
                    throw new OperationCanceledException("TXT publication declined; inspect the outstanding certificate request.");
                }
                approved = preparation.ChallengeToken;
            }
            await preparation.ApproveChallengeAsync(approved, context.CancellationToken);
        }, dependsOn: "read-certificate-challenge");
        builder.Pipeline.AddStep("prepare-certificates", async context =>
        {
            await preparation!.VerifyIssuedAsync(context.CancellationToken);
            context.Summary.Add("Managed certificate resource", $"{preparation.CertificateId}: Succeeded (not a TLS or renewal check)");
            if (preparation.ChallengeToken.Length > 0)
            {
                context.Summary.Add("Validation TXT retained", $"{preparation.RecordName}.{preparation.ZoneName}, TTL {preparation.ChallengeTtl}");
            }
        });

        request.WithPipelineConfiguration(context =>
        {
            var provisionRequest = context.GetSteps(request.Resource, WellKnownPipelineTags.ProvisionInfrastructure).Single();
            var provisionValidation = context.GetSteps(validation.Resource, WellKnownPipelineTags.ProvisionInfrastructure).Single();
            foreach (var step in new[] { provisionRequest, provisionValidation })
            {
                if (!step.RequiredBySteps.Remove(AzureEnvironmentResource.ProvisionInfrastructureStepName))
                {
                    throw new InvalidOperationException("The native certificate module aggregate dependency changed.");
                }
            }
            provisionRequest.DependsOn("confirm-certificate-request");
            provisionValidation.DependsOn("approve-certificate-challenge");
            var target = context.Steps.Single(step => step.Name == "prepare-certificates");
            target.DependsOn(provisionRequest);
            target.DependsOn(provisionValidation);
        });
        return builder;
    }

    private static ProvisioningParameter Parameter(AzureResourceInfrastructure infrastructure, string name)
    {
        var parameter = new ProvisioningParameter(name, typeof(string));
        infrastructure.Add(parameter);
        return parameter;
    }

    private static BicepValue<bool> NotEmpty(string parameterName) =>
        new(new BinaryExpression(new IdentifierExpression(parameterName),
            BinaryBicepOperator.NotEqual, new StringLiteralExpression("")));
}
#pragma warning restore AZPROVISION001
#pragma warning restore ASPIREPIPELINES001
