using System.Collections.Concurrent;

using Aspire.Hosting;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Pipelines;
using Azure.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MattKotsenas.AppHost.Tests;

#pragma warning disable ASPIREPIPELINES001
public sealed class CertificatePreparationExecutionTests
{
    private const string RequestModule = "certificate-request";
    private const string ValidationModule = "certificate-validation";
    private const string Hostname = "www.matt.kotsenas.com";
    private const string Token = "_execution-test-challenge";
    private const int NewRecordTtl = 300;
    private const string Location = "westus3";
    private const string DnsGroup = "dns";

    [Fact]
    public Task WritesChallengeWhileCertificateProvisioningIsPending() =>
        ExecutePreparationAsync(Scenario.PreapprovedToken);

    [Fact]
    public Task ReusesIssuedHttpCertificateWithoutWritingCertificateOrDns() =>
        ExecutePreparationAsync(Scenario.AlreadyIssued);

    [Fact]
    public Task PublishesExactChallengeOnlyAfterInteractiveApproval() =>
        ExecutePreparationAsync(Scenario.InteractiveApproval);

    [Fact]
    public Task DecliningInteractiveApprovalLeavesDnsUntouched() =>
        ExecutePreparationAsync(Scenario.InteractiveDecline);

    [Fact]
    public Task InvalidConfigurationStopsBeforeAzureLoginOrContextSetup() =>
        ExecutePreparationAsync(Scenario.InvalidConfiguration);

    [Fact]
    public Task MissingApprovalInNoninteractiveRunStopsBeforeProvisioning() =>
        ExecutePreparationAsync(Scenario.NoApprovalAvailable);

    [Fact]
    public Task UsesTheApprovedDnsResourceGroupForInspectionAndDeployment() =>
        ExecutePreparationAsync(Scenario.AlternateDnsGroup);

    [Fact]
    public Task ResumesPendingIssuanceAfterWritingOnlyDns() =>
        ExecutePreparationAsync(Scenario.ResumePending);

    private static async Task ExecutePreparationAsync(Scenario scenario)
    {
        var alreadyIssued = scenario == Scenario.AlreadyIssued;
        var dnsGroup = scenario == Scenario.AlternateDnsGroup ? "approved-other-dns" : DnsGroup;
        using var arm = new CertificatePreparationTests.ArmFixture(dnsGroup: dnsGroup);
        if (alreadyIssued)
        {
            arm.SetCertificate("Succeeded", method: "HTTP");
        }

        if (scenario == Scenario.ResumePending)
        {
            arm.SetCertificate("Pending", token: Token);
        }
        var certificate = new ResourceIdentifier(arm.CertificateId);
        var txt = new ResourceIdentifier(arm.TxtId);
        var testCancellation = TestContext.Current.CancellationToken;
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.MattKotsenas_AppHost>(
            ["--operation", "publish"], testCancellation);
        builder.Configuration["Pipeline:ListSteps"] = "true";
        builder.Configuration["Azure:SubscriptionId"] = scenario == Scenario.InvalidConfiguration ? "invalid" : certificate.SubscriptionId;
        builder.Configuration["Azure:ResourceGroup"] = certificate.ResourceGroupName;
        builder.Configuration["Azure:Location"] = Location;
        builder.Configuration["Parameters:dnsResourceGroupName"] = dnsGroup;
        builder.Configuration["CertificatePreparation:Hostname"] = Hostname;
        builder.Configuration["CertificatePreparation:ExclusiveNamesConfirmed"] = "true";
        builder.Configuration["CertificatePreparation:ValidationRecordName"] = alreadyIssued ? null : txt.Name;
        var preapproved = scenario is Scenario.PreapprovedToken or Scenario.AlternateDnsGroup or Scenario.ResumePending;
        builder.Configuration["CertificatePreparation:ApprovedValidationToken"] = preapproved ? Token : null;
        builder.Configuration["CertificatePreparation:ApprovedValidationRecordId"] = preapproved ? arm.TxtId : null;
        builder.Configuration["CertificatePreparation:ApprovedValidationTtl"] = preapproved ? "300" : null;
        builder.Configuration["AppHost:DeploymentStatePathSha256"] = string.Empty;
        builder.Configuration["AppHost:LegacyDeploymentStatePathSha256"] = string.Empty;
        builder.Services.Configure<PipelineOptions>(o => o.Step = WellKnownPipelineSteps.BeforeStart);
        builder.Services.AddSingleton(arm.Reader);

        var deployedModules = new ConcurrentBag<string>();
        var writes = new ConcurrentQueue<ResourceIdentifier>();
        var dnsWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<InteractionResult<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var interaction = new TestInteractionService();
        if (scenario is Scenario.InteractiveApproval or Scenario.InteractiveDecline)
        {
            interaction.NotifyAsync = message =>
            {
                Assert.Contains($"{txt},", message, StringComparison.Ordinal);
                Assert.Contains($"TTL {NewRecordTtl},", message, StringComparison.Ordinal);
                Assert.Contains($"'{Token}'", message, StringComparison.Ordinal);
                Assert.Equal([certificate], writes);
                Assert.DoesNotContain(ValidationModule, deployedModules);
                answer.SetResult(InteractionResult.Ok(scenario == Scenario.InteractiveApproval));
                return answer.Task;
            };
        }
        builder.Services.AddSingleton<IInteractionService>(interaction);

        await using var app = await builder.BuildAsync(testCancellation);
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var request = Assert.Single(model.Resources.OfType<AzureBicepResource>(), r => r.Name == RequestModule);
        var execution = app.Services.GetRequiredService<DistributedApplicationExecutionContext>();
        var pipeline = app.Services.GetRequiredService<IDistributedApplicationPipeline>();
        var azureSetup = new ConcurrentQueue<string>();
        // Startup also enumerates step factories. Wait for it before replacing them.
        await app.StartAsync(testCancellation);
        SubstituteAzureActions(model, azureSetup, DeployModuleAsync);
        app.Services.GetRequiredService<IOptions<PipelineOptions>>().Value.Step = "prepare-certificates";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(testCancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var context = new PipelineContext(model, execution, app.Services, NullLogger.Instance, deadline.Token);
        switch (scenario)
        {
            case Scenario.InvalidConfiguration:
            case Scenario.NoApprovalAvailable:
                var preflightFailure = await Record.ExceptionAsync(() => pipeline.ExecuteAsync(context));
                Assert.NotNull(preflightFailure);
                Assert.Empty(azureSetup);
                Assert.Contains(scenario == Scenario.InvalidConfiguration ? "Azure:SubscriptionId" : "needs interactive TXT confirmation",
                    preflightFailure.ToString(), StringComparison.Ordinal);
                Assert.Empty(deployedModules);
                Assert.Empty(writes);
                return;
            case Scenario.InteractiveDecline:
                var approvalFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.ExecuteAsync(context));
                var decline = Assert.IsType<OperationCanceledException>(approvalFailure.InnerException);
                Assert.Contains("TXT publication declined", decline.Message, StringComparison.Ordinal);
                Assert.False(deadline.IsCancellationRequested);
                Assert.Equal([RequestModule], deployedModules);
                Assert.Equal([certificate], writes);
                return;
            default:
                await pipeline.ExecuteAsync(context);
                break;
        }

        Assert.Contains("login", azureSetup);
        Assert.Contains("context", azureSetup);
        Assert.Equal([RequestModule, ValidationModule], deployedModules.Order(StringComparer.Ordinal));
        if (alreadyIssued)
        {
            Assert.Empty(writes);
            Assert.DoesNotContain(arm.Requests, id => id.ResourceType.Namespace == "Microsoft.Network");
        }
        else
        {
            Assert.Equal(scenario == Scenario.ResumePending ? [txt] : new[] { certificate, txt }, writes);
            Assert.Contains(certificate, arm.Requests);
            Assert.Contains(txt, arm.Requests);
        }

        async Task DeployModuleAsync(AzureBicepResource resource, CancellationToken cancellationToken)
        {
            deployedModules.Add(resource.Name);
            var parameters = resource.Parameters.ToDictionary(pair => pair.Key,
                pair => pair.Value is Func<object?> getter ? getter() : pair.Value);
            switch (resource.Name)
            {
                case RequestModule:
                    Assert.Equal(certificate.Parent!.Name, Value<string>("environmentName"));
                    Assert.Equal(certificate.Name, Value<string>("certificateName"));
                    Assert.Equal(Hostname, Value<string>("hostname"));
                    Assert.Equal(Location, Value<string>("certificateLocation"));
                    var createMode = Value<string>("createMode");
                    Assert.Equal(alreadyIssued || scenario == Scenario.ResumePending ? string.Empty : "create", createMode);
                    if (createMode.Length > 0)
                    {
                        Assert.False(dnsWritten.Task.IsCompleted);
                        writes.Enqueue(certificate);
                        arm.SetCertificate("Pending", token: Token);
                        // ARM may outlive a decline. Let the simulated operation return independently of DNS.
                        Task completion = scenario == Scenario.InteractiveDecline ? answer.Task : dnsWritten.Task;
                        await completion.WaitAsync(cancellationToken);
                    }
                    break;
                case ValidationModule:
                    if (scenario == Scenario.InteractiveApproval)
                    {
                        Assert.True(answer.Task.IsCompletedSuccessfully);
                        Assert.True((await answer.Task).Data);
                    }
                    var token = Value<string>("token");
                    Assert.Equal(alreadyIssued ? string.Empty : Token, token);
                    if (token.Length > 0)
                    {
                        var scopeGroup = resource.Scope!.ResourceGroup;
                        var resolvedGroup = scopeGroup is IValueProvider provider
                            ? await provider.GetValueAsync(cancellationToken)
                            : scopeGroup;
                        Assert.Equal(dnsGroup, resolvedGroup);
                        Assert.Equal(txt.Parent!.Name, Value<string>("zoneName"));
                        Assert.Equal(txt.Name, Value<string>("recordName"));
                        Assert.Contains($"TTL: {NewRecordTtl}", resource.GetBicepTemplateString(), StringComparison.Ordinal);
                        if (scenario != Scenario.ResumePending)
                        {
                            Assert.False(request.ProvisioningTaskCompletionSource!.Task.IsCompleted);
                        }
                        arm.SetTxt(NewRecordTtl, token);
                        writes.Enqueue(txt);
                        if (scenario == Scenario.ResumePending)
                        {
                            arm.OnRequest = id =>
                            {
                                if (id == arm.CertificateId)
                                {
                                    arm.SetCertificate("Succeeded");
                                }
                            };
                        }
                        else
                        {
                            arm.SetCertificate("Succeeded");
                        }
                        dnsWritten.SetResult();
                    }
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected Azure deployment: {resource.Name}.");
            }

            T Value<T>(string name) => Assert.IsType<T>(parameters[name]);
        }
    }

    // Keep the configured graph and scheduler; simulate only external Azure actions.
    private static void SubstituteAzureActions(DistributedApplicationModel model, ConcurrentQueue<string> azureSetup,
        Func<AzureBicepResource, CancellationToken, Task> deployAsync)
    {
        foreach (var resource in model.Resources)
        {
            foreach (var annotation in resource.Annotations.OfType<PipelineStepAnnotation>().ToArray())
            {
                resource.Annotations.Remove(annotation);
                resource.Annotations.Add(new PipelineStepAnnotation(async factoryContext =>
                {
                    var steps = await annotation.CreateStepsAsync(factoryContext);
                    return steps.Select(step =>
                    {
                        Func<PipelineStepContext, Task>? replacement = step.Name switch
                        {
                            "validate-azure-login" => _ =>
                            {
                                azureSetup.Enqueue("login");
                                return Task.CompletedTask;
                            }
                            ,
                            "create-provisioning-context" => _ =>
                            {
                                azureSetup.Enqueue("context");
                                return Task.CompletedTask;
                            }
                            ,
                            _ when step.Tags.Contains(WellKnownPipelineTags.ProvisionInfrastructure) => async context =>
                            {
                                var bicep = (AzureBicepResource)resource;
                                try
                                {
                                    await deployAsync(bicep, context.CancellationToken);
                                    bicep.ProvisioningTaskCompletionSource!.TrySetResult();
                                }
                                catch (Exception error)
                                {
                                    bicep.ProvisioningTaskCompletionSource!.TrySetException(error);
                                    throw;
                                }
                            }
                            ,
                            _ when resource is AzureEnvironmentResource => _ =>
                                throw new InvalidOperationException($"Unexpected Azure environment step: {step.Name}."),
                            _ => null,
                        };
                        return replacement is null ? step : new PipelineStep
                        {
                            Name = step.Name,
                            Description = step.Description,
                            Action = replacement,
                            DependsOnSteps = step.DependsOnSteps,
                            RequiredBySteps = step.RequiredBySteps,
                            Tags = step.Tags,
                            Resource = step.Resource,
                        };
                    }).ToArray();
                }));
            }
        }
    }

    private enum Scenario
    {
        PreapprovedToken,
        AlreadyIssued,
        InteractiveApproval,
        InteractiveDecline,
        NoApprovalAvailable,
        InvalidConfiguration,
        AlternateDnsGroup,
        ResumePending,
    }

    private sealed class TestInteractionService : IInteractionService
    {
        public Func<string, Task<InteractionResult<bool>>>? NotifyAsync { get; set; }

        public bool IsAvailable => NotifyAsync is not null;

        public Task<InteractionResult<bool>> PromptNotificationAsync(string title, string message,
            NotificationInteractionOptions? options = null, CancellationToken cancellationToken = default) =>
            NotifyAsync is not null ? NotifyAsync(message) : throw new InvalidOperationException("Unexpected notification.");

        public Task<InteractionResult<bool>> PromptConfirmationAsync(string title, string message,
            MessageBoxInteractionOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected confirmation.");

        public Task<InteractionResult<bool>> PromptMessageBoxAsync(string title, string message,
            MessageBoxInteractionOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected message box.");

        public Task<InteractionResult<InteractionInput>> PromptInputAsync(string title, string? message,
            string inputLabel, string placeHolder, InputsDialogInteractionOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected input.");

        public Task<InteractionResult<InteractionInput>> PromptInputAsync(string title, string? message,
            InteractionInput input, InputsDialogInteractionOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected input.");

        public Task<InteractionResult<InteractionInputCollection>> PromptInputsAsync(string title, string? message,
            IReadOnlyList<InteractionInput> inputs, InputsDialogInteractionOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected inputs.");

#pragma warning disable ASPIREINTERACTION001, ASPIRETERMINAL001 // Required interface members; unused in these tests.
        public Task<InteractionResult<bool>> PromptProgressAsync(string title,
            ProgressInteractionOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected progress.");

        public Task<InteractionResult<bool>> PromptTerminalAsync(string title, AspireTerminal terminal,
            TerminalInteractionOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected terminal.");
#pragma warning restore ASPIREINTERACTION001, ASPIRETERMINAL001
    }
}
#pragma warning restore ASPIREPIPELINES001
