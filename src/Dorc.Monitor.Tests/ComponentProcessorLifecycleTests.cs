using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core.Events;
using Dorc.Core.Interfaces;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dorc.Monitor.Tests
{
    [TestClass]
    public class ComponentProcessorLifecycleTests
    {
        [DataTestMethod]
        [DataRow("WaitingConfirmation")]
        [DataRow("Complete")]
        [DataRow("Confirmed")]
        public void UnapprovedCompletedOrConcurrentlyClaimedResult_IsNotDispatchedOrOverwritten(string status)
        {
            var requests = Substitute.For<IRequestsPersistentSource>();
            requests.UpdateResultStatus(Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<DeploymentResultStatus>(), Arg.Any<DeploymentResultStatus>()).Returns(false);
            var terraform = Substitute.For<ITerraformDispatcher>();
            var scripts = Substitute.For<IScriptDispatcher>();
            var processor = new ComponentProcessor(scripts, terraform, requests,
                Substitute.For<IComponentsPersistentSource>(), Substitute.For<IDeploymentEventsPublisher>(),
                Substitute.For<IConfigValuesPersistentSource>(), Substitute.For<ILogger<ComponentProcessor>>());
            var result = new DeploymentResultApiModel { Id = 42, RequestId = 7, Status = status };
            var component = new ComponentApiModel
            {
                ComponentId = 1, ComponentName = "catalog", ComponentType = ComponentType.Terraform
            };

            Assert.Throws<InvalidOperationException>(() => processor.DeployComponent(
                component, result, 7, false, 1, false, "test", null, new RequestExecutionIdentityAdoption(), "unused",
                new Dictionary<string, VariableValue>(), CancellationToken.None));

            Assert.IsFalse(terraform.ReceivedCalls().Any());
            Assert.IsFalse(scripts.ReceivedCalls().Any());
            requests.DidNotReceiveWithAnyArgs().UpdateResultStatus(default!, default);
            Assert.AreEqual(status, result.Status);
        }

        [TestMethod]
        public void DispatcherRefusalLog_IsPersistedViaUpdateResultLog()
        {
            var requests = Substitute.For<IRequestsPersistentSource>();
            requests.UpdateResultStatus(Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<DeploymentResultStatus>(), Arg.Any<DeploymentResultStatus>()).Returns(true);
            requests.GetSubmittedScript(7, 1).Returns(new ScriptApiModel { Path = "deploy.ps1" });

            var events = Substitute.For<IDeploymentEventsPublisher>();
            events.PublishResultStatusChangedAsync(Arg.Any<DeploymentResultEventData>())
                .Returns(Task.CompletedTask);

            var scripts = Substitute.For<IScriptDispatcher>();
            scripts.Dispatch(
                    Arg.Any<string>(),
                    Arg.Any<ScriptApiModel>(),
                    Arg.Any<IDictionary<string, VariableValue>>(),
                    Arg.Any<int>(),
                    Arg.Any<int>(),
                    Arg.Any<bool>(),
                    Arg.Any<string>(),
                    Arg.Any<string?>(),
                    Arg.Any<RequestExecutionIdentityAdoption>(),
                    Arg.Any<System.Text.StringBuilder>(),
                    Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    call.Arg<System.Text.StringBuilder>().AppendLine(
                        "Deployment refused: execution identity 'payments-prod' for environment 'PAYMENTS-PROD' could not be resolved from vault.");
                    return false;
                });

            var processor = new ComponentProcessor(scripts, Substitute.For<ITerraformDispatcher>(), requests,
                Substitute.For<IComponentsPersistentSource>(), events,
                Substitute.For<IConfigValuesPersistentSource>(), Substitute.For<ILogger<ComponentProcessor>>());
            var result = new DeploymentResultApiModel { Id = 42, RequestId = 7, Status = "Pending" };
            var component = new ComponentApiModel
            {
                ComponentId = 1, ComponentName = "ps-comp", ComponentType = ComponentType.PowerShell
            };

            var succeeded = processor.DeployComponent(
                component, result, 7, true, 1, true, "PAYMENTS-PROD", "payments-prod",
                new RequestExecutionIdentityAdoption(), "C:\\Scripts",
                new Dictionary<string, VariableValue>(), CancellationToken.None);

            Assert.IsFalse(succeeded);
            StringAssert.Contains(result.Log, "Deployment refused");
            StringAssert.Contains(result.Log, "payments-prod");
            requests.Received(1).AppendResultLog(
                result,
                Arg.Is<string>(log => log.Contains("Deployment refused") && log.Contains("payments-prod")));
            requests.Received(1).UpdateResultStatus(
                result,
                Arg.Is<DeploymentResultStatus>(s => s.ToString() == DeploymentResultStatus.Failed.ToString()));
        }

        [TestMethod]
        public void AppendResultLogFailure_StillFinalizesResultStatusAndPublishesEvent()
        {
            var requests = Substitute.For<IRequestsPersistentSource>();
            requests.UpdateResultStatus(Arg.Any<DeploymentResultApiModel>(),
                Arg.Any<DeploymentResultStatus>(), Arg.Any<DeploymentResultStatus>()).Returns(true);
            requests.GetSubmittedScript(7, 1).Returns(new ScriptApiModel { Path = "deploy.ps1" });
            requests.When(r => r.AppendResultLog(Arg.Any<DeploymentResultApiModel>(), Arg.Any<string>()))
                .Do(_ => throw new InvalidOperationException("SQL transient error"));

            var components = Substitute.For<IComponentsPersistentSource>();
            var events = Substitute.For<IDeploymentEventsPublisher>();
            events.PublishResultStatusChangedAsync(Arg.Any<DeploymentResultEventData>())
                .Returns(Task.CompletedTask);

            var scripts = Substitute.For<IScriptDispatcher>();
            scripts.Dispatch(
                    Arg.Any<string>(),
                    Arg.Any<ScriptApiModel>(),
                    Arg.Any<IDictionary<string, VariableValue>>(),
                    Arg.Any<int>(),
                    Arg.Any<int>(),
                    Arg.Any<bool>(),
                    Arg.Any<string>(),
                    Arg.Any<string?>(),
                    Arg.Any<RequestExecutionIdentityAdoption>(),
                    Arg.Any<System.Text.StringBuilder>(),
                    Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    call.Arg<System.Text.StringBuilder>().AppendLine("Deployment refused.");
                    return false;
                });

            var processor = new ComponentProcessor(scripts, Substitute.For<ITerraformDispatcher>(), requests,
                components, events,
                Substitute.For<IConfigValuesPersistentSource>(), Substitute.For<ILogger<ComponentProcessor>>());
            var result = new DeploymentResultApiModel { Id = 42, RequestId = 7, Status = "Pending" };
            var component = new ComponentApiModel
            {
                ComponentId = 1, ComponentName = "ps-comp", ComponentType = ComponentType.PowerShell
            };

            var succeeded = processor.DeployComponent(
                component, result, 7, true, 1, true, "PAYMENTS-PROD", "payments-prod",
                new RequestExecutionIdentityAdoption(), "C:\\Scripts",
                new Dictionary<string, VariableValue>(), CancellationToken.None);

            Assert.IsFalse(succeeded);
            requests.Received(1).UpdateResultStatus(
                result,
                Arg.Is<DeploymentResultStatus>(s => s.ToString() == DeploymentResultStatus.Failed.ToString()));
            components.Received(1).SaveEnvComponentStatus(1, component, DeploymentResultStatus.Failed.ToString(), 7);
            events.Received(1).PublishResultStatusChangedAsync(
                Arg.Is<DeploymentResultEventData>(e => e.Status == DeploymentResultStatus.Failed.ToString()));
        }

        [TestMethod]
        public void NonProdOnlyScriptInProduction_PersistsWarningLogOnceWithoutDuplicateAppend()
        {
            var requests = Substitute.For<IRequestsPersistentSource>();
            requests.GetSubmittedScript(7, 1).Returns(new ScriptApiModel { Path = "seed-dev.ps1", NonProdOnly = true });

            var events = Substitute.For<IDeploymentEventsPublisher>();
            events.PublishResultStatusChangedAsync(Arg.Any<DeploymentResultEventData>())
                .Returns(Task.CompletedTask);

            var scripts = Substitute.For<IScriptDispatcher>();
            var processor = new ComponentProcessor(scripts, Substitute.For<ITerraformDispatcher>(), requests,
                Substitute.For<IComponentsPersistentSource>(), events,
                Substitute.For<IConfigValuesPersistentSource>(), Substitute.For<ILogger<ComponentProcessor>>());
            var result = new DeploymentResultApiModel { Id = 42, RequestId = 7, Status = "Pending" };
            var component = new ComponentApiModel
            {
                ComponentId = 1, ComponentName = "ps-nonprod", ComponentType = ComponentType.PowerShell
            };

            var succeeded = processor.DeployComponent(
                component, result, 7, true, 1, true,
                "PROD-ENV", null, new RequestExecutionIdentityAdoption(), "C:\\Scripts",
                new Dictionary<string, VariableValue>(), CancellationToken.None);

            Assert.IsTrue(succeeded);
            requests.Received(1).UpdateResultLog(result, Arg.Is<string>(log => log.Contains("NON PROD ENVIRONMENTS ONLY")));
            requests.DidNotReceiveWithAnyArgs().AppendResultLog(default!, default!);
        }

        [TestMethod]
        public void TerraformPlanStorage_CleanupResultDirectory_RemovesEmptyChildAndLeavesNonEmptyChild()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "dorc-tf-cleanup-" + Guid.NewGuid().ToString("N"));
            try
            {
                var plansRoot = Path.Combine(tempRoot, Dorc.Monitor.Security.TerraformPlanStorage.DirectoryName);
                var emptyResultDir = Path.Combine(plansRoot, "101");
                var nonEmptyResultDir = Path.Combine(plansRoot, "102");
                Directory.CreateDirectory(emptyResultDir);
                Directory.CreateDirectory(nonEmptyResultDir);
                File.WriteAllText(Path.Combine(nonEmptyResultDir, "leftover.txt"), "x");

                var logger = Substitute.For<ILogger>();
                Dorc.Monitor.Security.TerraformPlanStorage.CleanupResultDirectory(emptyResultDir, tempRoot, logger);
                Dorc.Monitor.Security.TerraformPlanStorage.CleanupResultDirectory(nonEmptyResultDir, tempRoot, logger);

                Assert.IsFalse(Directory.Exists(emptyResultDir));
                Assert.IsTrue(Directory.Exists(nonEmptyResultDir));
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
        }

        [TestMethod]
        public void DeployComponent_InterruptedWhileRequestStillRunning_KeepsResultStatusRunning()
        {
            var requests = Substitute.For<IRequestsPersistentSource>();
            requests.GetRequest(7).Returns(new DeploymentRequestApiModel
            {
                Id = 7,
                Status = DeploymentRequestStatus.Running.ToString()
            });
            requests.GetSubmittedScript(7, 1).Returns(new ScriptApiModel { Path = "restore.ps1", NonProdOnly = false });

            var scripts = Substitute.For<IScriptDispatcher>();
            scripts.Dispatch(
                Arg.Any<string>(),
                Arg.Any<ScriptApiModel>(),
                Arg.Any<IDictionary<string, VariableValue>>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<RequestExecutionIdentityAdoption>(),
                Arg.Any<System.Text.StringBuilder>(),
                Arg.Any<CancellationToken>())
                .Returns(_ => throw new OperationCanceledException());

            var events = Substitute.For<IDeploymentEventsPublisher>();
            events.PublishResultStatusChangedAsync(Arg.Any<DeploymentResultEventData>()).Returns(Task.CompletedTask);

            var processor = new ComponentProcessor(
                scripts,
                Substitute.For<ITerraformDispatcher>(),
                requests,
                Substitute.For<IComponentsPersistentSource>(),
                events,
                Substitute.For<IConfigValuesPersistentSource>(),
                Substitute.For<ILogger<ComponentProcessor>>());

            var result = new DeploymentResultApiModel
            {
                Id = 42,
                RequestId = 7,
                ComponentId = 1,
                Status = DeploymentResultStatus.Pending.ToString(),
                Log = "Persisted runner log output"
            };
            var component = new ComponentApiModel
            {
                ComponentId = 1,
                ComponentName = "040 - RVC Restore Database",
                ComponentType = ComponentType.PowerShell
            };

            Assert.Throws<OperationCanceledException>(() => processor.DeployComponent(
                component, result, 7, false, 1, false, "RVC DEV", null, new RequestExecutionIdentityAdoption(), "C:\\Scripts",
                new Dictionary<string, VariableValue>(), CancellationToken.None));

            // Initial dispatch sets Running once; finally block must NOT overwrite a non-empty persisted DB log with an empty local builder
            requests.DidNotReceive().UpdateResultStatus(
                result,
                Arg.Is<DeploymentResultStatus>(s => s.Value == DeploymentResultStatus.Cancelled.Value));
            requests.Received(1).UpdateResultStatus(
                result,
                Arg.Is<DeploymentResultStatus>(s => s.Value == DeploymentResultStatus.Running.Value));
            requests.DidNotReceiveWithAnyArgs().UpdateResultLog(default!, default!);
            Assert.AreEqual("Persisted runner log output", result.Log);
        }

        [TestMethod]
        public void DeployComponent_InterruptedWhileRequestStillRunningWithBuilderLog_UpdatesResultLog()
        {
            var requests = Substitute.For<IRequestsPersistentSource>();
            requests.GetRequest(7).Returns((DeploymentRequestApiModel)null!);
            requests.GetRequestStatus(7).Returns(new RequestStatusDto
            {
                Id = 7,
                Status = DeploymentRequestStatus.Running.ToString()
            });
            requests.GetSubmittedScript(7, 1).Returns(new ScriptApiModel { Path = "restore.ps1", NonProdOnly = false });

            var scripts = Substitute.For<IScriptDispatcher>();
            scripts.Dispatch(
                Arg.Any<string>(),
                Arg.Any<ScriptApiModel>(),
                Arg.Any<IDictionary<string, VariableValue>>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<RequestExecutionIdentityAdoption>(),
                Arg.Any<System.Text.StringBuilder>(),
                Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    callInfo.Arg<System.Text.StringBuilder>().AppendLine("Partial log before interruption");
                    throw new OperationCanceledException();
                });

            var processor = new ComponentProcessor(
                scripts,
                Substitute.For<ITerraformDispatcher>(),
                requests,
                Substitute.For<IComponentsPersistentSource>(),
                Substitute.For<IDeploymentEventsPublisher>(),
                Substitute.For<IConfigValuesPersistentSource>(),
                Substitute.For<ILogger<ComponentProcessor>>());

            var result = new DeploymentResultApiModel
            {
                Id = 42,
                RequestId = 7,
                ComponentId = 1,
                Status = DeploymentResultStatus.Pending.ToString()
            };
            var component = new ComponentApiModel
            {
                ComponentId = 1,
                ComponentName = "040 - RVC Restore Database",
                ComponentType = ComponentType.PowerShell
            };

            Assert.Throws<OperationCanceledException>(() => processor.DeployComponent(
                component, result, 7, false, 1, false, "RVC DEV", null, new RequestExecutionIdentityAdoption(), "C:\\Scripts",
                new Dictionary<string, VariableValue>(), CancellationToken.None));

            requests.Received(1).UpdateResultLog(result, Arg.Is<string>(s => s.Contains("Partial log before interruption")));
        }

        [TestMethod]
        public void DeployComponent_InterruptedWhenGetRequestThrows_PreservesRunningStatus()
        {
            var requests = Substitute.For<IRequestsPersistentSource>();
            requests.GetRequest(7).Returns(_ => throw new TimeoutException("SQL connection timeout"));
            requests.GetSubmittedScript(7, 1).Returns(new ScriptApiModel { Path = "restore.ps1", NonProdOnly = false });

            var scripts = Substitute.For<IScriptDispatcher>();
            scripts.Dispatch(
                Arg.Any<string>(),
                Arg.Any<ScriptApiModel>(),
                Arg.Any<IDictionary<string, VariableValue>>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<RequestExecutionIdentityAdoption>(),
                Arg.Any<System.Text.StringBuilder>(),
                Arg.Any<CancellationToken>())
                .Returns(_ => throw new OperationCanceledException());

            var events = Substitute.For<IDeploymentEventsPublisher>();
            events.PublishResultStatusChangedAsync(Arg.Any<DeploymentResultEventData>()).Returns(Task.CompletedTask);

            var processor = new ComponentProcessor(
                scripts,
                Substitute.For<ITerraformDispatcher>(),
                requests,
                Substitute.For<IComponentsPersistentSource>(),
                events,
                Substitute.For<IConfigValuesPersistentSource>(),
                Substitute.For<ILogger<ComponentProcessor>>());

            var result = new DeploymentResultApiModel
            {
                Id = 42,
                RequestId = 7,
                ComponentId = 1,
                Status = DeploymentResultStatus.Pending.ToString()
            };
            var component = new ComponentApiModel
            {
                ComponentId = 1,
                ComponentName = "040 - RVC Restore Database",
                ComponentType = ComponentType.PowerShell
            };

            Assert.Throws<OperationCanceledException>(() => processor.DeployComponent(
                component, result, 7, false, 1, false, "RVC DEV", null, new RequestExecutionIdentityAdoption(), "C:\\Scripts",
                new Dictionary<string, VariableValue>(), CancellationToken.None));

            // Lookup failure must conservatively preserve Running status rather than writing StatusNotSet or Cancelled
            requests.Received(1).UpdateResultStatus(
                result,
                Arg.Is<DeploymentResultStatus>(s => s.Value == DeploymentResultStatus.Running.Value));
            requests.DidNotReceive().UpdateResultStatus(
                result,
                Arg.Is<DeploymentResultStatus>(s => s.Value != DeploymentResultStatus.Running.Value));
        }

        [TestMethod]
        public void DeployComponent_InterruptedWhenUserCancelling_MarksResultStatusCancelled()
        {
            var requests = Substitute.For<IRequestsPersistentSource>();
            requests.GetRequest(7).Returns(new DeploymentRequestApiModel
            {
                Id = 7,
                Status = DeploymentRequestStatus.Cancelling.ToString()
            });
            requests.GetSubmittedScript(7, 1).Returns(new ScriptApiModel { Path = "restore.ps1", NonProdOnly = false });

            var scripts = Substitute.For<IScriptDispatcher>();
            scripts.Dispatch(
                Arg.Any<string>(),
                Arg.Any<ScriptApiModel>(),
                Arg.Any<IDictionary<string, VariableValue>>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<RequestExecutionIdentityAdoption>(),
                Arg.Any<System.Text.StringBuilder>(),
                Arg.Any<CancellationToken>())
                .Returns(_ => throw new OperationCanceledException());

            var events = Substitute.For<IDeploymentEventsPublisher>();
            events.PublishResultStatusChangedAsync(Arg.Any<DeploymentResultEventData>()).Returns(Task.CompletedTask);

            var processor = new ComponentProcessor(
                scripts,
                Substitute.For<ITerraformDispatcher>(),
                requests,
                Substitute.For<IComponentsPersistentSource>(),
                events,
                Substitute.For<IConfigValuesPersistentSource>(),
                Substitute.For<ILogger<ComponentProcessor>>());

            var result = new DeploymentResultApiModel
            {
                Id = 42,
                RequestId = 7,
                ComponentId = 1,
                Status = DeploymentResultStatus.Pending.ToString()
            };
            var component = new ComponentApiModel
            {
                ComponentId = 1,
                ComponentName = "040 - RVC Restore Database",
                ComponentType = ComponentType.PowerShell
            };

            Assert.Throws<OperationCanceledException>(() => processor.DeployComponent(
                component, result, 7, false, 1, false, "RVC DEV", null, new RequestExecutionIdentityAdoption(), "C:\\Scripts",
                new Dictionary<string, VariableValue>(), CancellationToken.None));

            requests.Received().UpdateResultStatus(
                result,
                Arg.Is<DeploymentResultStatus>(s => s.Value == DeploymentResultStatus.Cancelled.Value));
        }
    }
}
