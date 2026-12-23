using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core;
using Dorc.Core.Events;
using Dorc.Core.Interfaces;
using Dorc.Core.VariableResolution;
using Dorc.Monitor.Notifications;
using Dorc.Monitor.RequestProcessors;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dorc.Monitor.Tests
{
    [TestClass]
    public class PendingRequestProcessorStopOnFailureTests
    {
        private ILoggerFactory mockLoggerFactory = null!;
        private IComponentProcessor mockComponentProcessor = null!;
        private IVariableScopeOptionsResolver mockVariableScopeOptionsResolver = null!;
        private IRequestsPersistentSource mockRequestsPersistentSource = null!;
        private IPropertyValuesPersistentSource mockPropertyValuesPersistentSource = null!;
        private IEnvironmentsPersistentSource mockEnvironmentsPersistentSource = null!;
        private IManageProjectsPersistentSource mockManageProjectsPersistentSource = null!;
        private IConfigValuesPersistentSource mockConfigValuesPersistentSource = null!;
        private IPropertyEvaluator mockPropertyEvaluator = null!;
        private IDeploymentEventsPublisher mockEventsPublisher = null!;
        private IGitHubArtifactDownloader mockGitHubArtifactDownloader = null!;
        private IDeploymentNotificationSink mockNotificationSink = null!;
        private IComponentsPersistentSource mockComponentsPersistentSource = null!;

        private PendingRequestProcessor sut = null!;

        [TestInitialize]
        public void Setup()
        {
            mockLoggerFactory = Substitute.For<ILoggerFactory>();
            mockLoggerFactory.CreateLogger(Arg.Any<string>()).Returns(Substitute.For<ILogger>());

            mockComponentProcessor = Substitute.For<IComponentProcessor>();
            mockVariableScopeOptionsResolver = Substitute.For<IVariableScopeOptionsResolver>();
            mockRequestsPersistentSource = Substitute.For<IRequestsPersistentSource>();
            mockRequestsPersistentSource.SetRequestStartStatus(
                Arg.Any<DeploymentRequestApiModel>(), Arg.Any<DeploymentRequestStatus>(), Arg.Any<DateTimeOffset>())
                .Returns(true);
            mockPropertyValuesPersistentSource = Substitute.For<IPropertyValuesPersistentSource>();
            mockEnvironmentsPersistentSource = Substitute.For<IEnvironmentsPersistentSource>();
            mockManageProjectsPersistentSource = Substitute.For<IManageProjectsPersistentSource>();
            mockConfigValuesPersistentSource = Substitute.For<IConfigValuesPersistentSource>();
            mockPropertyEvaluator = Substitute.For<IPropertyEvaluator>();
            mockEventsPublisher = Substitute.For<IDeploymentEventsPublisher>();
            mockGitHubArtifactDownloader = Substitute.For<IGitHubArtifactDownloader>();
            mockNotificationSink = Substitute.For<IDeploymentNotificationSink>();
            mockComponentsPersistentSource = Substitute.For<IComponentsPersistentSource>();
            mockGitHubArtifactDownloader.IsGitHubArtifactUrl(Arg.Any<string>()).Returns(false);

            // Common mock setup
            mockConfigValuesPersistentSource.GetConfigValue("ScriptRoot", Arg.Any<string>())
                .Returns("C:\\Scripts");
            mockConfigValuesPersistentSource.GetConfigValue("ScriptRoot")
                .Returns("C:\\Scripts");
            mockConfigValuesPersistentSource.GetConfigValue("DeploymentLogDir", Arg.Any<string>())
                .Returns("C:\\Logs");
            mockConfigValuesPersistentSource.GetAllConfigValues(true)
                .Returns(Enumerable.Empty<ConfigValueApiModel>());

            mockEnvironmentsPersistentSource.GetEnvironment(Arg.Any<string>())
                .Returns(new EnvironmentApiModel
                {
                    EnvironmentId = 1,
                    EnvironmentName = "TestEnv",
                    EnvironmentIsProd = false,
                    EnvironmentSecure = false
                });
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState(
                Arg.Any<string>(),
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<string>(),
                Arg.Any<int?>())
                .Returns(true);

            mockPropertyValuesPersistentSource.LoadAllPropertiesIntoCache()
                .Returns(new Dictionary<string, PropertyValueDto>());

            mockEventsPublisher.PublishRequestStatusChangedAsync(Arg.Any<DeploymentRequestEventData>())
                .Returns(Task.CompletedTask);
            mockEventsPublisher.PublishResultStatusChangedAsync(Arg.Any<DeploymentResultEventData>())
                .Returns(Task.CompletedTask);

            var lifecycleFinalizer = new EphemeralLifecycleFinalizer(
                Substitute.For<ILogger<EphemeralLifecycleFinalizer>>(),
                mockEnvironmentsPersistentSource,
                mockManageProjectsPersistentSource,
                mockRequestsPersistentSource,
                new DeploymentRequestDetailSerializer(),
                new Dorc.Core.Terraform.EphemeralRequestActivityReader(mockRequestsPersistentSource));

            sut = new PendingRequestProcessor(
                mockLoggerFactory,
                mockComponentProcessor,
                mockVariableScopeOptionsResolver,
                mockRequestsPersistentSource,
                mockPropertyValuesPersistentSource,
                mockEnvironmentsPersistentSource,
                mockConfigValuesPersistentSource,
                mockPropertyEvaluator,
                mockEventsPublisher,
                mockNotificationSink,
                mockGitHubArtifactDownloader,
                lifecycleFinalizer,
                componentsPersistentSource: mockComponentsPersistentSource);
        }

        private static RequestToProcessDto CreateRequest(List<ComponentApiModel> components)
        {
            var request = new DeploymentRequestApiModel
            {
                Id = 100,
                EnvironmentName = "TestEnv",
                IsProd = false,
                BuildNumber = "1.0.0",
                RequestDetails = "<details>"
            };

            var detail = new DeploymentRequestDetail
            {
                EnvironmentName = "TestEnv",
                Components = components.Select(c => c.ComponentName).ToList(),
                BuildDetail = new BuildDetail { DropLocation = "C:\\Drop" }
            };

            return new RequestToProcessDto(request, detail);
        }

        private void SetupOrderedComponents(List<ComponentApiModel> components)
        {
            mockRequestsPersistentSource
                .GetSubmittedComponents(Arg.Any<int>())
                .Returns(components);

            // Each component has a deployment result
            var results = components.Select(c => new DeploymentResultApiModel
            {
                Id = c.ComponentId!.Value,
                ComponentId = c.ComponentId!.Value,
                RequestId = 100,
                Status = DeploymentResultStatus.Pending.ToString()
            }).ToList();

            mockRequestsPersistentSource
                .GetDeploymentResultsForRequest(100)
                .Returns(results);
        }

        [TestMethod]
        public async Task Execute_ComponentFailsWithStopOnFailure_StopsRemainingComponents()
        {
            // Arrange
            var comp1 = new ComponentApiModel { ComponentId = 1, ComponentName = "Comp1", IsEnabled = true, StopOnFailure = true };
            var comp2 = new ComponentApiModel { ComponentId = 2, ComponentName = "Comp2", IsEnabled = true, StopOnFailure = false };
            var components = new List<ComponentApiModel> { comp1, comp2 };

            var dto = CreateRequest(components);
            SetupOrderedComponents(components);

            // comp1 returns false (failure)
            mockComponentProcessor.DeployComponentAsync(
                comp1, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns(false);

            // comp2 should never be called
            mockComponentProcessor.DeployComponentAsync(
                comp2, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns(true);

            // Act
            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            // Assert - comp2 was never deployed because comp1 had StopOnFailure=true
            await mockComponentProcessor.DidNotReceive().DeployComponentAsync(
                comp2, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>());

            // Assert - request marked as Failed
            mockRequestsPersistentSource.Received().SetRequestCompletionStatus(
                100,
                DeploymentRequestStatus.Failed,
                Arg.Any<DateTimeOffset>(),
                Arg.Any<string?>());
        }

        [TestMethod]
        public async Task Execute_ComponentFailsWithoutStopOnFailure_ContinuesRemainingComponents()
        {
            // Arrange
            var comp1 = new ComponentApiModel { ComponentId = 1, ComponentName = "Comp1", IsEnabled = true, StopOnFailure = false };
            var comp2 = new ComponentApiModel { ComponentId = 2, ComponentName = "Comp2", IsEnabled = true, StopOnFailure = false };
            var components = new List<ComponentApiModel> { comp1, comp2 };

            var dto = CreateRequest(components);
            SetupOrderedComponents(components);

            // comp1 returns false (failure), comp2 returns true (success)
            mockComponentProcessor.DeployComponentAsync(
                comp1, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns(false);

            mockComponentProcessor.DeployComponentAsync(
                comp2, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns(true);

            // Act
            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            // Assert - comp2 WAS deployed because StopOnFailure=false
            await mockComponentProcessor.Received().DeployComponentAsync(
                comp2, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>());
        }

        [TestMethod]
        public async Task Execute_ComponentFailsWithStopOnFailure_CancelsPendingResults()
        {
            // Arrange
            var comp1 = new ComponentApiModel { ComponentId = 1, ComponentName = "Comp1", IsEnabled = true, StopOnFailure = true };
            var comp2 = new ComponentApiModel { ComponentId = 2, ComponentName = "Comp2", IsEnabled = true, StopOnFailure = false };
            var components = new List<ComponentApiModel> { comp1, comp2 };

            var dto = CreateRequest(components);
            SetupOrderedComponents(components);

            var pendingResult = new DeploymentResultApiModel
            {
                Id = 2,
                ComponentId = 2,
                RequestId = 100,
                Status = DeploymentResultStatus.Pending.ToString()
            };

            // After the loop, GetDeploymentResultsForRequest is called again to find pending results
            mockRequestsPersistentSource
                .GetDeploymentResultsForRequest(100)
                .Returns(new List<DeploymentResultApiModel> { pendingResult });

            mockComponentProcessor.DeployComponentAsync(
                comp1, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns(false);

            // Act
            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            // Assert - pending result for comp2 was cancelled
            mockRequestsPersistentSource.Received().UpdateResultStatus(
                pendingResult,
                Arg.Is<DeploymentResultStatus>(s => s.Value == DeploymentResultStatus.Cancelled.Value));
        }

        [TestMethod]
        public async Task Execute_ComponentThrowsWithStopOnFailure_StopsRemainingComponents()
        {
            // Arrange - test the exception path still works
            var comp1 = new ComponentApiModel { ComponentId = 1, ComponentName = "Comp1", IsEnabled = true, StopOnFailure = true };
            var comp2 = new ComponentApiModel { ComponentId = 2, ComponentName = "Comp2", IsEnabled = true, StopOnFailure = false };
            var components = new List<ComponentApiModel> { comp1, comp2 };

            var dto = CreateRequest(components);
            SetupOrderedComponents(components);

            // comp1 throws an exception
            mockComponentProcessor.DeployComponentAsync(
                comp1, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns<Task<bool>>(x => throw new InvalidOperationException("Script failed"));

            // Act
            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            // Assert - comp2 was never deployed
            await mockComponentProcessor.DidNotReceive().DeployComponentAsync(
                comp2, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>());
        }

        // -------- GitHub artifact cleanup path --------

        [TestMethod]
        public async Task Execute_ConfirmationResume_DoesNotDispatchUnapprovedOrCompletedSiblings()
        {
            var components = new List<ComponentApiModel>
            {
                new() { ComponentId = 1, ComponentName = "Approved", IsEnabled = true, ComponentType = ComponentType.Terraform },
                new() { ComponentId = 2, ComponentName = "Unapproved", IsEnabled = true, ComponentType = ComponentType.Terraform },
                new() { ComponentId = 3, ComponentName = "AlreadyComplete", IsEnabled = true, ComponentType = ComponentType.PowerShell }
            };
            SetupOrderedComponents(components);
            mockRequestsPersistentSource.GetDeploymentResultsForRequest(100).Returns(new[]
            {
                new DeploymentResultApiModel { Id = 1, ComponentId = 1, RequestId = 100, Status = DeploymentResultStatus.Confirmed.ToString() },
                new DeploymentResultApiModel { Id = 2, ComponentId = 2, RequestId = 100, Status = DeploymentResultStatus.WaitingConfirmation.ToString() },
                new DeploymentResultApiModel { Id = 3, ComponentId = 3, RequestId = 100, Status = DeploymentResultStatus.Complete.ToString() }
            });
            mockComponentProcessor.DeployComponentAsync(
                components[0], Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>()).Returns(true);

            await sut.ExecuteAsync(CreateRequest(components), CancellationToken.None, mockLoggerFactory);

            await mockComponentProcessor.Received(1).DeployComponentAsync(
                components[0], Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>());
            Assert.AreEqual(1, mockComponentProcessor.ReceivedCalls()
                .Count(call => call.GetMethodInfo().Name == nameof(IComponentProcessor.DeployComponentAsync)));
            mockRequestsPersistentSource.Received().SetRequestCompletionStatus(
                100, DeploymentRequestStatus.WaitingConfirmation, Arg.Any<DateTimeOffset>(), Arg.Any<string?>());
        }

        [TestMethod]
        public async Task Execute_WhenRequestChangedBeforeStart_DoesNotDispatchOrOverwriteStatus()
        {
            mockRequestsPersistentSource.SetRequestStartStatus(
                Arg.Any<DeploymentRequestApiModel>(), Arg.Any<DeploymentRequestStatus>(), Arg.Any<DateTimeOffset>())
                .Returns(false);
            var components = new List<ComponentApiModel>
            {
                new() { ComponentId = 1, ComponentName = "Cancelled", IsEnabled = true }
            };
            SetupOrderedComponents(components);

            await sut.ExecuteAsync(CreateRequest(components), CancellationToken.None, mockLoggerFactory);

            Assert.IsFalse(mockComponentProcessor.ReceivedCalls().Any());
            mockRequestsPersistentSource.DidNotReceiveWithAnyArgs()
                .SetRequestCompletionStatus(default, default, default, default);
        }

        [TestMethod]
        public async Task Execute_WithGitHubArtifactDropLocation_CleansUpResolvedPathAfterDeployment()
        {
            // Arrange
            var artifactUrl = "https://api.github.com/repos/sefe/dorc-rabbitmq-installer/actions/artifacts/1234/zip";
            var resolvedLocalPath = Path.Join(Path.GetTempPath(), "dorc-artifacts", Guid.NewGuid().ToString("N"));

            mockGitHubArtifactDownloader.IsGitHubArtifactUrl(artifactUrl).Returns(true);
            mockGitHubArtifactDownloader.DownloadAndExtract(artifactUrl).Returns(resolvedLocalPath);

            var comp1 = new ComponentApiModel { ComponentId = 1, ComponentName = "Comp1", IsEnabled = true };
            var components = new List<ComponentApiModel> { comp1 };
            SetupOrderedComponents(components);
            mockComponentProcessor.DeployComponentAsync(
                comp1, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns(true);

            var dto = new RequestToProcessDto(
                new DeploymentRequestApiModel
                {
                    Id = 100,
                    EnvironmentName = "TestEnv",
                    IsProd = false,
                    BuildNumber = "1.0.0",
                    RequestDetails = "<details>"
                },
                new DeploymentRequestDetail
                {
                    EnvironmentName = "TestEnv",
                    Components = new List<string> { "Comp1" },
                    BuildDetail = new BuildDetail { DropLocation = artifactUrl }
                });

            // Act
            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            // Assert — the downloader was consulted for the URL, extraction
            // returned our fake path, and the finally block cleaned it up
            // exactly once using that exact path.
            mockGitHubArtifactDownloader.Received(1).DownloadAndExtract(artifactUrl);
            mockGitHubArtifactDownloader.Received(1).Cleanup(resolvedLocalPath);
        }

        [TestMethod]
        public async Task Execute_WithGitHubArtifactDropLocation_CleansUpEvenWhenDeploymentFails()
        {
            // The cleanup guarantee MUST hold even on a failed deployment —
            // that's the whole point of having it in the finally block.
            var artifactUrl = "https://api.github.com/repos/o/r/actions/artifacts/9999/zip";
            var resolvedLocalPath = Path.Join(Path.GetTempPath(), "dorc-artifacts", Guid.NewGuid().ToString("N"));

            mockGitHubArtifactDownloader.IsGitHubArtifactUrl(artifactUrl).Returns(true);
            mockGitHubArtifactDownloader.DownloadAndExtract(artifactUrl).Returns(resolvedLocalPath);

            var comp1 = new ComponentApiModel { ComponentId = 1, ComponentName = "Comp1", IsEnabled = true, StopOnFailure = true };
            var components = new List<ComponentApiModel> { comp1 };
            SetupOrderedComponents(components);
            mockComponentProcessor.DeployComponentAsync(
                comp1, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns<Task<bool>>(x => throw new InvalidOperationException("deployment blew up"));

            var dto = new RequestToProcessDto(
                new DeploymentRequestApiModel
                {
                    Id = 100, EnvironmentName = "TestEnv", IsProd = false,
                    BuildNumber = "1.0.0", RequestDetails = "<details>"
                },
                new DeploymentRequestDetail
                {
                    EnvironmentName = "TestEnv",
                    Components = new List<string> { "Comp1" },
                    BuildDetail = new BuildDetail { DropLocation = artifactUrl }
                });

            // Act
            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            // Assert — cleanup still fires even though deployment failed
            mockGitHubArtifactDownloader.Received(1).Cleanup(resolvedLocalPath);
        }

        [TestMethod]
        public async Task Execute_WithLocalDropLocation_DoesNotCallCleanup()
        {
            // Regression guard: if the DropLocation isn't a GitHub artifact URL,
            // Cleanup must NOT be called — there's nothing to clean up and
            // calling Cleanup on a random local path could delete shared data.
            var comp1 = new ComponentApiModel { ComponentId = 1, ComponentName = "Comp1", IsEnabled = true };
            var components = new List<ComponentApiModel> { comp1 };
            SetupOrderedComponents(components);
            mockComponentProcessor.DeployComponentAsync(
                comp1, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns(true);

            // Default mock: IsGitHubArtifactUrl returns false (set in Setup)
            var dto = CreateRequest(components); // DropLocation = "C:\\Drop"

            // Act
            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            // Assert — downloader APIs never consulted for a non-UNC/non-URL drop
            mockGitHubArtifactDownloader.DidNotReceive().DownloadAndExtract(Arg.Any<string>());
            mockGitHubArtifactDownloader.DidNotReceive().Cleanup(Arg.Any<string>());
        }

        [TestMethod]
        public async Task Execute_DestroyRequest_ReversesComponentExecutionOrderAndPropagatesDestroyMarker()
        {
            mockEnvironmentsPersistentSource.GetEnvironment(Arg.Any<string>())
                .Returns(new EnvironmentApiModel
                {
                    EnvironmentId = 1,
                    EnvironmentName = "TestEnv",
                    IsEphemeral = true,
                    EnvironmentIsProd = false
                });
            mockEnvironmentsPersistentSource.DeleteEnvironmentInternal(1).Returns(true);

            var postgres = new ComponentApiModel { ComponentId = 1, ComponentName = "Infra-Postgres", IsEnabled = true, ComponentType = ComponentType.Terraform };
            var kafka = new ComponentApiModel { ComponentId = 2, ComponentName = "Infra-Kafka", IsEnabled = true, ComponentType = ComponentType.Terraform };
            var components = new List<ComponentApiModel> { postgres, kafka };
            SetupOrderedComponents(components);

            var executedOrder = new List<string>();
            IDictionary<string, VariableValue>? capturedProps = null;
            mockComponentProcessor.DeployComponentAsync(
                Arg.Do<ComponentApiModel>(c => executedOrder.Add(c.ComponentName!)),
                Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Do<IDictionary<string, VariableValue>>(p => capturedProps = p),
                Arg.Any<CancellationToken>())
                .Returns(true);

            var dto = CreateRequest(components);
            dto.Details.Properties = new List<PropertyPair>
            {
                new("TerraformOperation", "Destroy")
            };

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            CollectionAssert.AreEqual(new[] { "Infra-Kafka", "Infra-Postgres" }, executedOrder);
            Assert.IsNotNull(capturedProps);
            Assert.AreEqual("Destroy", capturedProps[ComponentProcessor.TerraformOperationPropertyName].Value);
        }

        [TestMethod]
        public async Task Execute_DestroyRequest_OnNonEphemeralOrProdEnvironment_FailsImmediatelyWithoutExecutingComponents()
        {
            var postgres = new ComponentApiModel { ComponentId = 1, ComponentName = "Infra-Postgres", IsEnabled = true, ComponentType = ComponentType.Terraform };
            SetupOrderedComponents(new List<ComponentApiModel> { postgres });

            // 1) Non-ephemeral environment
            mockEnvironmentsPersistentSource.GetEnvironment(Arg.Any<string>()).Returns(new EnvironmentApiModel
            {
                EnvironmentId = 1, EnvironmentName = "TestEnv", IsEphemeral = false, EnvironmentIsProd = false
            });
            var dtoNonEph = CreateRequest(new List<ComponentApiModel> { postgres });
            dtoNonEph.Details.Properties = new List<PropertyPair> { new("TerraformOperation", "Destroy") };
            await sut.ExecuteAsync(dtoNonEph, CancellationToken.None, mockLoggerFactory);

            // 2) Production ephemeral environment
            mockEnvironmentsPersistentSource.GetEnvironment(Arg.Any<string>()).Returns(new EnvironmentApiModel
            {
                EnvironmentId = 2, EnvironmentName = "TestEnv", IsEphemeral = true, EnvironmentIsProd = true
            });
            var dtoProd = CreateRequest(new List<ComponentApiModel> { postgres });
            dtoProd.Details.Properties = new List<PropertyPair> { new("TerraformOperation", "Destroy") };
            await sut.ExecuteAsync(dtoProd, CancellationToken.None, mockLoggerFactory);

            // 3) Ephemeral environment with IsProd request flag
            mockEnvironmentsPersistentSource.GetEnvironment(Arg.Any<string>()).Returns(new EnvironmentApiModel
            {
                EnvironmentId = 3, EnvironmentName = "TestEnv", IsEphemeral = true, EnvironmentIsProd = false
            });
            var dtoReqProd = CreateRequest(new List<ComponentApiModel> { postgres });
            dtoReqProd.Request.IsProd = true;
            dtoReqProd.Details.Properties = new List<PropertyPair> { new("TerraformOperation", "Destroy") };
            await sut.ExecuteAsync(dtoReqProd, CancellationToken.None, mockLoggerFactory);

            // 4) Already-deleted environment (environment == null) on DestroyRequest -> completes cleanly without throwing NRE
            mockEnvironmentsPersistentSource.GetEnvironment(Arg.Any<string>()).Returns((EnvironmentApiModel?)null);
            var dtoDeletedEnv = CreateRequest(new List<ComponentApiModel> { postgres });
            dtoDeletedEnv.Details.Properties = new List<PropertyPair> { new("TerraformOperation", "Destroy") };
            await sut.ExecuteAsync(dtoDeletedEnv, CancellationToken.None, mockLoggerFactory);

            // 5) Missing environment (environment == null) on non-destroy request -> throws InvalidOperationException and marks Failed
            var dtoMissingNonDestroy = CreateRequest(new List<ComponentApiModel> { postgres });
            await sut.ExecuteAsync(dtoMissingNonDestroy, CancellationToken.None, mockLoggerFactory);

            await mockComponentProcessor.DidNotReceiveWithAnyArgs().DeployComponentAsync(
                default!, default!, default, default, default, default, default!, default!, default!, default);
            mockRequestsPersistentSource.Received(3).SetRequestCompletionStatus(
                100,
                DeploymentRequestStatus.Failed,
                Arg.Any<DateTimeOffset>(),
                Arg.Any<string>());
            mockRequestsPersistentSource.Received(1).SetRequestCompletionStatus(
                100,
                DeploymentRequestStatus.Errored,
                Arg.Any<DateTimeOffset>(),
                Arg.Any<string>());
            mockRequestsPersistentSource.Received(1).SetRequestCompletionStatus(
                100,
                DeploymentRequestStatus.Completed,
                Arg.Any<DateTimeOffset>(),
                null);
        }

        [TestMethod]
        public async Task Execute_DestroyRequest_IncludesDisabledTerraformComponentsAndChainsDeferredValidationRequests()
        {
            var ephEnv = new EnvironmentApiModel
            {
                EnvironmentId = 70,
                EnvironmentName = "eph-pr-70",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.Provisioning
            };
            mockEnvironmentsPersistentSource.GetEnvironment(Arg.Any<string>())
                .Returns(_ => new EnvironmentApiModel
                {
                    EnvironmentId = 70,
                    EnvironmentName = "eph-pr-70",
                    IsEphemeral = true,
                    EnvironmentIsProd = false,
                    EphemeralState = EphemeralEnvironmentStates.Provisioning
                });
            mockEnvironmentsPersistentSource.DeleteEnvironmentInternal(70).Returns(true);

            // Destroy request with a disabled Terraform component must still tear it down (both when result is Disabled and Pending)
            var disabledTf = new ComponentApiModel { ComponentId = 1, ComponentName = "DisabledTf", IsEnabled = false, ComponentType = ComponentType.Terraform };
            SetupOrderedComponents(new List<ComponentApiModel> { disabledTf });
            mockRequestsPersistentSource.GetDeploymentResultsForRequest(100).Returns(new List<DeploymentResultApiModel>
            {
                new() { Id = 10, ComponentId = 1, RequestId = 100, Status = DeploymentResultStatus.Disabled.ToString() }
            });
            mockComponentProcessor.DeployComponentAsync(
                disabledTf, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns(true);

            var destroyDto = CreateRequest(new List<ComponentApiModel> { disabledTf });
            destroyDto.Details.Properties = new List<PropertyPair>
            {
                new("TerraformOperation", "Destroy"),
                new("EphemeralEnvironmentId", "0")
            };
            await sut.ExecuteAsync(destroyDto, CancellationToken.None, mockLoggerFactory);
            await mockComponentProcessor.Received(1).DeployComponentAsync(
                disabledTf, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>());

            // DeferredValidationComponents chaining:
            // 1) Valid component IDs & tokens -> submits chained validation request and transitions to Testing
            var valComp = new ComponentApiModel
            {
                ComponentId = 201,
                ComponentName = "SmokeValidation",
                IsEnabled = true,
                Children = new List<ComponentApiModel>
                {
                    new()
                    {
                        ComponentId = 203,
                        ComponentName = "NestedSmokeValidation",
                        IsEnabled = true,
                        Children = new List<ComponentApiModel>()
                    }
                }
            };
            var nullNameComp = new ComponentApiModel { ComponentId = 202, ComponentName = "", IsEnabled = true };
            var nullIdComp = new ComponentApiModel { ComponentId = null, ComponentName = "NoId", IsEnabled = true };
            mockEnvironmentsPersistentSource.GetMappedProjects(Arg.Any<string>()).Returns(new List<ProjectApiModel>
            {
                new() { ProjectId = 1, ProjectName = "TestProject" },
                new() { ProjectId = 2, ProjectName = "EmptyProject" },
                new() { ProjectId = 3, ProjectName = "ExtraProject" }
            });
            mockManageProjectsPersistentSource.GetOrderedComponents(2).Returns((IEnumerable<ComponentApiModel>)null!);
            mockManageProjectsPersistentSource.GetOrderedComponents(3).Returns(new List<ComponentApiModel> { valComp, nullNameComp, nullIdComp });
            mockRequestsPersistentSource.SubmitRequest(Arg.Any<Dorc.PersistentData.Model.DeploymentRequest>()).Returns(888);

            var provComp = new ComponentApiModel { ComponentId = 10, ComponentName = "Infra", IsEnabled = true };
            SetupOrderedComponents(new List<ComponentApiModel> { provComp });
            mockComponentProcessor.DeployComponentAsync(
                provComp, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns(true);

            var deferredDto = CreateRequest(new List<ComponentApiModel> { provComp });
            deferredDto.Details.Properties = new List<PropertyPair>
            {
                new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "201,203,999,NamedValidation"),
                new(TerraformDestroyOperationConstants.DeferredValidationBuildNumPropertyName, "20260417.99"),
                new(TerraformDestroyOperationConstants.DeferredValidationBuildUrlPropertyName, "https://dev.azure.com/org/proj/_build/results?buildId=99"),
                new(TerraformDestroyOperationConstants.EphemeralTargetStatePropertyName, EphemeralEnvironmentStates.Testing),
                new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "70"),
                new("CustomProp", "Val")
            };
            await sut.ExecuteAsync(deferredDto, CancellationToken.None, mockLoggerFactory);
            mockRequestsPersistentSource.Received(1).SubmitRequest(
                Arg.Is<Dorc.PersistentData.Model.DeploymentRequest>(r =>
                    r.Components == "SmokeValidation|NestedSmokeValidation|999|NamedValidation" &&
                    r.BuildNumber == "20260417.99" &&
                    r.BuildUri == "vstfs:///Build/Build/99" &&
                    r.DropLocation == "C:\\Drop"));
            mockEnvironmentsPersistentSource.Received().TryTransitionEphemeralState(
                "eph-pr-70",
                Arg.Any<IReadOnlyCollection<string>>(),
                EphemeralEnvironmentStates.Testing,
                70);

            // Destroy request when environment is already in TeardownFailed STILL executes to clean up remaining resources (Fix #4), without deleting metadata
            mockEnvironmentsPersistentSource.GetEnvironment(Arg.Any<string>())
                .Returns(_ => new EnvironmentApiModel
                {
                    EnvironmentId = 70,
                    EnvironmentName = "eph-pr-70",
                    IsEphemeral = true,
                    EnvironmentIsProd = false,
                    EphemeralState = EphemeralEnvironmentStates.TeardownFailed
                });
            SetupOrderedComponents(new List<ComponentApiModel> { disabledTf });
            mockEnvironmentsPersistentSource.ClearReceivedCalls();
            var siblingDestroyAfterFail = CreateRequest(new List<ComponentApiModel> { disabledTf });
            siblingDestroyAfterFail.Details.Properties = new List<PropertyPair> { new("TerraformOperation", "Destroy") };
            await sut.ExecuteAsync(siblingDestroyAfterFail, CancellationToken.None, mockLoggerFactory);
            Assert.AreEqual(DeploymentRequestStatus.Completed.ToString(), siblingDestroyAfterFail.Request.Status);
            mockEnvironmentsPersistentSource.DidNotReceive().DeleteEnvironmentInternal(70);
            mockEnvironmentsPersistentSource.GetEnvironment(Arg.Any<string>())
                .Returns(_ => new EnvironmentApiModel
                {
                    EnvironmentId = 70,
                    EnvironmentName = "eph-pr-70",
                    IsEphemeral = true,
                    EnvironmentIsProd = false,
                    EphemeralState = EphemeralEnvironmentStates.Provisioning
                });

            // When teardown has already claimed the environment (TearingDown), chained validation request is NOT submitted
            mockEnvironmentsPersistentSource.ClearReceivedCalls();
            var tearingDownEnv = new EnvironmentApiModel
            {
                EnvironmentId = 70,
                EnvironmentName = "eph-pr-70",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.TearingDown
            };
            sut.UpdateEphemeralEnvironmentLifecycleState(
                tearingDownEnv,
                deferredDto.Details,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { UserName = "alice" });
            mockRequestsPersistentSource.Received(1).SubmitRequest(Arg.Any<Dorc.PersistentData.Model.DeploymentRequest>());
            Assert.AreEqual(EphemeralEnvironmentStates.TearingDown, tearingDownEnv.EphemeralState);
            mockEnvironmentsPersistentSource.DidNotReceive().TryTransitionEphemeralState(
                "eph-pr-70",
                Arg.Any<IReadOnlyCollection<string>>(),
                EphemeralEnvironmentStates.Testing,
                Arg.Any<int?>());

            // When TryTransitionEphemeralState returns false after durable pre-transition submission (e.g. replay/superseded),
            // finalization completes cleanly without setting EphemeralState to Testing.
            mockEnvironmentsPersistentSource.ClearReceivedCalls();
            ephEnv.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState(
                "eph-pr-70",
                Arg.Any<IReadOnlyCollection<string>>(),
                EphemeralEnvironmentStates.Testing,
                Arg.Any<int?>()).Returns(false);
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                deferredDto.Details,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { UserName = "alice" });
            Assert.AreEqual(EphemeralEnvironmentStates.Provisioning, ephEnv.EphemeralState);
            mockEnvironmentsPersistentSource.Received(1).TryTransitionEphemeralState(
                "eph-pr-70",
                Arg.Is<IReadOnlyCollection<string>>(states =>
                    states.Contains(EphemeralEnvironmentStates.Provisioning) &&
                    states.Contains(EphemeralEnvironmentStates.ProvisionFailed)),
                EphemeralEnvironmentStates.Testing,
                Arg.Any<int?>());
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState(
                Arg.Any<string>(),
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<string>(),
                Arg.Any<int?>()).Returns(true);

            // 2) Cover SubmitDeferredValidationRequest when GetMappedProjects returns null, sourceRequest/requestDetail fields fallback, and whitespace DeferredValidationComponents
            mockEnvironmentsPersistentSource.GetMappedProjects(Arg.Any<string>()).Returns((IEnumerable<ProjectApiModel>)null!);
            var minimalDetail = new DeploymentRequestDetail
            {
                BuildDetail = new BuildDetail(),
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "SmokeValidation")
                }
            };
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                minimalDetail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel());

            var sourceFallbackDetail = new DeploymentRequestDetail
            {
                BuildDetail = new BuildDetail(),
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "SmokeValidation")
                }
            };
            ephEnv.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                sourceFallbackDetail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel
                {
                    Project = "FallbackProj",
                    BuildNumber = "FallbackBuild",
                    DropLocation = "FallbackDrop",
                    BuildUri = "FallbackUri",
                    UserName = "FallbackUser"
                });

            var detailDropFallback = new DeploymentRequestDetail
            {
                BuildDetail = new BuildDetail { DropLocation = "file:///from-detail-drop" },
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "SmokeValidation")
                }
            };
            ephEnv.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                detailDropFallback,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { UserName = "alice", BuildUri = "vstfs:///Build/Build/77" });

            var deferredFileUrlDetail = new DeploymentRequestDetail
            {
                BuildDetail = new BuildDetail { DropLocation = "catalog://bundled" },
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "SmokeValidation"),
                    new(TerraformDestroyOperationConstants.DeferredValidationBuildUrlPropertyName, "file:///drops/val")
                }
            };
            ephEnv.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                deferredFileUrlDetail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { UserName = "alice", DropLocation = "dorc-catalog://bundled", BuildUri = "vstfs:///Build/Build/88" });

            var httpArtifactsDropDetail = new DeploymentRequestDetail
            {
                BuildDetail = new BuildDetail { DropLocation = "vstfs:///Build/Build/88" },
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "SmokeValidation"),
                    new(TerraformDestroyOperationConstants.DeferredValidationBuildUrlPropertyName, "https://dev.azure.com/org/proj/_apis/build/Builds/88/artifacts")
                }
            };
            ephEnv.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                httpArtifactsDropDetail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { UserName = "alice" });

            var plainHttpDropDetail = new DeploymentRequestDetail
            {
                BuildDetail = new BuildDetail(),
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "SmokeValidation"),
                    new(TerraformDestroyOperationConstants.DeferredValidationBuildUrlPropertyName, "http://artifacts.internal/drop/88")
                }
            };
            ephEnv.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                plainHttpDropDetail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { UserName = "alice" });

            var whitespaceDeferredDetail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "   ")
                }
            };
            ephEnv.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                whitespaceDeferredDetail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { UserName = "alice" });

            // 3) Cover deferredBuildUrl with file:// and UNC path \\ so dropLocation is populated from deferredBuildUrl
            var fileDeferredDetail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "SmokeValidation"),
                    new(TerraformDestroyOperationConstants.DeferredValidationBuildUrlPropertyName, "file:///drops/val")
                }
            };
            ephEnv.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                fileDeferredDetail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { UserName = "alice" });

            var uncDeferredDetail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "SmokeValidation"),
                    new(TerraformDestroyOperationConstants.DeferredValidationBuildUrlPropertyName, @"\\server\share\val")
                }
            };
            ephEnv.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                uncDeferredDetail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { UserName = "alice" });

            // 4) Cover HasRemainingActiveDestroyRequests during multi-project destroy completion
            var destroyDetail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue)
                }
            };
            var destroyXml = new DeploymentRequestDetailSerializer().Serialize(destroyDetail);
            mockEnvironmentsPersistentSource.ClearReceivedCalls();
            mockRequestsPersistentSource.GetRequestsForEnvironmentWithStatuses(
                "eph-pr-70",
                Arg.Any<IReadOnlyCollection<DeploymentRequestStatus>>(),
                true)
                .Returns(new[]
                {
                    new DeploymentRequestApiModel { Id = 500, EnvironmentName = "eph-pr-70", RequestDetails = destroyXml },
                    new DeploymentRequestApiModel { Id = 501, EnvironmentName = "other-env", RequestDetails = destroyXml },
                    new DeploymentRequestApiModel { Id = 502, EnvironmentName = "eph-pr-70", RequestDetails = "<DeploymentRequestDetail />" },
                    new DeploymentRequestApiModel { Id = 503, EnvironmentName = "eph-pr-70", RequestDetails = destroyXml, Status = DeploymentRequestStatus.Running.ToString() },
                    new DeploymentRequestApiModel { Id = 504, EnvironmentName = "eph-pr-70", RequestDetails = destroyXml, Status = DeploymentRequestStatus.Requesting.ToString() },
                    new DeploymentRequestApiModel { Id = 505, EnvironmentName = "eph-pr-70", RequestDetails = destroyXml, Status = DeploymentRequestStatus.Pending.ToString() },
                    new DeploymentRequestApiModel { Id = 506, EnvironmentName = "eph-pr-70", RequestDetails = destroyXml, Status = DeploymentRequestStatus.Confirmed.ToString() }
                });
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                destroyDetail,
                isDestroyRequest: true,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 500 });
            mockEnvironmentsPersistentSource.DidNotReceive().DeleteEnvironmentInternal(70);

            // When a sibling destroy request fails, remaining queued/active sibling destroy batches are NOT cancelled (Fix #4)
            mockRequestsPersistentSource.ClearReceivedCalls();
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                destroyDetail,
                isDestroyRequest: true,
                DeploymentRequestStatus.Failed,
                sourceRequest: new DeploymentRequestApiModel { Id = 500 });
            mockRequestsPersistentSource.DidNotReceive().UpdateRequestStatus(
                Arg.Any<int>(),
                Arg.Any<DeploymentRequestStatus>(),
                Arg.Any<string>(),
                Arg.Any<DateTimeOffset>());

            // If environment is already TeardownFailed (or became TeardownFailed in DB) when a sibling destroy batch completes, it does not delete or overwrite TeardownFailed
            var teardownFailedEnv = new EnvironmentApiModel
            {
                EnvironmentId = 72,
                EnvironmentName = "eph-pr-72",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.TearingDown
            };
            mockEnvironmentsPersistentSource.GetEnvironment("eph-pr-72").Returns(new EnvironmentApiModel
            {
                EnvironmentId = 72,
                EnvironmentName = "eph-pr-72",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.TeardownFailed
            });
            mockRequestsPersistentSource.GetRequestsForEnvironmentWithStatuses(
                "eph-pr-72",
                Arg.Any<IReadOnlyCollection<DeploymentRequestStatus>>(),
                true)
                .Returns(Array.Empty<DeploymentRequestApiModel>());
            sut.UpdateEphemeralEnvironmentLifecycleState(
                teardownFailedEnv,
                destroyDetail,
                isDestroyRequest: true,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 500 });
            mockEnvironmentsPersistentSource.DidNotReceive().DeleteEnvironmentInternal(72);

            // Cover multi-project DestroyBatchCount, DOrcDestroyBatchCorrelationId, and SiblingDestroyRequestIds coordination (Fix #5 - no adjacent-ID heuristic):
            // a) Batch 1 finishes before Batch 2 exists in DB -> waits (does not delete)
            ephEnv.EphemeralState = EphemeralEnvironmentStates.TearingDown;
            var correlationId = "corr-batch-600";
            var multiBatchFirstDetail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue),
                    new(TerraformDestroyOperationConstants.DestroyBatchCountPropertyName, "2"),
                    new(EphemeralEnvironmentReaper.DestroyBatchCorrelationPropertyName, correlationId)
                }
            };
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                multiBatchFirstDetail,
                isDestroyRequest: true,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 600 });
            mockEnvironmentsPersistentSource.DidNotReceive().DeleteEnvironmentInternal(70);

            // b) Batch 1 finishes when non-adjacent interleaved sibling Batch 2 (id 605, NOT 601) shares DOrcDestroyBatchCorrelationId while Running -> waits
            var correlatedSiblingXml = new DeploymentRequestDetailSerializer().Serialize(new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue),
                    new(TerraformDestroyOperationConstants.DestroyBatchCountPropertyName, "2"),
                    new(EphemeralEnvironmentReaper.DestroyBatchCorrelationPropertyName, correlationId)
                }
            });
            mockRequestsPersistentSource.GetRequestsForEnvironmentWithStatuses(
                "eph-pr-70",
                Arg.Any<IReadOnlyCollection<DeploymentRequestStatus>>(),
                true)
                .Returns(new[]
                {
                    new DeploymentRequestApiModel { Id = 605, EnvironmentName = "eph-pr-70", Status = DeploymentRequestStatus.Running.ToString(), RequestDetails = correlatedSiblingXml }
                });
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                multiBatchFirstDetail,
                isDestroyRequest: true,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 600 });
            mockEnvironmentsPersistentSource.DidNotReceive().DeleteEnvironmentInternal(70);
            mockRequestsPersistentSource.GetRequestsForEnvironmentWithStatuses(
                "eph-pr-70",
                Arg.Any<IReadOnlyCollection<DeploymentRequestStatus>>(),
                true)
                .Returns(Array.Empty<DeploymentRequestApiModel>());

            // c) Batch 2 (non-adjacent id 605) with explicit SiblingDestroyRequestIds ("600,invalid,605,0") when all siblings are Completed -> finalizes
            var multiBatchSecondDetail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue),
                    new(TerraformDestroyOperationConstants.DestroyBatchCountPropertyName, "2"),
                    new(TerraformDestroyOperationConstants.SiblingDestroyRequestIdsPropertyName, "600,invalid,605,0"),
                    new(EphemeralEnvironmentReaper.DestroyBatchCorrelationPropertyName, correlationId)
                }
            };
            mockRequestsPersistentSource.GetRequestStatus(600).Returns(new RequestStatusDto { Id = 600, Status = DeploymentRequestStatus.Completed.ToString() });
            mockEnvironmentsPersistentSource.GetEnvironment("eph-pr-70").Returns(new EnvironmentApiModel
            {
                EnvironmentId = 70,
                EnvironmentName = "eph-pr-70",
                IsEphemeral = true,
                EphemeralState = "   "
            });
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                multiBatchSecondDetail,
                isDestroyRequest: true,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 605 });
            mockEnvironmentsPersistentSource.Received(1).DeleteEnvironmentInternal(70);
            mockEnvironmentsPersistentSource.ClearReceivedCalls();

            // d) DestroyBatchCount = "1" or invalid -> treated as single-batch
            var singleBatchCountDetail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue),
                    new(TerraformDestroyOperationConstants.DestroyBatchCountPropertyName, "1")
                }
            };
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                singleBatchCountDetail,
                isDestroyRequest: true,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 605 });
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                null,
                isDestroyRequest: true,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 605 });
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                new DeploymentRequestDetail { Properties = null! },
                isDestroyRequest: true,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 605 });
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                new DeploymentRequestDetail { Properties = null! },
                isDestroyRequest: true,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 0 });
            mockEnvironmentsPersistentSource.ClearReceivedCalls();

            // And when GetRequestsWithStatus returns null or empty environment name, DeleteEnvironmentInternal proceeds
            ephEnv.EphemeralState = EphemeralEnvironmentStates.TearingDown;
            mockEnvironmentsPersistentSource.GetEnvironment("eph-pr-70").Returns((EnvironmentApiModel)null!);
            mockRequestsPersistentSource.GetRequestsWithStatus(
                DeploymentRequestStatus.Pending,
                DeploymentRequestStatus.Running,
                DeploymentRequestStatus.Requesting,
                DeploymentRequestStatus.WaitingConfirmation,
                false)
                .Returns((IEnumerable<DeploymentRequestApiModel>)null!);
            mockRequestsPersistentSource.GetRequestsWithStatus(
                DeploymentRequestStatus.Confirmed,
                DeploymentRequestStatus.Paused,
                DeploymentRequestStatus.Restarting,
                false)
                .Returns((IEnumerable<DeploymentRequestApiModel>)null!);
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                destroyDetail,
                isDestroyRequest: true,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 500 });
            mockEnvironmentsPersistentSource.Received(1).DeleteEnvironmentInternal(70);

            sut.UpdateEphemeralEnvironmentLifecycleState(
                new EnvironmentApiModel { EnvironmentId = 71, EnvironmentName = "", IsEphemeral = true },
                destroyDetail,
                isDestroyRequest: true,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 500 });
            sut.UpdateEphemeralEnvironmentLifecycleState(
                new EnvironmentApiModel { EnvironmentId = 71, EnvironmentName = "", IsEphemeral = true },
                destroyDetail,
                isDestroyRequest: true,
                DeploymentRequestStatus.Failed,
                sourceRequest: new DeploymentRequestApiModel { Id = 500 });
        }

        [TestMethod]
        public void OrderComponentsForExecution_And_IsDestroyRequest_HandleAllBranches()
        {
            var c1 = new ComponentApiModel { ComponentId = 1, ComponentName = "Infra-Postgres" };
            var c2 = new ComponentApiModel { ComponentId = 2, ComponentName = "Infra-Kafka" };
            var list = new List<ComponentApiModel> { c1, c2 };

            CollectionAssert.AreEqual(new[] { c1, c2 }, PendingRequestProcessor.OrderComponentsForExecution(list, false).ToList());
            CollectionAssert.AreEqual(new[] { c2, c1 }, PendingRequestProcessor.OrderComponentsForExecution(list, true).ToList());
            CollectionAssert.AreEqual(new[] { c1 }, PendingRequestProcessor.OrderComponentsForExecution(new List<ComponentApiModel> { c1 }, true).ToList());

            var cNoName = new ComponentApiModel { ComponentId = 3, ComponentName = "" };
            var cUnlisted = new ComponentApiModel { ComponentId = 4, ComponentName = "Infra-Unlisted" };
            var detailWithOrder = new DeploymentRequestDetail
            {
                Components = new List<string> { "Infra-Kafka", "", "Infra-Kafka", "Infra-Postgres" }
            };
            // Non-destroy request without explicit ephemeral order preserves submittedComponents order
            CollectionAssert.AreEqual(
                new[] { c1, c2 },
                PendingRequestProcessor.OrderComponentsForExecution(list, false, detailWithOrder).ToList());
            CollectionAssert.AreEqual(
                new[] { c1, c2 },
                PendingRequestProcessor.OrderComponentsForExecution(list, false, new DeploymentRequestDetail
                {
                    Components = new List<string> { "Infra-Kafka", "Infra-Postgres" },
                    Properties = new List<PropertyPair> { new("OtherProp", "val") }
                }).ToList());
            // Non-destroy request with EphemeralTargetState or DeferredValidationComponents honors requestDetail.Components order
            CollectionAssert.AreEqual(
                new[] { c2, c1 },
                PendingRequestProcessor.OrderComponentsForExecution(list, false, new DeploymentRequestDetail
                {
                    Components = new List<string> { "Infra-Kafka", "Infra-Postgres" },
                    Properties = new List<PropertyPair>
                    {
                        new(TerraformDestroyOperationConstants.EphemeralTargetStatePropertyName, EphemeralEnvironmentStates.Ready)
                    }
                }).ToList());
            CollectionAssert.AreEqual(
                new[] { c2, c1 },
                PendingRequestProcessor.OrderComponentsForExecution(list, false, new DeploymentRequestDetail
                {
                    Components = new List<string> { "Infra-Kafka", "Infra-Postgres" },
                    Properties = new List<PropertyPair>
                    {
                        new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "2")
                    }
                }).ToList());
            CollectionAssert.AreEqual(
                new[] { cUnlisted, cNoName, c1, c2 },
                PendingRequestProcessor.OrderComponentsForExecution(new List<ComponentApiModel> { c1, c2, cNoName, cUnlisted }, true, detailWithOrder).ToList());

            var detailPreReversed = new DeploymentRequestDetail
            {
                Components = new List<string> { "Infra-Kafka", "Infra-Postgres" },
                Properties = new List<PropertyPair>
                {
                    new("OtherProp", "val"),
                    new(TerraformDestroyOperationConstants.DestroyOrderPreReversedPropertyName, "false"),
                    new(TerraformDestroyOperationConstants.DestroyOrderPreReversedPropertyName, "true")
                }
            };
            CollectionAssert.AreEqual(
                new[] { c2, c1 },
                PendingRequestProcessor.OrderComponentsForExecution(list, true, detailPreReversed).ToList());

            var cNullId = new ComponentApiModel { ComponentId = null, ComponentName = "Infra-Postgres" };
            CollectionAssert.AreEqual(
                new[] { c2, c1, cNullId },
                PendingRequestProcessor.OrderComponentsForExecution(
                    new List<ComponentApiModel> { c1, c2, cNullId },
                    true,
                    new DeploymentRequestDetail
                    {
                        Components = null!,
                        Properties = new List<PropertyPair>
                        {
                            new(TerraformDestroyOperationConstants.DestroyOrderPreReversedPropertyName, "true"),
                            new(TerraformDestroyOperationConstants.DestroyComponentIdsPropertyName, "2,1")
                        }
                    }).ToList());

            Assert.IsFalse(PendingRequestProcessor.IsDestroyRequest(null));
            Assert.IsFalse(PendingRequestProcessor.IsDestroyRequest(new DeploymentRequestDetail { Properties = null! }));
            Assert.IsFalse(PendingRequestProcessor.IsDestroyRequest(new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new("", "Destroy"),
                    new("TerraformOperation", ""),
                    new("TerraformOperation", "Plan"),
                    new("IsDestroy", "false")
                }
            }));
            Assert.IsTrue(PendingRequestProcessor.IsDestroyRequest(new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair> { new("TerraformOperation", "Destroy") }
            }));
            Assert.IsTrue(PendingRequestProcessor.IsDestroyRequest(new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair> { new("IsDestroy", "true") }
            }));
            Assert.IsFalse(PendingRequestProcessor.IsDestroyRequest(
                null,
                new EnvironmentApiModel { IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.TearingDown }));
        }

        [DataTestMethod]
        [DataRow(false, EphemeralEnvironmentStates.Ready)]
        [DataRow(true, EphemeralEnvironmentStates.Testing)]
        public async Task Execute_EphemeralProvisioningSuccess_TransitionsStateToReadyOrTesting(bool validationTriggered, string expectedState)
        {
            mockEnvironmentsPersistentSource.GetEnvironment(Arg.Any<string>())
                .Returns(new EnvironmentApiModel
                {
                    EnvironmentId = 50,
                    EnvironmentName = "eph-pr-50",
                    IsEphemeral = true,
                    EphemeralState = EphemeralEnvironmentStates.Provisioning
                });

            var comp = new ComponentApiModel { ComponentId = 1, ComponentName = "Infra-Postgres", IsEnabled = true };
            SetupOrderedComponents(new List<ComponentApiModel> { comp });
            mockComponentProcessor.DeployComponentAsync(
                comp, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns(true);

            var dto = CreateRequest(new List<ComponentApiModel> { comp });
            dto.Details.Properties = validationTriggered
                ? new List<PropertyPair> { new("RunValidationRequest", "true") }
                : new List<PropertyPair> { new(TerraformDestroyOperationConstants.EphemeralTargetStatePropertyName, EphemeralEnvironmentStates.Ready) };

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            mockEnvironmentsPersistentSource.Received(1).TryTransitionEphemeralState(
                "eph-pr-50",
                Arg.Any<IReadOnlyCollection<string>>(),
                expectedState);
        }

        [TestMethod]
        public async Task Execute_EphemeralTeardownFailure_TransitionsToTeardownFailedWithoutDeletingEnvironment()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 51,
                EnvironmentName = "eph-pr-51",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.TearingDown
            };
            mockEnvironmentsPersistentSource.GetEnvironment(Arg.Any<string>()).Returns(env);

            // Even with StopOnFailure = false, destroy request MUST stop on first component failure (reverse order: kafka -> psComp -> postgres)
            var kafka = new ComponentApiModel { ComponentId = 1, ComponentName = "Infra-Kafka", IsEnabled = true, StopOnFailure = false, ComponentType = ComponentType.Terraform };
            var postgres = new ComponentApiModel { ComponentId = 2, ComponentName = "Infra-Postgres", IsEnabled = true, StopOnFailure = false, ComponentType = ComponentType.Terraform };
            var psComp = new ComponentApiModel { ComponentId = 3, ComponentName = "Ps-Hook", IsEnabled = true, StopOnFailure = false, ComponentType = ComponentType.PowerShell };
            SetupOrderedComponents(new List<ComponentApiModel> { postgres, psComp, kafka });

            // Infra-Kafka fails during destroy
            mockComponentProcessor.DeployComponentAsync(
                kafka, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns(false);

            var dto = CreateRequest(new List<ComponentApiModel> { postgres, psComp, kafka });
            dto.Details.Properties = new List<PropertyPair>
            {
                new("TerraformOperation", "Destroy"),
                new("TeardownPolicy", "DeleteEnvironment")
            };

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            // Infra-Postgres and Ps-Hook were never deployed because Kafka failed first during reverse-order destroy
            await mockComponentProcessor.DidNotReceive().DeployComponentAsync(
                postgres, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>());
            await mockComponentProcessor.DidNotReceive().DeployComponentAsync(
                psComp, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>());
            mockEnvironmentsPersistentSource.Received(1).UpdateEphemeralState(51, EphemeralEnvironmentStates.TeardownFailed);
            mockEnvironmentsPersistentSource.DidNotReceiveWithAnyArgs().DeleteEnvironment(default!, default!);

            // Re-running Execute when env is already TeardownFailed does not reset state to TearingDown at request start
            env.EphemeralState = EphemeralEnvironmentStates.TeardownFailed;
            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);
            mockEnvironmentsPersistentSource.DidNotReceive().UpdateEphemeralState(51, EphemeralEnvironmentStates.TearingDown);
        }

        [DataTestMethod]
        [DataRow("KeepRecord", false)]
        [DataRow("DeleteEnvironment", true)]
        public async Task Execute_EphemeralTeardownSuccess_TransitionsToTornDownAndAppliesTeardownPolicy(string policy, bool shouldDelete)
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 52,
                EnvironmentName = "eph-pr-52",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Ready
            };
            mockEnvironmentsPersistentSource.GetEnvironment(Arg.Any<string>()).Returns(env);
            mockEnvironmentsPersistentSource.DeleteEnvironmentInternal(52).Returns(true);

            var comp = new ComponentApiModel { ComponentId = 1, ComponentName = "Infra-Postgres", IsEnabled = true, ComponentType = ComponentType.Terraform };
            SetupOrderedComponents(new List<ComponentApiModel> { comp });
            mockComponentProcessor.DeployComponentAsync(
                comp, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns(true);

            var dto = CreateRequest(new List<ComponentApiModel> { comp });
            dto.Details.Properties = new List<PropertyPair>
            {
                new("TerraformOperation", "Destroy"),
                new("TeardownPolicy", policy)
            };

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            if (shouldDelete)
            {
                mockEnvironmentsPersistentSource.Received(1).DeleteEnvironmentInternal(52);
            }
            else
            {
                mockEnvironmentsPersistentSource.DidNotReceive().DeleteEnvironmentInternal(Arg.Any<int>());
                mockEnvironmentsPersistentSource.Received(1).UpdateEphemeralState(52, EphemeralEnvironmentStates.TornDown);
            }
        }

        [TestMethod]
        public async Task UpdateEphemeralEnvironmentLifecycleState_HandlesEdgeCases()
        {
            sut.UpdateEphemeralEnvironmentLifecycleState(null, null, false, DeploymentRequestStatus.Completed);
            sut.UpdateEphemeralEnvironmentLifecycleState(
                new EnvironmentApiModel { EnvironmentId = 1, IsEphemeral = false }, null, false, DeploymentRequestStatus.Completed);

            var env = new EnvironmentApiModel
            {
                EnvironmentId = 60,
                EnvironmentName = "eph-60",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Provisioning
            };
            // WaitingConfirmation does not transition state yet (for both provision and destroy)
            sut.UpdateEphemeralEnvironmentLifecycleState(env, null, false, DeploymentRequestStatus.WaitingConfirmation);
            sut.UpdateEphemeralEnvironmentLifecycleState(env, null, true, DeploymentRequestStatus.WaitingConfirmation);
            // Non-lifecycle request with non-empty Properties does not transition ephemeral lifecycle state
            Assert.AreEqual(
                DeploymentRequestStatus.Completed,
                sut.UpdateEphemeralEnvironmentLifecycleState(
                    env,
                    new DeploymentRequestDetail
                    {
                        Properties = new List<PropertyPair> { new("OrdinaryProperty", "val") }
                    },
                    false,
                    DeploymentRequestStatus.Completed));
            mockEnvironmentsPersistentSource.DidNotReceive().UpdateEphemeralState(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<DateTime?>());

            // Destroy + Errored, Cancelled, or Abandoned transitions to TeardownFailed
            sut.UpdateEphemeralEnvironmentLifecycleState(env, null, true, DeploymentRequestStatus.Errored);
            sut.UpdateEphemeralEnvironmentLifecycleState(env, null, true, DeploymentRequestStatus.Cancelled);
            sut.UpdateEphemeralEnvironmentLifecycleState(env, null, true, DeploymentRequestStatus.Abandoned);
            mockEnvironmentsPersistentSource.Received(3).UpdateEphemeralState(60, EphemeralEnvironmentStates.TeardownFailed);

            // Provisioning failure transitions to ProvisionFailed; Testing failure transitions to ValidationFailed; Ready failure does not transition
            var lifecycleReadyDetail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.EphemeralTargetStatePropertyName, EphemeralEnvironmentStates.Ready)
                }
            };
            env.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            Assert.AreEqual(DeploymentRequestStatus.Failed, sut.UpdateEphemeralEnvironmentLifecycleState(env, lifecycleReadyDetail, false, DeploymentRequestStatus.Failed));
            Assert.AreEqual(EphemeralEnvironmentStates.ProvisionFailed, env.EphemeralState);

            env.EphemeralState = EphemeralEnvironmentStates.Testing;
            Assert.AreEqual(DeploymentRequestStatus.Cancelled, sut.UpdateEphemeralEnvironmentLifecycleState(env, lifecycleReadyDetail, false, DeploymentRequestStatus.Cancelled));
            Assert.AreEqual(EphemeralEnvironmentStates.ValidationFailed, env.EphemeralState);

            env.EphemeralState = EphemeralEnvironmentStates.Ready;
            Assert.AreEqual(DeploymentRequestStatus.Errored, sut.UpdateEphemeralEnvironmentLifecycleState(env, lifecycleReadyDetail, false, DeploymentRequestStatus.Errored));
            Assert.AreEqual(EphemeralEnvironmentStates.Ready, env.EphemeralState);

            env.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState("eph-60", Arg.Any<IReadOnlyCollection<string>>(), EphemeralEnvironmentStates.ProvisionFailed)
                .Returns(false);
            Assert.AreEqual(DeploymentRequestStatus.Abandoned, sut.UpdateEphemeralEnvironmentLifecycleState(env, lifecycleReadyDetail, false, DeploymentRequestStatus.Abandoned));
            Assert.AreEqual(EphemeralEnvironmentStates.Provisioning, env.EphemeralState);

            env.EphemeralState = EphemeralEnvironmentStates.Testing;
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState("eph-60", Arg.Any<IReadOnlyCollection<string>>(), EphemeralEnvironmentStates.ValidationFailed)
                .Returns(false);
            Assert.AreEqual(DeploymentRequestStatus.Abandoned, sut.UpdateEphemeralEnvironmentLifecycleState(env, lifecycleReadyDetail, false, DeploymentRequestStatus.Abandoned));
            Assert.AreEqual(EphemeralEnvironmentStates.Testing, env.EphemeralState);
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<string>())
                .Returns(true);

            // Provisioning completed transitions to Ready
            env.EphemeralState = "";
            sut.UpdateEphemeralEnvironmentLifecycleState(env, lifecycleReadyDetail, false, DeploymentRequestStatus.Completed);
            Assert.AreEqual(EphemeralEnvironmentStates.Ready, env.EphemeralState);

            // Already Ready does not transition again when target is Ready
            sut.UpdateEphemeralEnvironmentLifecycleState(env, lifecycleReadyDetail, false, DeploymentRequestStatus.Completed);

            // Ready -> Testing transition when validation request completes (and false branch when TryTransitionEphemeralState returns false)
            var testingDetail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair> { new("EphemeralTargetState", EphemeralEnvironmentStates.Testing) }
            };
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState("eph-60", Arg.Any<IReadOnlyCollection<string>>(), EphemeralEnvironmentStates.Testing)
                .Returns(false);
            sut.UpdateEphemeralEnvironmentLifecycleState(env, testingDetail, false, DeploymentRequestStatus.Completed);
            Assert.AreEqual(EphemeralEnvironmentStates.Ready, env.EphemeralState);
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState("eph-60", Arg.Any<IReadOnlyCollection<string>>(), EphemeralEnvironmentStates.Testing)
                .Returns(true);
            sut.UpdateEphemeralEnvironmentLifecycleState(env, testingDetail, false, DeploymentRequestStatus.Completed);
            Assert.AreEqual(EphemeralEnvironmentStates.Testing, env.EphemeralState);

            // Testing -> Ready transition when subsequent request completes (and false branch when TryTransitionEphemeralState returns false, e.g. TornDown/TearingDown)
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState("eph-60", Arg.Any<IReadOnlyCollection<string>>(), EphemeralEnvironmentStates.Ready)
                .Returns(false);
            sut.UpdateEphemeralEnvironmentLifecycleState(env, lifecycleReadyDetail, false, DeploymentRequestStatus.Completed);
            Assert.AreEqual(EphemeralEnvironmentStates.Testing, env.EphemeralState);
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState("eph-60", Arg.Any<IReadOnlyCollection<string>>(), EphemeralEnvironmentStates.Ready)
                .Returns(true);
            sut.UpdateEphemeralEnvironmentLifecycleState(env, lifecycleReadyDetail, false, DeploymentRequestStatus.Completed);
            Assert.AreEqual(EphemeralEnvironmentStates.Ready, env.EphemeralState);

            env.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            sut.UpdateEphemeralEnvironmentLifecycleState(
                env,
                new DeploymentRequestDetail { Properties = null! },
                false,
                DeploymentRequestStatus.Completed);

            env.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            sut.UpdateEphemeralEnvironmentLifecycleState(
                env,
                new DeploymentRequestDetail
                {
                    Properties = new List<PropertyPair>
                    {
                        new("RunValidationRequest", "false"),
                        new("EphemeralTargetState", EphemeralEnvironmentStates.Ready)
                    }
                },
                false,
                DeploymentRequestStatus.Completed);

            // Destroy completed with DeleteEnvironmentOnTeardown = false or TeardownPolicy = KeepRecord does not delete environment
            sut.UpdateEphemeralEnvironmentLifecycleState(
                env,
                new DeploymentRequestDetail { Properties = new List<PropertyPair> { new("DeleteEnvironmentOnTeardown", "false") } },
                true,
                DeploymentRequestStatus.Completed);
            mockEnvironmentsPersistentSource.DidNotReceive().DeleteEnvironmentInternal(Arg.Any<int>());

            // Destroy completed with null requestDetail / null Properties / DeleteEnvironmentOnTeardown = true defaults to DeleteEnvironmentInternal
            // First: DeleteEnvironmentInternal returns false -> transitions to TeardownFailed and returns DeploymentRequestStatus.Failed (so Execute marks request Failed)
            mockEnvironmentsPersistentSource.DeleteEnvironmentInternal(60).Returns(false);
            Assert.AreEqual(DeploymentRequestStatus.Failed, sut.UpdateEphemeralEnvironmentLifecycleState(env, null, true, DeploymentRequestStatus.Completed));
            mockEnvironmentsPersistentSource.Received(1).DeleteEnvironmentInternal(60);
            Assert.AreEqual(EphemeralEnvironmentStates.TeardownFailed, env.EphemeralState);

            // Also verify Execute marks request as Failed when UpdateEphemeralEnvironmentLifecycleState returns Failed during Destroy
            env.EphemeralState = EphemeralEnvironmentStates.TearingDown;
            var delFailComp = new ComponentApiModel { ComponentId = 1, ComponentName = "Infra-Postgres", IsEnabled = true, ComponentType = ComponentType.Terraform };
            SetupOrderedComponents(new List<ComponentApiModel> { delFailComp });
            mockComponentProcessor.DeployComponentAsync(
                delFailComp, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns(true);
            mockEnvironmentsPersistentSource.GetEnvironment("TestEnv").Returns(env);
            var delFailDto = CreateRequest(new List<ComponentApiModel> { delFailComp });
            delFailDto.Details.Properties = new List<PropertyPair> { new("TerraformOperation", "Destroy") };
            // Also inject reserved lifecycle properties into LoadAllPropertiesIntoCache to verify GetCommonProperties strips them before merging request properties
            mockPropertyValuesPersistentSource.LoadAllPropertiesIntoCache().Returns(new Dictionary<string, PropertyValueDto>
            {
                [TerraformDestroyOperationConstants.IsDestroyPropertyName] = new() { Value = "false" },
                [TerraformDestroyOperationConstants.PropertyName] = new() { Value = "Plan" },
                ["DOrcIsEphemeral"] = new() { Value = "false" }
            });
            mockPropertyValuesPersistentSource.IsCachedPropertySecure(Arg.Any<string>()).Returns(true);
            await sut.ExecuteAsync(delFailDto, CancellationToken.None, mockLoggerFactory);
            mockRequestsPersistentSource.Received().SetRequestCompletionStatus(
                100,
                DeploymentRequestStatus.Failed,
                Arg.Any<DateTimeOffset>());

            // Second: DeleteEnvironmentInternal returns true
            mockEnvironmentsPersistentSource.DeleteEnvironmentInternal(60).Returns(true);
            Assert.AreEqual(DeploymentRequestStatus.Completed, sut.UpdateEphemeralEnvironmentLifecycleState(env, new DeploymentRequestDetail { Properties = null! }, true, DeploymentRequestStatus.Completed));
            var deleteDetail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair> { new("DeleteEnvironmentOnTeardown", "true") }
            };
            Assert.AreEqual(DeploymentRequestStatus.Completed, sut.UpdateEphemeralEnvironmentLifecycleState(env, deleteDetail, true, DeploymentRequestStatus.Completed));
            mockEnvironmentsPersistentSource.Received(4).DeleteEnvironmentInternal(60);

            // Third: DeleteEnvironmentInternal throws -> transitions to TeardownFailed and returns DeploymentRequestStatus.Failed
            mockEnvironmentsPersistentSource
                .When(x => x.DeleteEnvironmentInternal(61))
                .Do(_ => throw new InvalidOperationException("DB delete failed"));
            var envThrow = new EnvironmentApiModel { EnvironmentId = 61, EnvironmentName = "eph-61", IsEphemeral = true };
            Assert.AreEqual(DeploymentRequestStatus.Failed, sut.UpdateEphemeralEnvironmentLifecycleState(envThrow, null, true, DeploymentRequestStatus.Completed));
            mockEnvironmentsPersistentSource.Received(1).UpdateEphemeralState(61, EphemeralEnvironmentStates.TeardownFailed);

            // Outer catch TeardownFailed transition when Execute throws during a TearingDown/Destroy request
            var tearingDownEnv = new EnvironmentApiModel
            {
                EnvironmentId = 62,
                EnvironmentName = "eph-62",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.TearingDown
            };
            mockEnvironmentsPersistentSource.GetEnvironment("eph-62").Returns(tearingDownEnv);
            mockRequestsPersistentSource
                .When(x => x.GetSubmittedComponents(Arg.Any<int>()))
                .Do(ci =>
                {
                    if (ci.Arg<int>() == 999)
                    {
                        throw new InvalidOperationException("Simulated outer failure");
                    }
                });

            var crashDto = new RequestToProcessDto(
                new DeploymentRequestApiModel { Id = 999, EnvironmentName = "eph-62", Status = DeploymentRequestStatus.Pending.ToString() },
                new DeploymentRequestDetail { EnvironmentName = "eph-62", Components = new List<string> { "Comp1" } });
            await sut.ExecuteAsync(crashDto, CancellationToken.None, mockLoggerFactory);
            mockEnvironmentsPersistentSource.Received(1).UpdateEphemeralState(62, EphemeralEnvironmentStates.TeardownFailed);

            // Also cover when targetEnv.EnvironmentId <= 0 in TryMarkEphemeralTeardownFailedOnException
            sut.TryMarkEphemeralTeardownFailedOnException(
                new EnvironmentApiModel { EnvironmentId = 0, EnvironmentName = "eph-0", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.TearingDown },
                true,
                "eph-0");
            mockEnvironmentsPersistentSource.Received(1).UpdateEphemeralState("eph-0", EphemeralEnvironmentStates.TeardownFailed);

            // Also cover UpdateEphemeralEnvironmentLifecycleState when expectedEnvironmentId is present (mismatch, EnvironmentId <= 0, and match)
            sut.UpdateEphemeralEnvironmentLifecycleState(
                new EnvironmentApiModel { EnvironmentId = 64, EnvironmentName = "eph-ready", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Provisioning },
                new DeploymentRequestDetail
                {
                    Properties = new List<PropertyPair>
                    {
                        new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "999"),
                        new(TerraformDestroyOperationConstants.EphemeralTargetStatePropertyName, EphemeralEnvironmentStates.Ready)
                    }
                },
                false,
                DeploymentRequestStatus.Completed);
            sut.UpdateEphemeralEnvironmentLifecycleState(
                new EnvironmentApiModel { EnvironmentId = 0, EnvironmentName = "eph-ready", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Provisioning },
                new DeploymentRequestDetail
                {
                    Properties = new List<PropertyPair>
                    {
                        new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "64")
                    }
                },
                false,
                DeploymentRequestStatus.Completed);
            sut.UpdateEphemeralEnvironmentLifecycleState(
                new EnvironmentApiModel { EnvironmentId = 64, EnvironmentName = "eph-ready", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Provisioning },
                new DeploymentRequestDetail
                {
                    Properties = new List<PropertyPair>
                    {
                        new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "64")
                    }
                },
                false,
                DeploymentRequestStatus.Completed);

            // Also cover when isDestroyRequest is true (with EphemeralState = Ready) and UpdateEphemeralState throws inside TryMarkEphemeralTeardownFailedOnException
            tearingDownEnv.EphemeralState = EphemeralEnvironmentStates.Ready;
            crashDto.Details.Properties = new List<PropertyPair>
            {
                new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue)
            };
            mockEnvironmentsPersistentSource
                .When(x => x.UpdateEphemeralState(62, EphemeralEnvironmentStates.TeardownFailed))
                .Do(_ => throw new InvalidOperationException("Secondary failure"));
            await sut.ExecuteAsync(crashDto, CancellationToken.None, mockLoggerFactory);

            // Also cover TryMarkEphemeralTeardownFailedOnException when environment is not ephemeral, or is null and fallbackEnvironmentName is looked up or blank
            tearingDownEnv.IsEphemeral = false;
            await sut.ExecuteAsync(crashDto, CancellationToken.None, mockLoggerFactory);

            var crashBeforeEnvLoadDto = new RequestToProcessDto(
                new DeploymentRequestApiModel { Id = 998, EnvironmentName = "eph-62", Status = DeploymentRequestStatus.Pending.ToString() },
                null!);
            await sut.ExecuteAsync(crashBeforeEnvLoadDto, CancellationToken.None, mockLoggerFactory);

            var crashBlankEnvDto = new RequestToProcessDto(
                new DeploymentRequestApiModel { Id = 997, EnvironmentName = " ", Status = DeploymentRequestStatus.Pending.ToString() },
                null!);
            await sut.ExecuteAsync(crashBlankEnvDto, CancellationToken.None, mockLoggerFactory);

            // Direct edge cases on TryMarkEphemeralTeardownFailedOnException
            sut.TryMarkEphemeralTeardownFailedOnException(
                new EnvironmentApiModel { EnvironmentId = 64, EnvironmentName = "eph-ready", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Ready },
                false,
                "eph-ready",
                new DeploymentRequestDetail
                {
                    Properties = new List<PropertyPair>
                    {
                        new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "999")
                    }
                });
            sut.TryMarkEphemeralTeardownFailedOnException(
                new EnvironmentApiModel { EnvironmentId = 0, EnvironmentName = "eph-ready", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Ready },
                false,
                "eph-ready",
                new DeploymentRequestDetail
                {
                    Properties = new List<PropertyPair>
                    {
                        new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "64")
                    }
                });
            sut.TryMarkEphemeralTeardownFailedOnException(
                new EnvironmentApiModel { EnvironmentId = 64, EnvironmentName = "eph-ready", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Ready },
                false,
                "eph-ready",
                new DeploymentRequestDetail
                {
                    Properties = new List<PropertyPair>
                    {
                        new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "64")
                    }
                });
            sut.TryMarkEphemeralTeardownFailedOnException(
                new EnvironmentApiModel { EnvironmentId = 64, EnvironmentName = "eph-ready", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Ready },
                false,
                "eph-ready",
                lifecycleReadyDetail);
            sut.TryMarkEphemeralTeardownFailedOnException(
                new EnvironmentApiModel { EnvironmentId = 64, EnvironmentName = "eph-prov", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Provisioning },
                false,
                "eph-prov",
                null);
            sut.TryMarkEphemeralTeardownFailedOnException(
                new EnvironmentApiModel { EnvironmentId = 64, EnvironmentName = "eph-prov", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Provisioning },
                false,
                "eph-prov",
                lifecycleReadyDetail);
            sut.TryMarkEphemeralTeardownFailedOnException(
                new EnvironmentApiModel { EnvironmentId = 64, EnvironmentName = "eph-test", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Testing },
                false,
                "eph-test",
                null);
            sut.TryMarkEphemeralTeardownFailedOnException(
                new EnvironmentApiModel { EnvironmentId = 64, EnvironmentName = "eph-test", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Testing },
                false,
                "eph-test",
                lifecycleReadyDetail);

            // Also cover when DeployComponent returns false with deploymentResult.Status == Cancelled, pre-existing Failed result during destroy, and exception during destroy
            env.EphemeralState = EphemeralEnvironmentStates.Ready;
            var cancelResultComp = new ComponentApiModel { ComponentId = 502, ComponentName = "CancelComp", IsEnabled = true, StopOnFailure = false, ComponentType = ComponentType.Terraform };
            SetupOrderedComponents(new List<ComponentApiModel> { cancelResultComp });
            mockRequestsPersistentSource.GetDeploymentResultsForRequest(100).Returns(new List<DeploymentResultApiModel>
            {
                new() { Id = 502, ComponentId = 502, RequestId = 100, Status = DeploymentResultStatus.Pending.ToString() }
            });
            mockComponentProcessor.DeployComponentAsync(
                cancelResultComp,
                Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                {
                    ci.Arg<DeploymentResultApiModel>().Status = DeploymentResultStatus.Cancelled.ToString();
                    return false;
                });
            await sut.ExecuteAsync(CreateRequest(new List<ComponentApiModel> { cancelResultComp }), CancellationToken.None, mockLoggerFactory);

            // Cover pre-existing Failed result on non-destroy (StopOnFailure = true and false) and destroy (line 359)
            env.EphemeralState = EphemeralEnvironmentStates.Ready;
            var preFailStopComp = new ComponentApiModel { ComponentId = 503, ComponentName = "PreFailStop", IsEnabled = true, StopOnFailure = true, ComponentType = ComponentType.Terraform };
            var preFailContComp = new ComponentApiModel { ComponentId = 504, ComponentName = "PreFailCont", IsEnabled = true, StopOnFailure = false, ComponentType = ComponentType.Terraform };
            SetupOrderedComponents(new List<ComponentApiModel> { preFailContComp, preFailStopComp });
            mockRequestsPersistentSource.GetDeploymentResultsForRequest(100).Returns(new List<DeploymentResultApiModel>
            {
                new() { Id = 504, ComponentId = 504, RequestId = 100, Status = DeploymentResultStatus.Failed.ToString() },
                new() { Id = 503, ComponentId = 503, RequestId = 100, Status = DeploymentResultStatus.Failed.ToString() }
            });
            await sut.ExecuteAsync(CreateRequest(new List<ComponentApiModel> { preFailContComp, preFailStopComp }), CancellationToken.None, mockLoggerFactory);

            var destroyPreFailDto = CreateRequest(new List<ComponentApiModel> { preFailContComp });
            destroyPreFailDto.Details.Properties = new List<PropertyPair> { new("TerraformOperation", "Destroy") };
            await sut.ExecuteAsync(destroyPreFailDto, CancellationToken.None, mockLoggerFactory);

            // Cover exception thrown by DeployComponent on non-destroy (StopOnFailure = false and true) and destroy (line 420)
            env.EphemeralState = EphemeralEnvironmentStates.Ready;
            mockRequestsPersistentSource.GetDeploymentResultsForRequest(100).Returns(_ => new List<DeploymentResultApiModel>
            {
                new() { Id = 504, ComponentId = 504, RequestId = 100, Status = DeploymentResultStatus.Pending.ToString() },
                new() { Id = 503, ComponentId = 503, RequestId = 100, Status = DeploymentResultStatus.Pending.ToString() }
            });
            mockComponentProcessor.DeployComponentAsync(
                Arg.Is<ComponentApiModel>(c => c.ComponentId == 504 || c.ComponentId == 503),
                Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns<Task<bool>>(_ => throw new InvalidOperationException("Component exploded"));
            await sut.ExecuteAsync(CreateRequest(new List<ComponentApiModel> { preFailContComp, preFailStopComp }), CancellationToken.None, mockLoggerFactory);

            var destroyThrowDto = CreateRequest(new List<ComponentApiModel> { preFailContComp });
            destroyThrowDto.Details.Properties = new List<PropertyPair> { new("TerraformOperation", "Destroy") };
            await sut.ExecuteAsync(destroyThrowDto, CancellationToken.None, mockLoggerFactory);

            // Also cover when all submitted components are disabled (orderedEnabledNonSkippedComponents is empty) and when EphemeralEnvironmentId mismatches/matches
            var disabledCompEnv = new EnvironmentApiModel
            {
                EnvironmentId = 65,
                EnvironmentName = "eph-disabled-comp",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Provisioning
            };
            mockEnvironmentsPersistentSource.GetEnvironment(Arg.Any<string>()).Returns(disabledCompEnv);
            var disabledComp = new ComponentApiModel { ComponentId = 501, ComponentName = "DisabledComp", IsEnabled = false };
            SetupOrderedComponents(new List<ComponentApiModel> { disabledComp });
            var mismatchIdDto = CreateRequest(new List<ComponentApiModel> { disabledComp });
            mismatchIdDto.Details.Properties = new List<PropertyPair>
            {
                new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "9999")
            };
            await sut.ExecuteAsync(mismatchIdDto, CancellationToken.None, mockLoggerFactory);
            Assert.AreEqual(DeploymentRequestStatus.Cancelled.ToString(), mismatchIdDto.Request.Status);

            var zeroEnvIdDto = CreateRequest(new List<ComponentApiModel> { disabledComp });
            zeroEnvIdDto.Details.Properties = new List<PropertyPair>
            {
                new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "0")
            };
            disabledCompEnv.EnvironmentId = 0;
            await sut.ExecuteAsync(zeroEnvIdDto, CancellationToken.None, mockLoggerFactory);
            disabledCompEnv.EnvironmentId = 65;

            var disabledCompDto = CreateRequest(new List<ComponentApiModel> { disabledComp });
            disabledCompDto.Details.Properties = new List<PropertyPair>
            {
                new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "65"),
                new(TerraformDestroyOperationConstants.EphemeralTargetStatePropertyName, EphemeralEnvironmentStates.Ready)
            };
            await sut.ExecuteAsync(disabledCompDto, CancellationToken.None, mockLoggerFactory);
            Assert.AreEqual(EphemeralEnvironmentStates.Ready, disabledCompEnv.EphemeralState);

            // Also cover non-destroy request cancelled when environment is already TearingDown, and inner catch when GetSubmittedComponents throws during an active TearingDown destroy request
            var innerCatchEnv = new EnvironmentApiModel
            {
                EnvironmentId = 66,
                EnvironmentName = "eph-inner-catch",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.TearingDown
            };
            mockEnvironmentsPersistentSource.GetEnvironment(Arg.Any<string>()).Returns(innerCatchEnv);
            var nonDestroyTearingDownDto = CreateRequest(new List<ComponentApiModel> { disabledComp });
            await sut.ExecuteAsync(nonDestroyTearingDownDto, CancellationToken.None, mockLoggerFactory);

            var innerCatchDto = CreateRequest(new List<ComponentApiModel> { disabledComp });
            innerCatchDto.Details.Properties = new List<PropertyPair>
            {
                new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue)
            };
            innerCatchDto.Request.Id = 999; // triggers throw in GetSubmittedComponents(999) inside inner try
            await sut.ExecuteAsync(innerCatchDto, CancellationToken.None, mockLoggerFactory);
            Assert.AreEqual(EphemeralEnvironmentStates.TeardownFailed, innerCatchEnv.EphemeralState);
        }

        [TestMethod]
        public async Task Execute_ResumedRequestWithCancelledComponent_MarksFailedAndHonorsStopOnFailure()
        {
            // Regression test for request 2101660 / component 4971:
            // When Monitor resumes a stale Running request whose in-flight component was left in Cancelled status,
            // it must NOT leave deploymentRequestStatus as Completed or dispatch subsequent components when StopOnFailure=true.
            var comp1 = new ComponentApiModel { ComponentId = 4971, ComponentName = "040 - RVC Restore Database", IsEnabled = true, StopOnFailure = true, ComponentType = ComponentType.PowerShell };
            var comp2 = new ComponentApiModel { ComponentId = 4972, ComponentName = "050 - Run Acceptance Tests", IsEnabled = true, StopOnFailure = false, ComponentType = ComponentType.PowerShell };
            var components = new List<ComponentApiModel> { comp1, comp2 };

            var cancelledResult = new DeploymentResultApiModel
            {
                Id = 10,
                ComponentId = 4971,
                RequestId = 100,
                Status = DeploymentResultStatus.Cancelled.ToString(),
                Log = "Job 41835857 Running - 95%"
            };
            var pendingResult = new DeploymentResultApiModel
            {
                Id = 11,
                ComponentId = 4972,
                RequestId = 100,
                Status = DeploymentResultStatus.Pending.ToString()
            };

            mockRequestsPersistentSource.GetSubmittedComponents(100).Returns(components);
            mockRequestsPersistentSource.GetDeploymentResultsForRequest(100)
                .Returns(new List<DeploymentResultApiModel> { cancelledResult, pendingResult });
            mockRequestsPersistentSource.UpdateResultStatus(
                cancelledResult,
                Arg.Any<DeploymentResultStatus>(),
                Arg.Any<DeploymentResultStatus>())
                .Returns(true);

            await sut.ExecuteAsync(CreateRequest(components), CancellationToken.None, mockLoggerFactory);

            // Downstream component 4972 must NOT be dispatched
            await mockComponentProcessor.DidNotReceiveWithAnyArgs().DeployComponentAsync(
                default!, default!, default, default, default, default, default!, default!, default!, default);

            // Interrupted Cancelled component is transitioned to Failed with formatted explanation log
            mockRequestsPersistentSource.Received(1).UpdateResultLog(
                cancelledResult,
                Arg.Is<string>(log =>
                    log.Contains("Job 41835857 Running - 95%") &&
                    log.Contains("[ERROR] Component's execution was interrupted because the active monitor stopped or lost its lock.")));
            mockRequestsPersistentSource.Received(1).UpdateResultStatus(
                cancelledResult,
                Arg.Is<DeploymentResultStatus>(s => s.Value == DeploymentResultStatus.Failed.Value),
                Arg.Is<DeploymentResultStatus>(s => s.Value == DeploymentResultStatus.Cancelled.Value));
            mockComponentsPersistentSource.Received(1).SaveEnvComponentStatus(
                1,
                comp1,
                DeploymentResultStatus.Failed.ToString(),
                100);
            _ = mockEventsPublisher.Received(1).PublishResultStatusChangedAsync(
                Arg.Is<DeploymentResultEventData>(e => e.Status == DeploymentResultStatus.Failed.ToString()));

            // Remaining Pending component is cancelled
            mockRequestsPersistentSource.Received(1).UpdateResultStatus(
                pendingResult,
                Arg.Is<DeploymentResultStatus>(s => s.Value == DeploymentResultStatus.Cancelled.Value));

            // Parent request is marked Failed (never Completed!)
            mockRequestsPersistentSource.Received(1).SetRequestCompletionStatus(
                100,
                DeploymentRequestStatus.Failed,
                Arg.Any<DateTimeOffset>(),
                Arg.Any<string?>());
        }

        [TestMethod]
        public async Task Execute_WhenInterruptedWhileRequestStillRunningInDb_LeavesRequestRunningForStartupRecovery()
        {
            var comp1 = new ComponentApiModel { ComponentId = 1, ComponentName = "Comp1", IsEnabled = true, StopOnFailure = true };
            var comp2 = new ComponentApiModel { ComponentId = 2, ComponentName = "Comp2", IsEnabled = true, StopOnFailure = false };
            var components = new List<ComponentApiModel> { comp1, comp2 };

            var dto = CreateRequest(components);
            SetupOrderedComponents(components);

            mockComponentProcessor.DeployComponentAsync(
                comp1, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns<Task<bool>>(_ => throw new OperationCanceledException());

            // Request in DB is still Running (monitor shutdown / lock loss, not user cancellation)
            mockRequestsPersistentSource.GetRequest(100)
                .Returns(new DeploymentRequestApiModel { Id = 100, Status = DeploymentRequestStatus.Running.ToString() });
            mockRequestsPersistentSource.ResumeInterruptedRunningRequest(100, Arg.Any<DateTimeOffset>())
                .Returns(1);

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            // Request must NOT be finalized as Cancelled or Completed; instead it transitions Running -> Pending fenced by StartedTime
            mockRequestsPersistentSource.DidNotReceiveWithAnyArgs()
                .SetRequestCompletionStatus(default, default, default, default);
            mockRequestsPersistentSource.Received(1).ResumeInterruptedRunningRequest(
                100,
                Arg.Any<DateTimeOffset>());
            Assert.AreEqual(DeploymentRequestStatus.Pending.ToString(), dto.Request.Status);
        }

        [TestMethod]
        public async Task Execute_WhenLockLossInterleavesWithUserCancelling_ReconcilesPreservedRunningResultToCancelled()
        {
            var comp1 = new ComponentApiModel { ComponentId = 1, ComponentName = "Comp1", IsEnabled = true, StopOnFailure = true };
            var comp2 = new ComponentApiModel { ComponentId = 2, ComponentName = "Comp2", IsEnabled = true, StopOnFailure = false };
            var components = new List<ComponentApiModel> { comp1, comp2 };

            var comp1Result = new DeploymentResultApiModel { Id = 1, ComponentId = 1, RequestId = 100, Status = DeploymentResultStatus.Pending.ToString() };
            var pendingResult = new DeploymentResultApiModel { Id = 2, ComponentId = 2, RequestId = 100, Status = DeploymentResultStatus.Pending.ToString() };

            var dto = CreateRequest(components);
            mockRequestsPersistentSource.GetSubmittedComponents(100).Returns(components);
            mockRequestsPersistentSource.GetDeploymentResultsForRequest(100)
                .Returns(new List<DeploymentResultApiModel> { comp1Result, pendingResult });

            mockComponentProcessor.DeployComponentAsync(
                comp1, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns<Task<bool>>(_ =>
                {
                    // ComponentProcessor marks result Running on start and preserves Running when interrupted while request is still Running
                    comp1Result.Status = DeploymentResultStatus.Running.ToString();
                    throw new OperationCanceledException();
                });

            // Simulate user changing request to Cancelling after ComponentProcessor preserved the result as Running
            mockRequestsPersistentSource.GetRequest(100)
                .Returns(new DeploymentRequestApiModel { Id = 100, Status = DeploymentRequestStatus.Cancelling.ToString() });
            mockRequestsPersistentSource.UpdateResultStatus(
                Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<DeploymentResultStatus>(),
                Arg.Any<DeploymentResultStatus>()).Returns(true);
            mockRequestsPersistentSource.UpdateResultStatus(
                Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<DeploymentResultStatus>()).Returns(true);

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            // Preserved Running result must be transitioned to Cancelled using expected-status Running
            mockRequestsPersistentSource.Received(1).UpdateResultStatus(
                comp1Result,
                Arg.Is<DeploymentResultStatus>(s => s.Value == DeploymentResultStatus.Cancelled.Value),
                Arg.Is<DeploymentResultStatus>(s => s.Value == DeploymentResultStatus.Running.Value));
            mockRequestsPersistentSource.Received(1).UpdateResultStatus(
                pendingResult,
                Arg.Is<DeploymentResultStatus>(s => s.Value == DeploymentResultStatus.Cancelled.Value));
            mockRequestsPersistentSource.Received(1).SetRequestCompletionStatus(
                100,
                DeploymentRequestStatus.Cancelled,
                Arg.Any<DateTimeOffset>(),
                Arg.Any<string?>());
        }

        [TestMethod]
        public async Task Execute_ResumedRequestWithRunningComponent_HandlesEmptyLogAndFailedEventFaultAndSkippedTransition()
        {
            var comp1 = new ComponentApiModel { ComponentId = 1, ComponentName = "Comp1", IsEnabled = true, StopOnFailure = false };
            var comp2 = new ComponentApiModel { ComponentId = 2, ComponentName = "Comp2", IsEnabled = true, StopOnFailure = true };
            var components = new List<ComponentApiModel> { comp1, comp2 };

            var runningResult1 = new DeploymentResultApiModel
            {
                Id = 10,
                ComponentId = 1,
                RequestId = 100,
                Status = DeploymentResultStatus.Running.ToString(),
                Log = null
            };
            var runningResult2 = new DeploymentResultApiModel
            {
                Id = 11,
                ComponentId = 2,
                RequestId = 100,
                Status = DeploymentResultStatus.Running.ToString(),
                Log = string.Empty
            };

            mockRequestsPersistentSource.GetSubmittedComponents(100).Returns(components);
            mockRequestsPersistentSource.GetDeploymentResultsForRequest(100)
                .Returns(new List<DeploymentResultApiModel> { runningResult1, runningResult2 });

            // First component transitions to Failed and event publish faults; second component loses CAS (returns false)
            mockRequestsPersistentSource.UpdateResultStatus(
                runningResult1,
                Arg.Any<DeploymentResultStatus>(),
                Arg.Any<DeploymentResultStatus>())
                .Returns(true);
            mockRequestsPersistentSource.UpdateResultStatus(
                runningResult2,
                Arg.Any<DeploymentResultStatus>(),
                Arg.Any<DeploymentResultStatus>())
                .Returns(false);
            mockEventsPublisher.PublishResultStatusChangedAsync(Arg.Any<DeploymentResultEventData>())
                .Returns(Task.FromException(new InvalidOperationException("event bus down")));

            await sut.ExecuteAsync(CreateRequest(components), CancellationToken.None, mockLoggerFactory);

            mockRequestsPersistentSource.Received(1).UpdateResultLog(
                runningResult1,
                Arg.Is<string>(log => log.Contains("[ERROR] Component's execution was interrupted because the active monitor stopped or lost its lock.")));
            mockComponentsPersistentSource.Received(1).SaveEnvComponentStatus(
                1,
                comp1,
                DeploymentResultStatus.Failed.ToString(),
                100);
            // Case 4: Verify null-conditional branch when componentsPersistentSource is null
            var sutWithoutComponentsSource = new PendingRequestProcessor(
                mockLoggerFactory,
                mockComponentProcessor,
                mockVariableScopeOptionsResolver,
                mockRequestsPersistentSource,
                mockPropertyValuesPersistentSource,
                mockEnvironmentsPersistentSource,
                mockConfigValuesPersistentSource,
                mockPropertyEvaluator,
                mockEventsPublisher,
                mockNotificationSink,
                mockGitHubArtifactDownloader,
                new EphemeralLifecycleFinalizer(
                    Substitute.For<ILogger<EphemeralLifecycleFinalizer>>(),
                    mockEnvironmentsPersistentSource,
                    mockManageProjectsPersistentSource,
                    mockRequestsPersistentSource,
                    new DeploymentRequestDetailSerializer(),
                    new Dorc.Core.Terraform.EphemeralRequestActivityReader(mockRequestsPersistentSource)),
                componentsPersistentSource: null);

            mockRequestsPersistentSource.GetDeploymentResultsForRequest(100)
                .Returns(new List<DeploymentResultApiModel> { runningResult1 });
            mockEventsPublisher.PublishResultStatusChangedAsync(Arg.Any<DeploymentResultEventData>())
                .Returns(Task.CompletedTask);
            mockRequestsPersistentSource.GetSubmittedComponents(100)
                .Returns(new List<ComponentApiModel> { comp1 });

            await sutWithoutComponentsSource.ExecuteAsync(CreateRequest(new List<ComponentApiModel> { comp1 }), CancellationToken.None, mockLoggerFactory);
        }

        [TestMethod]
        public async Task Execute_WhenInterruptedAndDbCallsThrow_ReturnsCleanlyForStartupRecovery()
        {
            var comp1 = new ComponentApiModel { ComponentId = 1, ComponentName = "Comp1", IsEnabled = true, StopOnFailure = true };
            var components = new List<ComponentApiModel> { comp1 };

            var dto = CreateRequest(components);
            SetupOrderedComponents(components);

            var throwOnGetRequest = false;
            mockRequestsPersistentSource.GetRequest(100)
                .Returns(_ =>
                {
                    if (throwOnGetRequest)
                        throw new InvalidOperationException("DB connection lost");
                    return new DeploymentRequestApiModel { Id = 100, Status = DeploymentRequestStatus.Running.ToString() };
                });

            // Case 1: GetRequest throws transient DB error when called inside catch (OperationCanceledException)
            mockComponentProcessor.DeployComponentAsync(
                comp1, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns<Task<bool>>(_ =>
                {
                    throwOnGetRequest = true;
                    throw new OperationCanceledException();
                });

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            mockRequestsPersistentSource.DidNotReceiveWithAnyArgs()
                .SetRequestCompletionStatus(default, default, default, default);

            // Case 2: GetRequest returns Running, ResumeInterruptedRunningRequest throws transient DB error
            throwOnGetRequest = false;
            mockComponentProcessor.DeployComponentAsync(
                comp1, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IDictionary<string, VariableValue>>(), Arg.Any<CancellationToken>())
                .Returns<Task<bool>>(_ => throw new OperationCanceledException());
            mockRequestsPersistentSource.ResumeInterruptedRunningRequest(100, Arg.Any<DateTimeOffset>())
                .Returns(_ => throw new InvalidOperationException("DB timeout"));

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            mockRequestsPersistentSource.DidNotReceiveWithAnyArgs()
                .SetRequestCompletionStatus(default, default, default, default);

            // Case 3: ResumeInterruptedRunningRequest returns > 0 and event publish faults
            mockRequestsPersistentSource.ResumeInterruptedRunningRequest(100, Arg.Any<DateTimeOffset>())
                .Returns(1);
            mockEventsPublisher.PublishRequestStatusChangedAsync(Arg.Any<DeploymentRequestEventData>())
                .Returns(Task.FromException(new InvalidOperationException("hub down")));

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            Assert.AreEqual(DeploymentRequestStatus.Pending.ToString(), dto.Request.Status);

            // Case 4: GetRequest returns Pending or null on external restart/resume during cancellation
            mockRequestsPersistentSource.GetRequest(100)
                .Returns(new DeploymentRequestApiModel { Id = 100, Status = DeploymentRequestStatus.Pending.ToString() });

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            mockRequestsPersistentSource.Received(1).SetRequestCompletionStatus(
                100,
                DeploymentRequestStatus.Pending,
                Arg.Any<DateTimeOffset>(),
                Arg.Any<string?>());

            mockRequestsPersistentSource.GetRequest(100)
                .Returns((DeploymentRequestApiModel?)null);

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            mockRequestsPersistentSource.Received(1).SetRequestCompletionStatus(
                100,
                DeploymentRequestStatus.Cancelled,
                Arg.Any<DateTimeOffset>(),
                Arg.Any<string?>());
        }

        [TestMethod]
        public void IsComponentScopedPropertyOverride_MatchesOnlyRequestComponentPrefixes()
        {
            var components = new[] { "Infra-Postgres", "App:Worker" };

            Assert.IsTrue(PendingRequestProcessor.IsComponentScopedPropertyOverride("Infra-Postgres:sku", components));
            Assert.IsTrue(PendingRequestProcessor.IsComponentScopedPropertyOverride("infra-postgres:sku", components));
            Assert.IsTrue(PendingRequestProcessor.IsComponentScopedPropertyOverride("App:Worker:replicas", components));

            Assert.IsFalse(PendingRequestProcessor.IsComponentScopedPropertyOverride("Logging:LogLevel:Default", components));
            Assert.IsFalse(PendingRequestProcessor.IsComponentScopedPropertyOverride("ConnectionStrings:Main", components));
            Assert.IsFalse(PendingRequestProcessor.IsComponentScopedPropertyOverride("PlainKey", components));
            Assert.IsFalse(PendingRequestProcessor.IsComponentScopedPropertyOverride(":leading", components));
            Assert.IsFalse(PendingRequestProcessor.IsComponentScopedPropertyOverride("Infra-Postgres:", components));
            Assert.IsFalse(PendingRequestProcessor.IsComponentScopedPropertyOverride("", components));
            Assert.IsFalse(PendingRequestProcessor.IsComponentScopedPropertyOverride(null, components));
            Assert.IsFalse(PendingRequestProcessor.IsComponentScopedPropertyOverride("Infra-Postgres:sku", null));
        }

        [TestMethod]
        public async Task Execute_WithColonContainingRequestProperties_PreservesOrdinaryKeysAndSkipsComponentScopedOverrides()
        {
            var comp = new ComponentApiModel
            {
                ComponentId = 1,
                ComponentName = "Infra-Postgres",
                IsEnabled = true,
                ComponentType = ComponentType.PowerShell
            };
            var components = new List<ComponentApiModel> { comp };
            SetupOrderedComponents(components);
            mockPropertyEvaluator.Evaluate(Arg.Any<IVariableResolver>(), Arg.Any<string>())
                .Returns(ci => new VariableValue { Value = ci.ArgAt<string>(1), Type = typeof(string) });
            mockPropertyEvaluator.Evaluate(Arg.Any<Func<string, VariableValue?>>(), Arg.Any<string>())
                .Returns(ci => new VariableValue { Value = ci.ArgAt<string>(1), Type = typeof(string) });

            IDictionary<string, VariableValue>? capturedProps = null;
            mockComponentProcessor.DeployComponentAsync(
                comp, Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Do<IDictionary<string, VariableValue>>(p => capturedProps = p),
                Arg.Any<CancellationToken>())
                .Returns(true);

            var dto = CreateRequest(components);
            dto.Details.Properties = new List<PropertyPair>
            {
                new("Logging:LogLevel:Default", "Debug"),
                new("Infra-Postgres:sku", "B_Gen5_1")
            };

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            Assert.IsNotNull(capturedProps);
            Assert.IsTrue(capturedProps.ContainsKey("Logging:LogLevel:Default"));
            Assert.AreEqual("Debug", capturedProps["Logging:LogLevel:Default"].Value);
            Assert.IsFalse(capturedProps.ContainsKey("Infra-Postgres:sku"));
        }

        [TestMethod]
        public void UpdateEphemeralEnvironmentLifecycleState_MultiBatchDestroy_ShortCircuitsCorrelationWhenExplicitSiblingsComplete()
        {
            var ephEnv = new EnvironmentApiModel
            {
                EnvironmentId = 801,
                EnvironmentName = "eph-shortcircuit",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.TearingDown
            };
            mockEnvironmentsPersistentSource.GetEnvironment("eph-shortcircuit").Returns(ephEnv);
            mockEnvironmentsPersistentSource.DeleteEnvironmentInternal(801).Returns(true);
            mockRequestsPersistentSource.GetRequestStatus(700)
                .Returns(new RequestStatusDto { Id = 700, Status = DeploymentRequestStatus.Completed.ToString() });

            var detail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue),
                    new(TerraformDestroyOperationConstants.DestroyBatchCountPropertyName, "2"),
                    new(TerraformDestroyOperationConstants.SiblingDestroyRequestIdsPropertyName, "700"),
                    new(EphemeralEnvironmentReaper.DestroyBatchCorrelationPropertyName, "corr-700")
                }
            };

            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                detail,
                isDestroyRequest: true,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 701 });

            mockRequestsPersistentSource.DidNotReceiveWithAnyArgs()
                .GetCompletedDestroyRequestIdsByCorrelation(default!, default!);
            mockRequestsPersistentSource.DidNotReceive()
                .GetRequestsWithStatus(DeploymentRequestStatus.Completed, false);
            mockEnvironmentsPersistentSource.Received(1).DeleteEnvironmentInternal(801);
        }

        [TestMethod]
        public void UpdateEphemeralEnvironmentLifecycleState_MultiBatchDestroy_UsesTargetedCorrelationLookupWhenExplicitSiblingsInsufficient()
        {
            var ephEnv = new EnvironmentApiModel
            {
                EnvironmentId = 802,
                EnvironmentName = "eph-corr-lookup",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.TearingDown
            };
            mockEnvironmentsPersistentSource.GetEnvironment("eph-corr-lookup").Returns(ephEnv);
            mockEnvironmentsPersistentSource.DeleteEnvironmentInternal(802).Returns(true);
            mockRequestsPersistentSource.GetCompletedDestroyRequestIdsByCorrelation("eph-corr-lookup", "corr-800")
                .Returns(new[] { 800, 801 });

            var detail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue),
                    new(TerraformDestroyOperationConstants.DestroyBatchCountPropertyName, "2"),
                    new(EphemeralEnvironmentReaper.DestroyBatchCorrelationPropertyName, "corr-800")
                }
            };

            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                detail,
                isDestroyRequest: true,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 801 });

            mockRequestsPersistentSource.Received(1)
                .GetCompletedDestroyRequestIdsByCorrelation("eph-corr-lookup", "corr-800");
            mockRequestsPersistentSource.DidNotReceive()
                .GetRequestsWithStatus(DeploymentRequestStatus.Completed, false);
            mockEnvironmentsPersistentSource.Received(1).DeleteEnvironmentInternal(802);
        }

        [TestMethod]
        public void UpdateEphemeralEnvironmentLifecycleState_DeferredValidationWithNullSourceRequest_DoesNotTransitionToTesting()
        {
            var ephEnv = new EnvironmentApiModel
            {
                EnvironmentId = 803,
                EnvironmentName = "eph-null-source",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.Provisioning
            };
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState(
                    "eph-null-source",
                    Arg.Any<IReadOnlyCollection<string>>(),
                    EphemeralEnvironmentStates.ProvisionFailed,
                    803)
                .Returns(true);

            var detail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.IsEphemeralPropertyName, "true"),
                    new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "803"),
                    new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "SmokeTest")
                }
            };

            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                detail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: null);

            mockEnvironmentsPersistentSource.DidNotReceive().TryTransitionEphemeralState(
                "eph-null-source",
                Arg.Any<IReadOnlyCollection<string>>(),
                EphemeralEnvironmentStates.Testing,
                Arg.Any<int?>());
            mockEnvironmentsPersistentSource.Received(1).TryTransitionEphemeralState(
                "eph-null-source",
                Arg.Any<IReadOnlyCollection<string>>(),
                EphemeralEnvironmentStates.ProvisionFailed,
                803);
            Assert.AreEqual(EphemeralEnvironmentStates.ProvisionFailed, ephEnv.EphemeralState);
        }

        [TestMethod]
        public void UpdateEphemeralEnvironmentLifecycleState_DeferredValidationSubmitThrows_MarksProvisionFailedWithoutTransitioningToTesting()
        {
            var ephEnv = new EnvironmentApiModel
            {
                EnvironmentId = 804,
                EnvironmentName = "eph-deferred-throw",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.Provisioning
            };
            mockRequestsPersistentSource.SubmitRequest(Arg.Any<Dorc.PersistentData.Model.DeploymentRequest>())
                .Returns(_ => throw new InvalidOperationException("Submit failed"));

            var detail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.IsEphemeralPropertyName, "true"),
                    new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "804"),
                    new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "SmokeTest")
                }
            };

            mockEnvironmentsPersistentSource.TryTransitionEphemeralState(
                    "eph-deferred-throw",
                    Arg.Is<IReadOnlyCollection<string>>(states =>
                        states.Count == 2 &&
                        states.Contains(EphemeralEnvironmentStates.Provisioning) &&
                        states.Contains(EphemeralEnvironmentStates.ProvisionFailed)),
                    EphemeralEnvironmentStates.ProvisionFailed,
                    804)
                .Returns(true);

            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                detail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 8040, Project = "Proj", UserName = "tester" });

            mockEnvironmentsPersistentSource.DidNotReceive().TryTransitionEphemeralState(
                "eph-deferred-throw",
                Arg.Any<IReadOnlyCollection<string>>(),
                EphemeralEnvironmentStates.Testing,
                Arg.Any<int?>());
            mockEnvironmentsPersistentSource.Received(1).TryTransitionEphemeralState(
                "eph-deferred-throw",
                Arg.Is<IReadOnlyCollection<string>>(states =>
                    states.Count == 2 &&
                    states.Contains(EphemeralEnvironmentStates.Provisioning) &&
                    states.Contains(EphemeralEnvironmentStates.ProvisionFailed)),
                EphemeralEnvironmentStates.ProvisionFailed,
                804);
            mockEnvironmentsPersistentSource.DidNotReceive().UpdateEphemeralState(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<DateTime?>());
            mockEnvironmentsPersistentSource.DidNotReceive().UpdateEphemeralState(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<DateTime?>());
            Assert.AreEqual(EphemeralEnvironmentStates.ProvisionFailed, ephEnv.EphemeralState);
        }

        [TestMethod]
        public void UpdateEphemeralEnvironmentLifecycleState_DeferredValidation_SubmitsChildBeforeTransitioningToTesting_AndHandlesReplay()
        {
            var ephEnv = new EnvironmentApiModel
            {
                EnvironmentId = 805,
                EnvironmentName = "eph-deferred-order",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.Provisioning
            };

            var callOrder = new List<string>();
            mockRequestsPersistentSource.SubmitRequest(Arg.Any<Dorc.PersistentData.Model.DeploymentRequest>())
                .Returns(_ =>
                {
                    callOrder.Add("SubmitRequest");
                    return 9101;
                });
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState(
                    "eph-deferred-order",
                    Arg.Any<IReadOnlyCollection<string>>(),
                    EphemeralEnvironmentStates.Testing,
                    805)
                .Returns(_ =>
                {
                    callOrder.Add("TransitionToTesting");
                    return true;
                });

            var detail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.IsEphemeralPropertyName, "true"),
                    new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "805"),
                    new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "SmokeTest")
                }
            };

            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                detail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 8050, Project = "Proj", UserName = "tester" });

            CollectionAssert.AreEqual(new[] { "SubmitRequest", "TransitionToTesting" }, callOrder);
            Assert.AreEqual(EphemeralEnvironmentStates.Testing, ephEnv.EphemeralState);

            // Replay case: TryTransitionEphemeralState returns false (already Testing) -> completes cleanly without marking ProvisionFailed
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState(
                    "eph-deferred-order",
                    Arg.Any<IReadOnlyCollection<string>>(),
                    EphemeralEnvironmentStates.Testing,
                    805)
                .Returns(false);

            var replayStatus = sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                detail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 8050, Project = "Proj", UserName = "tester" });

            Assert.AreEqual(DeploymentRequestStatus.Completed, replayStatus);
            mockEnvironmentsPersistentSource.DidNotReceive().UpdateEphemeralState(
                805,
                EphemeralEnvironmentStates.ProvisionFailed);
        }

        [TestMethod]
        public void UpdateEphemeralEnvironmentLifecycleState_RestartingSiblingDestroyWithoutBatchCount_PreventsDeletionAndTornDown()
        {
            var ephEnv = new EnvironmentApiModel
            {
                EnvironmentId = 806,
                EnvironmentName = "eph-restarting-sibling",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.TearingDown
            };

            var serializer = new DeploymentRequestDetailSerializer();
            var siblingDestroyXml = serializer.Serialize(new DeploymentRequestDetail
            {
                EnvironmentName = "eph-restarting-sibling",
                Components = new List<string> { "CompB" },
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue)
                }
            });

            mockRequestsPersistentSource.GetRequestsForEnvironmentWithStatuses(
                    "eph-restarting-sibling",
                    Arg.Any<IReadOnlyCollection<DeploymentRequestStatus>>(),
                    true)
                .Returns(new[]
                {
                    new DeploymentRequestApiModel
                    {
                        Id = 9202,
                        EnvironmentName = "eph-restarting-sibling",
                        Status = DeploymentRequestStatus.Restarting.ToString(),
                        RequestDetails = siblingDestroyXml
                    }
                });

            // Legacy batch: NO DOrcDestroyBatchCount property
            var detail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue)
                }
            };

            var resultStatus = sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                detail,
                isDestroyRequest: true,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 9201 });

            Assert.AreEqual(DeploymentRequestStatus.Completed, resultStatus);
            mockEnvironmentsPersistentSource.DidNotReceive().DeleteEnvironmentInternal(806);
            mockEnvironmentsPersistentSource.DidNotReceive().UpdateEphemeralState(806, EphemeralEnvironmentStates.TornDown);
            Assert.AreEqual(EphemeralEnvironmentStates.TearingDown, ephEnv.EphemeralState);
        }

        [TestMethod]
        public async Task ExecuteAsync_And_TerraformCatalogRequestSnapshot_ForwardInheritedSharedHostNames_WhileFilteringOtherReservedProperties()
        {
            var tfComp = new ComponentApiModel
            {
                ComponentId = 901,
                ComponentName = "TfSharedHostComp",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog,
                IsEnabled = true
            };
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 9010,
                EnvironmentName = "TestEnv",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.Provisioning
            };
            mockEnvironmentsPersistentSource.GetEnvironment("TestEnv").Returns(env);

            IDictionary<string, VariableValue>? capturedRunnerProperties = null;
            mockComponentProcessor.DeployComponentAsync(
                Arg.Any<ComponentApiModel>(),
                Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Do<IDictionary<string, VariableValue>>(props => capturedRunnerProperties = new Dictionary<string, VariableValue>(props)),
                Arg.Any<CancellationToken>())
                .Returns(true);

            // Also inject a spoofed reserved lifecycle property in DB cache to confirm GetCommonProperties strips DB-sourced reserved keys
            mockPropertyValuesPersistentSource.LoadAllPropertiesIntoCache().Returns(new Dictionary<string, PropertyValueDto>
            {
                [TerraformDestroyOperationConstants.InheritedSharedHostNamesPropertyName] = new() { Value = "spoofed-host.evil" },
                [TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName] = new() { Value = "99999" }
            });

            var dto = CreateRequest(new List<ComponentApiModel> { tfComp });
            SetupOrderedComponents(new List<ComponentApiModel> { tfComp });
            dto.Details.Properties = new List<PropertyPair>
            {
                new(TerraformDestroyOperationConstants.InheritedSharedHostNamesPropertyName, "host-a.corp,host-b.corp"),
                new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "SmokeTest"),
                new("CustomUserProp", "user-val")
            };
            dto.Request.RequestDetails = new DeploymentRequestDetailSerializer().Serialize(dto.Details);

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            Assert.IsNotNull(capturedRunnerProperties);
            Assert.IsTrue(capturedRunnerProperties!.TryGetValue(
                TerraformDestroyOperationConstants.InheritedSharedHostNamesPropertyName,
                out var forwardedValue));
            Assert.AreEqual("host-a.corp,host-b.corp", forwardedValue?.Value);
            Assert.IsFalse(capturedRunnerProperties.ContainsKey(TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName));

            // Also verify TerraformCatalogRequestSnapshot.Apply directly preserves DOrcInheritedSharedHostNames
            // while filtering other reserved lifecycle properties from requestDetails.
            var snapshotResult = Dorc.Monitor.Terraform.TerraformCatalogRequestSnapshot.Apply(
                tfComp,
                new Dictionary<string, VariableValue>(StringComparer.Ordinal),
                dto.Request.RequestDetails,
                snapshot: null);

            Assert.IsTrue(snapshotResult.TryGetValue(
                TerraformDestroyOperationConstants.InheritedSharedHostNamesPropertyName,
                out var snapshotForwarded));
            Assert.AreEqual("host-a.corp,host-b.corp", snapshotForwarded?.Value);
            Assert.IsFalse(snapshotResult.ContainsKey(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName));
        }

        [TestMethod]
        public void UpdateEphemeralEnvironmentLifecycleState_DeferredValidation_StampsParentId_AndSkipsDuplicateWhenChildAlreadyExists()
        {
            var ephEnv = new EnvironmentApiModel
            {
                EnvironmentId = 807,
                EnvironmentName = "eph-deferred-idempotent",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.Provisioning
            };

            var startedAt = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
            var expectedAttemptKey = $"8070:{startedAt.UtcDateTime.Ticks}";

            Dorc.PersistentData.Model.DeploymentRequest? submittedRequest = null;
            mockRequestsPersistentSource.HasRequestWithProperty(
                    "eph-deferred-idempotent",
                    TerraformDestroyOperationConstants.ValidationParentAttemptKeyPropertyName,
                    expectedAttemptKey,
                    excludeFailedAndCancelled: true)
                .Returns(false);
            mockRequestsPersistentSource.SubmitRequest(Arg.Do<Dorc.PersistentData.Model.DeploymentRequest>(r => submittedRequest = r))
                .Returns(9301);
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState(
                    "eph-deferred-idempotent",
                    Arg.Is<IReadOnlyCollection<string>>(states =>
                        states.Count == 2 &&
                        states.Contains(EphemeralEnvironmentStates.Provisioning) &&
                        states.Contains(EphemeralEnvironmentStates.ProvisionFailed)),
                    EphemeralEnvironmentStates.Testing,
                    807)
                .Returns(true);

            var detail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.IsEphemeralPropertyName, "true"),
                    new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "807"),
                    new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "SmokeTest")
                }
            };

            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                detail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel
                {
                    Id = 8070,
                    Project = "Proj",
                    UserName = "tester",
                    StartedTime = startedAt
                });

            Assert.IsNotNull(submittedRequest);
            var submittedDetail = new DeploymentRequestDetailSerializer().Deserialize(submittedRequest!.RequestDetails);
            var stampedParentId = submittedDetail.Properties.FirstOrDefault(p =>
                string.Equals(p.Name, TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName, StringComparison.OrdinalIgnoreCase))?.Value;
            var stampedAttemptKey = submittedDetail.Properties.FirstOrDefault(p =>
                string.Equals(p.Name, TerraformDestroyOperationConstants.ValidationParentAttemptKeyPropertyName, StringComparison.OrdinalIgnoreCase))?.Value;
            Assert.AreEqual("8070", stampedParentId);
            Assert.AreEqual(expectedAttemptKey, stampedAttemptKey);

            // Duplicate replay of same attempt when child already exists (active or Completed): skips SubmitRequest
            mockRequestsPersistentSource.ClearReceivedCalls();
            mockRequestsPersistentSource.HasRequestWithProperty(
                    "eph-deferred-idempotent",
                    TerraformDestroyOperationConstants.ValidationParentAttemptKeyPropertyName,
                    expectedAttemptKey,
                    excludeFailedAndCancelled: true)
                .Returns(true);
            ephEnv.EphemeralState = EphemeralEnvironmentStates.Provisioning;

            var replayStatus = sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                detail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel
                {
                    Id = 8070,
                    Project = "Proj",
                    UserName = "tester",
                    StartedTime = startedAt
                });

            Assert.AreEqual(DeploymentRequestStatus.Completed, replayStatus);
            Assert.AreEqual(EphemeralEnvironmentStates.Testing, ephEnv.EphemeralState);
            mockRequestsPersistentSource.DidNotReceive().SubmitRequest(Arg.Any<Dorc.PersistentData.Model.DeploymentRequest>());
        }

        [TestMethod]
        public void UpdateEphemeralEnvironmentLifecycleState_DeferredValidation_ParentRestartAfterFailedChild_SubmitsFreshValidationAndRecoversFromProvisionFailed()
        {
            var ephEnv = new EnvironmentApiModel
            {
                EnvironmentId = 809,
                EnvironmentName = "eph-deferred-restart",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.ProvisionFailed
            };

            var firstAttemptStarted = new DateTimeOffset(2026, 12, 22, 11, 0, 0, TimeSpan.Zero);
            var restartedAttemptStarted = new DateTimeOffset(2026, 12, 22, 11, 15, 0, TimeSpan.Zero);
            var firstAttemptKey = $"8090:{firstAttemptStarted.UtcDateTime.Ticks}";
            var restartedAttemptKey = $"8090:{restartedAttemptStarted.UtcDateTime.Ticks}";

            var submittedRequests = new List<Dorc.PersistentData.Model.DeploymentRequest>();
            mockRequestsPersistentSource.HasRequestWithProperty(
                    "eph-deferred-restart",
                    TerraformDestroyOperationConstants.ValidationParentAttemptKeyPropertyName,
                    firstAttemptKey,
                    excludeFailedAndCancelled: true)
                .Returns(false);
            mockRequestsPersistentSource.HasRequestWithProperty(
                    "eph-deferred-restart",
                    TerraformDestroyOperationConstants.ValidationParentAttemptKeyPropertyName,
                    restartedAttemptKey,
                    excludeFailedAndCancelled: true)
                .Returns(false);
            mockRequestsPersistentSource.SubmitRequest(Arg.Do<Dorc.PersistentData.Model.DeploymentRequest>(r => submittedRequests.Add(r)))
                .Returns(9401, 9402);
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState(
                    "eph-deferred-restart",
                    Arg.Is<IReadOnlyCollection<string>>(states =>
                        states.Count == 2 &&
                        states.Contains(EphemeralEnvironmentStates.Provisioning) &&
                        states.Contains(EphemeralEnvironmentStates.ProvisionFailed)),
                    EphemeralEnvironmentStates.Testing,
                    809)
                .Returns(true);

            var detail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.IsEphemeralPropertyName, "true"),
                    new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "809"),
                    new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "SmokeTest")
                }
            };

            // 1) Replay after a Failed/Cancelled validation child (excludeFailedAndCancelled: true returns false) recovers ProvisionFailed -> Testing
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                detail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel
                {
                    Id = 8090,
                    Project = "Proj",
                    UserName = "tester",
                    StartedTime = firstAttemptStarted
                });

            Assert.HasCount(1, submittedRequests);
            Assert.AreEqual(EphemeralEnvironmentStates.Testing, ephEnv.EphemeralState);

            // 2) Parent request restarted in place with a new StartedTime -> new attemptKey -> submits a fresh validation child
            ephEnv.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                detail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel
                {
                    Id = 8090,
                    Project = "Proj",
                    UserName = "tester",
                    StartedTime = restartedAttemptStarted
                });

            Assert.HasCount(2, submittedRequests);
            Assert.AreEqual(EphemeralEnvironmentStates.Testing, ephEnv.EphemeralState);
            var restartedDetail = new DeploymentRequestDetailSerializer().Deserialize(submittedRequests[1].RequestDetails);
            var stampedRestartAttemptKey = restartedDetail.Properties.FirstOrDefault(p =>
                string.Equals(p.Name, TerraformDestroyOperationConstants.ValidationParentAttemptKeyPropertyName, StringComparison.OrdinalIgnoreCase))?.Value;
            Assert.AreEqual(restartedAttemptKey, stampedRestartAttemptKey);
            mockEnvironmentsPersistentSource.Received(2).TryTransitionEphemeralState(
                "eph-deferred-restart",
                Arg.Is<IReadOnlyCollection<string>>(states =>
                    states.Count == 2 &&
                    states.Contains(EphemeralEnvironmentStates.Provisioning) &&
                    states.Contains(EphemeralEnvironmentStates.ProvisionFailed)),
                EphemeralEnvironmentStates.Testing,
                809);
        }

        [TestMethod]
        public void UpdateEphemeralEnvironmentLifecycleState_DeferredValidation_SubmitReturnsZero_TriggersGuardedProvisionFailedWithoutOverwritingTearingDown()
        {
            var ephEnv = new EnvironmentApiModel
            {
                EnvironmentId = 808,
                EnvironmentName = "eph-deferred-submit-zero",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.Provisioning
            };

            mockRequestsPersistentSource.HasRequestWithProperty(
                    "eph-deferred-submit-zero",
                    TerraformDestroyOperationConstants.ValidationParentAttemptKeyPropertyName,
                    Arg.Any<string>(),
                    excludeFailedAndCancelled: true)
                .Returns(false);
            mockRequestsPersistentSource.SubmitRequest(Arg.Any<Dorc.PersistentData.Model.DeploymentRequest>())
                .Returns(0);
            // Simulate concurrent transition to TearingDown: guarded TryTransitionEphemeralState returns false
            mockEnvironmentsPersistentSource.TryTransitionEphemeralState(
                    "eph-deferred-submit-zero",
                    Arg.Is<IReadOnlyCollection<string>>(states =>
                        states.Count == 2 &&
                        states.Contains(EphemeralEnvironmentStates.Provisioning) &&
                        states.Contains(EphemeralEnvironmentStates.ProvisionFailed)),
                    EphemeralEnvironmentStates.ProvisionFailed,
                    808)
                .Returns(false);

            var detail = new DeploymentRequestDetail
            {
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.IsEphemeralPropertyName, "true"),
                    new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "808"),
                    new(TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, "SmokeTest")
                }
            };

            sut.UpdateEphemeralEnvironmentLifecycleState(
                ephEnv,
                detail,
                isDestroyRequest: false,
                DeploymentRequestStatus.Completed,
                sourceRequest: new DeploymentRequestApiModel { Id = 8080, Project = "Proj", UserName = "tester" });

            mockEnvironmentsPersistentSource.DidNotReceive().TryTransitionEphemeralState(
                "eph-deferred-submit-zero",
                Arg.Any<IReadOnlyCollection<string>>(),
                EphemeralEnvironmentStates.Testing,
                Arg.Any<int?>());
            mockEnvironmentsPersistentSource.Received(1).TryTransitionEphemeralState(
                "eph-deferred-submit-zero",
                Arg.Is<IReadOnlyCollection<string>>(states =>
                    states.Count == 2 &&
                    states.Contains(EphemeralEnvironmentStates.Provisioning) &&
                    states.Contains(EphemeralEnvironmentStates.ProvisionFailed)),
                EphemeralEnvironmentStates.ProvisionFailed,
                808);
            mockEnvironmentsPersistentSource.DidNotReceive().UpdateEphemeralState(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<DateTime?>());
            mockEnvironmentsPersistentSource.DidNotReceive().UpdateEphemeralState(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<DateTime?>());
            Assert.AreNotEqual(EphemeralEnvironmentStates.ProvisionFailed, ephEnv.EphemeralState);
        }

        [TestMethod]
        public async Task Execute_EphemeralDestroyRequest_DispatchesPowerShellComponentAndMergesAuthoritativeSharedHosts()
        {
            mockPropertyEvaluator.Evaluate(Arg.Any<Func<string, VariableValue?>>(), Arg.Any<string>())
                .Returns(ci => new VariableValue { Value = ci.ArgAt<string>(1), Type = typeof(string) });

            var serversSource = Substitute.For<IServersPersistentSource>();
            serversSource.GetServersForEnvId(5).Returns(new[]
            {
                new ServerApiModel { ServerId = 1, Name = "vm-base-01.corp" }
            });
            var databasesSource = Substitute.For<IDatabasesPersistentSource>();
            databasesSource.GetDatabasesForEnvId(5).Returns(new[]
            {
                new DatabaseApiModel { Id = 2, Name = "AppDb", ServerName = "sql-base-01.corp" }
            });

            var lifecycleFinalizer = new EphemeralLifecycleFinalizer(
                Substitute.For<ILogger<EphemeralLifecycleFinalizer>>(),
                mockEnvironmentsPersistentSource,
                mockManageProjectsPersistentSource,
                mockRequestsPersistentSource,
                new DeploymentRequestDetailSerializer(),
                new Dorc.Core.Terraform.EphemeralRequestActivityReader(mockRequestsPersistentSource));

            var processorWithHosts = new PendingRequestProcessor(
                mockLoggerFactory,
                mockComponentProcessor,
                mockVariableScopeOptionsResolver,
                mockRequestsPersistentSource,
                mockPropertyValuesPersistentSource,
                mockEnvironmentsPersistentSource,
                mockConfigValuesPersistentSource,
                mockPropertyEvaluator,
                mockEventsPublisher,
                mockNotificationSink,
                mockGitHubArtifactDownloader,
                lifecycleFinalizer,
                componentsPersistentSource: mockComponentsPersistentSource,
                serversPersistentSource: serversSource,
                databasesPersistentSource: databasesSource);

            var ephEnv = new EnvironmentApiModel
            {
                EnvironmentId = 901,
                EnvironmentName = "eph-ps-destroy",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EnvironmentTier = "qa",
                ParentId = 5,
                EphemeralState = EphemeralEnvironmentStates.TearingDown
            };
            mockEnvironmentsPersistentSource.GetEnvironment("eph-ps-destroy").Returns(ephEnv);
            mockEnvironmentsPersistentSource.DeleteEnvironmentInternal(901).Returns(true);

            var psComponent = new ComponentApiModel
            {
                ComponentId = 910,
                ComponentName = "PS-Teardown",
                ComponentType = ComponentType.PowerShell,
                IsEnabled = true
            };
            var pendingResult = new DeploymentResultApiModel
            {
                Id = 9100,
                ComponentId = 910,
                RequestId = 100,
                Status = DeploymentResultStatus.Pending.ToString()
            };
            mockRequestsPersistentSource.GetSubmittedComponents(100).Returns(new List<ComponentApiModel> { psComponent });
            mockRequestsPersistentSource.GetDeploymentResultsForRequest(100).Returns(new List<DeploymentResultApiModel> { pendingResult });

            IDictionary<string, VariableValue>? capturedProps = null;
            mockComponentProcessor.DeployComponentAsync(
                psComponent,
                pendingResult,
                100,
                false,
                901,
                false,
                "eph-ps-destroy",
                "C:\\Scripts",
                Arg.Do<IDictionary<string, VariableValue>>(p => capturedProps = new Dictionary<string, VariableValue>(p)),
                Arg.Any<CancellationToken>())
                .Returns(true);

            var dto = new RequestToProcessDto(
                new DeploymentRequestApiModel
                {
                    Id = 100,
                    EnvironmentName = "eph-ps-destroy",
                    IsProd = false,
                    BuildNumber = "2.0.0",
                    RequestDetails = "<details>"
                },
                new DeploymentRequestDetail
                {
                    EnvironmentName = "eph-ps-destroy",
                    Components = new List<string> { "PS-Teardown" },
                    BuildDetail = new BuildDetail { DropLocation = "C:\\Drop" },
                    Properties = new List<PropertyPair>
                    {
                        new(TerraformDestroyOperationConstants.EphemeralOperationPropertyName, TerraformDestroyOperationConstants.EphemeralOperationDestroyValue),
                        new(TerraformDestroyOperationConstants.InheritedSharedHostNamesPropertyName, "extra-shared.corp"),
                        new("VmPrefix", "eph-901")
                    }
                });

            await processorWithHosts.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            await mockComponentProcessor.Received(1).DeployComponentAsync(
                psComponent,
                pendingResult,
                100,
                false,
                901,
                false,
                "eph-ps-destroy",
                "C:\\Scripts",
                Arg.Any<IDictionary<string, VariableValue>>(),
                Arg.Any<CancellationToken>());
            Assert.IsNotNull(capturedProps);
            Assert.AreEqual("eph-901", capturedProps["VmPrefix"].Value);
            Assert.AreEqual(
                "extra-shared.corp,sql-base-01.corp,vm-base-01.corp",
                capturedProps[TerraformDestroyOperationConstants.InheritedSharedHostNamesPropertyName].Value);
            Assert.AreEqual(DeploymentRequestStatus.Completed.ToString(), dto.Request.Status);
        }

        [TestMethod]
        public async Task Execute_EphemeralDestroyRequest_WhenPlannedComponentsYieldZeroExecutable_FailsClosedWithoutDeletingMetadata()
        {
            var ephEnv = new EnvironmentApiModel
            {
                EnvironmentId = 902,
                EnvironmentName = "eph-ps-fail-closed",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EnvironmentTier = "qa",
                EphemeralState = EphemeralEnvironmentStates.TearingDown
            };
            mockEnvironmentsPersistentSource.GetEnvironment("eph-ps-fail-closed").Returns(ephEnv);

            var unknownTypeComponent = new ComponentApiModel
            {
                ComponentId = 920,
                ComponentName = "Unsupported-Comp",
                ComponentType = (ComponentType)99,
                IsEnabled = true
            };
            SetupOrderedComponents(new List<ComponentApiModel> { unknownTypeComponent });

            var dto = new RequestToProcessDto(
                new DeploymentRequestApiModel
                {
                    Id = 100,
                    EnvironmentName = "eph-ps-fail-closed",
                    IsProd = false,
                    BuildNumber = "2.0.0",
                    RequestDetails = "<details>"
                },
                new DeploymentRequestDetail
                {
                    EnvironmentName = "eph-ps-fail-closed",
                    Components = new List<string> { "Unsupported-Comp" },
                    BuildDetail = new BuildDetail { DropLocation = "C:\\Drop" },
                    Properties = new List<PropertyPair>
                    {
                        new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue),
                        new(TerraformDestroyOperationConstants.DeleteEnvironmentOnSuccessPropertyName, "true")
                    }
                });

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            Assert.AreEqual(DeploymentRequestStatus.Failed.ToString(), dto.Request.Status);
            mockEnvironmentsPersistentSource.DidNotReceive().DeleteEnvironmentInternal(902);
            mockEnvironmentsPersistentSource.Received().UpdateEphemeralState(902, EphemeralEnvironmentStates.TeardownFailed);
            await mockComponentProcessor.DidNotReceiveWithAnyArgs().DeployComponentAsync(
                default!, default!, default, default, default, default, default!, default!, default!, default);
        }

        [TestMethod]
        public async Task Execute_EphemeralDestroyRequest_OnBlockedProductionTier_FailsClosedWithoutDispatching()
        {
            var ephEnv = new EnvironmentApiModel
            {
                EnvironmentId = 903,
                EnvironmentName = "eph-prod-tier",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EnvironmentTier = "prod",
                EphemeralState = EphemeralEnvironmentStates.Ready
            };
            mockEnvironmentsPersistentSource.GetEnvironment("eph-prod-tier").Returns(ephEnv);

            var psComponent = new ComponentApiModel
            {
                ComponentId = 930,
                ComponentName = "PS-Teardown",
                ComponentType = ComponentType.PowerShell,
                IsEnabled = true
            };
            SetupOrderedComponents(new List<ComponentApiModel> { psComponent });

            var dto = new RequestToProcessDto(
                new DeploymentRequestApiModel
                {
                    Id = 100,
                    EnvironmentName = "eph-prod-tier",
                    IsProd = false,
                    BuildNumber = "2.0.0",
                    RequestDetails = "<details>"
                },
                new DeploymentRequestDetail
                {
                    EnvironmentName = "eph-prod-tier",
                    Components = new List<string> { "PS-Teardown" },
                    BuildDetail = new BuildDetail { DropLocation = "C:\\Drop" },
                    Properties = new List<PropertyPair>
                    {
                        new(TerraformDestroyOperationConstants.EphemeralOperationPropertyName, TerraformDestroyOperationConstants.EphemeralOperationDestroyValue)
                    }
                });

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            Assert.AreEqual(DeploymentRequestStatus.Failed.ToString(), dto.Request.Status);
            await mockComponentProcessor.DidNotReceiveWithAnyArgs().DeployComponentAsync(
                default!, default!, default, default, default, default, default!, default!, default!, default);
        }

        [TestMethod]
        public async Task Execute_EphemeralDestroyRequest_DisabledPowerShellComponent_FailsClosedWithoutDispatchingOrDeletingMetadata()
        {
            var ephEnv = new EnvironmentApiModel
            {
                EnvironmentId = 904,
                EnvironmentName = "eph-ps-disabled-destroy",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EnvironmentTier = "qa",
                EphemeralState = EphemeralEnvironmentStates.TearingDown
            };
            mockEnvironmentsPersistentSource.GetEnvironment("eph-ps-disabled-destroy").Returns(ephEnv);

            var disabledPs = new ComponentApiModel
            {
                ComponentId = 940,
                ComponentName = "PS-Teardown-Disabled",
                ComponentType = ComponentType.PowerShell,
                IsEnabled = false
            };
            SetupOrderedComponents(new List<ComponentApiModel> { disabledPs });

            var dto = new RequestToProcessDto(
                new DeploymentRequestApiModel
                {
                    Id = 100,
                    EnvironmentName = "eph-ps-disabled-destroy",
                    IsProd = false,
                    BuildNumber = "2.0.0",
                    RequestDetails = "<details>"
                },
                new DeploymentRequestDetail
                {
                    EnvironmentName = "eph-ps-disabled-destroy",
                    Components = new List<string> { "PS-Teardown-Disabled" },
                    BuildDetail = new BuildDetail { DropLocation = "C:\\Drop" },
                    Properties = new List<PropertyPair>
                    {
                        new(TerraformDestroyOperationConstants.EphemeralOperationPropertyName, TerraformDestroyOperationConstants.EphemeralOperationDestroyValue),
                        new(TerraformDestroyOperationConstants.DeleteEnvironmentOnSuccessPropertyName, "true")
                    }
                });

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            Assert.AreEqual(DeploymentRequestStatus.Failed.ToString(), dto.Request.Status);
            mockEnvironmentsPersistentSource.DidNotReceive().DeleteEnvironmentInternal(904);
            mockEnvironmentsPersistentSource.Received().UpdateEphemeralState(904, EphemeralEnvironmentStates.TeardownFailed);
            await mockComponentProcessor.DidNotReceiveWithAnyArgs().DeployComponentAsync(
                default!, default!, default, default, default, default, default!, default!, default!, default);
        }

        [TestMethod]
        public async Task Execute_PowerShellComponents_ProjectsScopedOverridesOntoBareKeyPerComponentWithoutBleedOrExpressionEval()
        {
            mockPropertyEvaluator.Evaluate(Arg.Any<Func<string, VariableValue?>>(), Arg.Any<string>())
                .Returns(ci => new VariableValue { Value = ci.ArgAt<string>(1), Type = typeof(string) });

            var ephEnv = new EnvironmentApiModel
            {
                EnvironmentId = 905,
                EnvironmentName = "eph-ps-scoped",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EnvironmentTier = "qa",
                EphemeralState = EphemeralEnvironmentStates.Provisioning
            };
            mockEnvironmentsPersistentSource.GetEnvironment("eph-ps-scoped").Returns(ephEnv);

            var psCompA = new ComponentApiModel
            {
                ComponentId = 951,
                ComponentName = "PS-CompA",
                ComponentType = ComponentType.PowerShell,
                IsEnabled = true
            };
            var psCompB = new ComponentApiModel
            {
                ComponentId = 952,
                ComponentName = "PS-CompB",
                ComponentType = ComponentType.PowerShell,
                IsEnabled = true
            };
            SetupOrderedComponents(new List<ComponentApiModel> { psCompA, psCompB });

            var capturedByComponent = new Dictionary<string, IDictionary<string, VariableValue>>(StringComparer.OrdinalIgnoreCase);
            mockComponentProcessor.DeployComponentAsync(
                Arg.Any<ComponentApiModel>(),
                Arg.Any<DeploymentResultApiModel>(),
                100,
                false,
                905,
                false,
                "eph-ps-scoped",
                "C:\\Scripts",
                Arg.Any<IDictionary<string, VariableValue>>(),
                Arg.Any<CancellationToken>())
                .Returns(ci =>
                {
                    var comp = ci.Arg<ComponentApiModel>();
                    var props = ci.Arg<IDictionary<string, VariableValue>>();
                    capturedByComponent[comp.ComponentName] = new Dictionary<string, VariableValue>(props, StringComparer.OrdinalIgnoreCase);
                    return true;
                });

            var dto = new RequestToProcessDto(
                new DeploymentRequestApiModel
                {
                    Id = 100,
                    EnvironmentName = "eph-ps-scoped",
                    IsProd = false,
                    BuildNumber = "2.0.0",
                    RequestDetails = "<details>"
                },
                new DeploymentRequestDetail
                {
                    EnvironmentName = "eph-ps-scoped",
                    Components = new List<string> { "PS-CompA", "PS-CompB" },
                    BuildDetail = new BuildDetail { DropLocation = "C:\\Drop" },
                    Properties = new List<PropertyPair>
                    {
                        new("DatabaseName", "shared-default-db"),
                        new("PS-CompA:DatabaseName", "comp-a-db"),
                        new("PS-CompA:RawExpr", "$(1+1)")
                    }
                });

            await sut.ExecuteAsync(dto, CancellationToken.None, mockLoggerFactory);

            Assert.AreEqual(DeploymentRequestStatus.Completed.ToString(), dto.Request.Status);
            Assert.AreEqual("comp-a-db", capturedByComponent["PS-CompA"]["DatabaseName"].Value);
            Assert.AreEqual("$(1+1)", capturedByComponent["PS-CompA"]["RawExpr"].Value);
            Assert.AreEqual("shared-default-db", capturedByComponent["PS-CompB"]["DatabaseName"].Value);
            Assert.IsFalse(capturedByComponent["PS-CompB"].ContainsKey("RawExpr"));
        }
    }
}
