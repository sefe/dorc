using Dorc.ApiModel;
using Dorc.Core;
using Dorc.Core.HighAvailability;
using Dorc.Core.Terraform;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dorc.Monitor.Tests
{
    [TestClass]
    public class EphemeralEnvironmentReaperTests
    {
        private ILogger<EphemeralEnvironmentReaper> _logger = null!;
        private IEnvironmentsPersistentSource _environmentsPersistentSource = null!;
        private IEnvironmentTemplatesPersistentSource _environmentTemplatesPersistentSource = null!;
        private IProjectsPersistentSource _projectsPersistentSource = null!;
        private IRequestsPersistentSource _requestsPersistentSource = null!;
        private IDistributedLockService _distributedLockService = null!;
        private IEphemeralTeardownPlanner _teardownPlanner = null!;
        private IEphemeralRequestActivityReader _requestActivityReader = null!;

        [TestInitialize]
        public void Setup()
        {
            _logger = Substitute.For<ILogger<EphemeralEnvironmentReaper>>();
            _environmentsPersistentSource = Substitute.For<IEnvironmentsPersistentSource>();
            _environmentTemplatesPersistentSource = Substitute.For<IEnvironmentTemplatesPersistentSource>();
            _projectsPersistentSource = Substitute.For<IProjectsPersistentSource>();
            _requestsPersistentSource = Substitute.For<IRequestsPersistentSource>();
            _distributedLockService = Substitute.For<IDistributedLockService>();
            _teardownPlanner = new EphemeralTeardownPlanner(
                _projectsPersistentSource,
                _environmentsPersistentSource,
                _requestsPersistentSource);
            _requestActivityReader = new EphemeralRequestActivityReader(_requestsPersistentSource);

            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), Arg.Any<bool>())
                .Returns(Array.Empty<EnvironmentApiModel>());
            _environmentsPersistentSource.GetEphemeralEnvironments(Arg.Any<int?>(), Arg.Any<string?>())
                .Returns(Array.Empty<EnvironmentApiModel>());
            _environmentsPersistentSource.TryClaimEphemeralEnvironmentForTeardown(
                    Arg.Any<int>(),
                    Arg.Any<bool>(),
                    Arg.Any<DateTime>(),
                    out Arg.Any<string?>(),
                    Arg.Any<bool>(),
                    Arg.Any<DateTime?>())
                .Returns(true);
            _environmentsPersistentSource.DeleteEnvironmentInternal(Arg.Any<int>())
                .Returns(true);
            _environmentsPersistentSource.GetEnvironmentComponentStatuses(Arg.Any<int>())
                .Returns(Array.Empty<EnvironmentComponentStatusModel>());
            _requestsPersistentSource.GetTerraformInventoryForEnvironment(Arg.Any<int>())
                .Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _requestsPersistentSource.GetRequestsWithStatus(
                Arg.Any<DeploymentRequestStatus>(),
                Arg.Any<DeploymentRequestStatus>(),
                Arg.Any<DeploymentRequestStatus>(),
                Arg.Any<DeploymentRequestStatus>(),
                Arg.Any<bool>())
                .Returns(Array.Empty<DeploymentRequestApiModel>());
            _requestsPersistentSource.GetRequestsWithStatus(
                Arg.Any<DeploymentRequestStatus>(),
                Arg.Any<DeploymentRequestStatus>(),
                Arg.Any<DeploymentRequestStatus>(),
                Arg.Any<bool>())
                .Returns(Array.Empty<DeploymentRequestApiModel>());
            _requestsPersistentSource.GetRequestsWithStatus(
                Arg.Any<DeploymentRequestStatus>(),
                Arg.Any<bool>())
                .Returns(Array.Empty<DeploymentRequestApiModel>());
        }

        private EphemeralEnvironmentReaper CreateSut(
            TimeSpan? pollInterval = null,
            ITeardownFailureAlertPublisher? alertPublisher = null,
            IEphemeralTeardownPlanner? teardownPlanner = null,
            IEphemeralRequestActivityReader? requestActivityReader = null)
        {
            var alertDispatcher = new EphemeralTeardownAlertDispatcher(
                Substitute.For<ILogger<EphemeralTeardownAlertDispatcher>>(),
                alertPublisher);
            var batchSubmitter = new EphemeralDestroyBatchSubmitter(
                Substitute.For<ILogger<EphemeralDestroyBatchSubmitter>>(),
                _requestsPersistentSource,
                _environmentTemplatesPersistentSource,
                new DeploymentRequestDetailSerializer(),
                teardownPlanner ?? _teardownPlanner);
            var reaper = new EphemeralEnvironmentReaper(
                _logger,
                _environmentsPersistentSource,
                requestActivityReader ?? _requestActivityReader,
                _distributedLockService,
                alertDispatcher,
                batchSubmitter);
            if (pollInterval.HasValue)
            {
                reaper.PollInterval = pollInterval.Value;
            }
            return reaper;
        }

        [TestMethod]
        public async Task ReapExpiredEnvironmentsAsync_WhenDistributedLockEnabledAndNotAcquired_SkipsTick()
        {
            _distributedLockService.IsEnabled.Returns(true);
            _distributedLockService.TryAcquireLockAsync(
                EphemeralEnvironmentReaper.ReaperLockKey,
                EphemeralEnvironmentReaper.ReaperLockLeaseTimeMs,
                Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IDistributedLock?>(null));

            using var sut = CreateSut();

            await sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);

            _environmentsPersistentSource.DidNotReceive().GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), Arg.Any<bool>());
        }

        [TestMethod]
        public async Task ReapExpiredEnvironmentsAsync_CoversLockAcquisitionCancellationReverseDestroyNoComponentsAndAlerting()
        {
            var lockHandle = Substitute.For<IDistributedLock>();
            _distributedLockService.IsEnabled.Returns(true);
            _distributedLockService.TryAcquireLockAsync(
                EphemeralEnvironmentReaper.ReaperLockKey,
                EphemeralEnvironmentReaper.ReaperLockLeaseTimeMs,
                Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IDistributedLock?>(lockHandle));

            var expiredEnvironments = new[]
            {
                // 1) Non-ephemeral safety skip
                new EnvironmentApiModel { EnvironmentId = 1, EnvironmentName = "non-eph", IsEphemeral = false, EnvironmentIsProd = false },
                // 2) Prod safety skip
                new EnvironmentApiModel { EnvironmentId = 2, EnvironmentName = "prod-eph", IsEphemeral = true, EnvironmentIsProd = true },
                // 3) Environment with template and Terraform components -> submits reverse destroy
                new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "eph-with-template", IsEphemeral = true, EnvironmentIsProd = false, TemplateId = 3 },
                // 4) Environment without template and no mapped project -> transitions to TornDown
                new EnvironmentApiModel { EnvironmentId = 11, EnvironmentName = "eph-no-project", IsEphemeral = true, EnvironmentIsProd = false, TemplateId = null },
                // 5) Environment without template, mapped project, all enabled components -> SubmitRequest returns 0 -> TeardownFailed + Alert
                new EnvironmentApiModel { EnvironmentId = 12, EnvironmentName = "eph-submit-zero", IsEphemeral = true, EnvironmentIsProd = false, TemplateId = null },
                // 6) Stranded TearingDown with active destroy request -> skipped without reclaiming
                new EnvironmentApiModel { EnvironmentId = 13, EnvironmentName = "eph-active-destroy", IsEphemeral = true, EnvironmentIsProd = false, EphemeralState = EphemeralEnvironmentStates.TearingDown },
                // 7) Stranded TearingDown without active destroy request -> reclaimed and torn down
                new EnvironmentApiModel { EnvironmentId = 14, EnvironmentName = "eph-stranded-tearingdown", IsEphemeral = true, EnvironmentIsProd = false, EphemeralState = EphemeralEnvironmentStates.TearingDown }
            };
            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), true)
                .Returns(expiredEnvironments);

            var serializer = new DeploymentRequestDetailSerializer();
            var applyDetails = serializer.Serialize(new DeploymentRequestDetail
            {
                EnvironmentName = "eph-with-template",
                Components = new List<string> { "CompA" }
            });
            var destroyDetails = serializer.Serialize(new DeploymentRequestDetail
            {
                EnvironmentName = "eph-with-template",
                Components = new List<string> { "CompA" },
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue)
                }
            });
            var partialDestroyXml = "<PropertyName>TerraformOperation</PropertyName>";

            var tick1Requests = new[]
            {
                new DeploymentRequestApiModel { Id = 101, EnvironmentName = "other-env", Status = "Pending", RequestDetails = applyDetails },
                new DeploymentRequestApiModel { Id = 102, EnvironmentName = "eph-with-template", Status = "Running", RequestDetails = destroyDetails },
                new DeploymentRequestApiModel { Id = 103, EnvironmentName = "eph-with-template", Status = "Running", RequestDetails = applyDetails },
                new DeploymentRequestApiModel { Id = 104, EnvironmentName = "eph-with-template", Status = "Requesting", RequestDetails = partialDestroyXml },
                new DeploymentRequestApiModel { Id = 105, EnvironmentName = "eph-with-template", Status = "Pending", RequestDetails = "" },
                new DeploymentRequestApiModel { Id = 106, EnvironmentName = "eph-active-destroy", Status = "Running", RequestDetails = destroyDetails },
                new DeploymentRequestApiModel { Id = 107, EnvironmentName = "eph-with-template", Status = "Confirmed", RequestDetails = applyDetails },
                new DeploymentRequestApiModel { Id = 108, EnvironmentName = "eph-with-template", Status = "Paused", RequestDetails = applyDetails }
            };
            _requestsPersistentSource.GetRequestsForEnvironmentWithStatuses(
                Arg.Any<string>(),
                Arg.Any<IReadOnlyCollection<DeploymentRequestStatus>>(),
                true)
                .Returns(ci => tick1Requests.Where(r => string.Equals(r.EnvironmentName, ci.ArgAt<string>(0), StringComparison.OrdinalIgnoreCase)).ToList());

            _environmentTemplatesPersistentSource.GetTemplateById(3).Returns(new EnvironmentTemplateApiModel
            {
                Id = 3,
                ProjectId = 20,
                ProvisionComponentIds = new List<int> { 1, 2, 999 }
            });
            _projectsPersistentSource.GetProject(20).Returns(new ProjectApiModel { ProjectId = 20, ProjectName = "Traveler" });
            _projectsPersistentSource.GetComponentsForProject(20).Returns(new[]
            {
                new ComponentApiModel { ComponentId = 1, ComponentName = "Postgres", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.Catalog, IsEnabled = true },
                new ComponentApiModel { ComponentId = 2, ComponentName = "Redis", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.Catalog, IsEnabled = true },
                new ComponentApiModel { ComponentId = null, ComponentName = "NoId", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.Catalog, IsEnabled = true }
            });

            _environmentsPersistentSource.GetMappedProjects("eph-no-project").Returns(Array.Empty<ProjectApiModel>());
            _environmentsPersistentSource.GetMappedProjects("eph-submit-zero")
                .Returns(new[] { new ProjectApiModel { ProjectId = 30, ProjectName = "ZeroProj" } });
            _requestsPersistentSource.GetProvisionedComponentIdsForEnvironment(12).Returns((IReadOnlyList<int>)null!);
            _projectsPersistentSource.GetComponentsForProject(30).Returns(new[]
            {
                new ComponentApiModel { ComponentId = 10, ComponentName = "TfComp", ComponentType = ComponentType.Terraform, IsEnabled = true },
                new ComponentApiModel { ComponentId = 11, ComponentName = "DisabledComp", ComponentType = ComponentType.Terraform, IsEnabled = false }
            });

            DeploymentRequest? capturedSubmittedRequest = null;
            _requestsPersistentSource.SubmitRequest(Arg.Do<DeploymentRequest>(r =>
            {
                if (r.Environment == "eph-with-template")
                {
                    capturedSubmittedRequest = r;
                }
            })).Returns(ci =>
            {
                var req = ci.Arg<DeploymentRequest>();
                return req.Environment == "eph-with-template" ? 5001 : 0;
            });

            // Also return a TeardownFailed environment from GetEphemeralEnvironments(state: TeardownFailed)
            var externalFailedEnv = new EnvironmentApiModel
            {
                EnvironmentId = 88,
                EnvironmentName = "eph-external-failed",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.TeardownFailed
            };
            _environmentsPersistentSource.GetEphemeralEnvironments(null, EphemeralEnvironmentStates.TeardownFailed)
                .Returns(new[]
                {
                    new EnvironmentApiModel { EnvironmentId = 12, EnvironmentName = "eph-submit-zero", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.TeardownFailed },
                    externalFailedEnv
                });

            var alerts = new List<(int Id, string Name, string Reason)>();
            using var sut = CreateSut();
            sut.OnTeardownFailedAlert = (env, reason) => alerts.Add((env.EnvironmentId, env.EnvironmentName, reason));

            await sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);

            // Verify request cancellations
            _requestsPersistentSource.Received(1).UpdateRequestStatus(103, DeploymentRequestStatus.Cancelling, EphemeralEnvironmentReaper.ReaperActor, Arg.Any<DateTimeOffset>());
            _requestsPersistentSource.Received(1).UpdateRequestStatus(104, DeploymentRequestStatus.Cancelling, EphemeralEnvironmentReaper.ReaperActor, Arg.Any<DateTimeOffset>());
            _requestsPersistentSource.Received(1).UpdateRequestStatus(105, DeploymentRequestStatus.Cancelled, EphemeralEnvironmentReaper.ReaperActor, Arg.Any<DateTimeOffset>());

            // PR Thread #1 (Fix #3): eph-with-template had active Running/Requesting non-destroy requests (103/104) transitioning to Cancelling,
            // so teardown is deferred on tick 1 with RenewEphemeralTeardownClaim and NO destroy submitted yet.
            Assert.IsNull(capturedSubmittedRequest);
            _environmentsPersistentSource.Received(1).RenewEphemeralTeardownClaim(10, Arg.Any<DateTime>());
            _environmentsPersistentSource.DidNotReceive().UpdateEphemeralState(10, EphemeralEnvironmentStates.TeardownFailed);

            // Once 103/104 have settled on the next tick, reverse-order destroy IS submitted for eph-with-template
            _requestsPersistentSource.GetRequestsForEnvironmentWithStatuses(
                Arg.Any<string>(),
                Arg.Any<IReadOnlyCollection<DeploymentRequestStatus>>(),
                true)
                .Returns(Array.Empty<DeploymentRequestApiModel>());
            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), true)
                .Returns(new[] { new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "eph-with-template", IsEphemeral = true, EnvironmentIsProd = false, TemplateId = 3, EphemeralState = EphemeralEnvironmentStates.TearingDown } });
            await sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);

            // Verify reverse-order destroy submission for eph-with-template (including durable components)
            Assert.IsNotNull(capturedSubmittedRequest);
            Assert.AreEqual("Redis|Postgres", capturedSubmittedRequest!.Components);

            // Verify eph-no-project deleted metadata directly via DeleteEnvironmentInternal
            _environmentsPersistentSource.Received(1).DeleteEnvironmentInternal(11);

            // Verify eph-submit-zero transitioned to TeardownFailed and alerted ONCE (not twice on same tick)
            _environmentsPersistentSource.Received(1).UpdateEphemeralState(12, EphemeralEnvironmentStates.TeardownFailed);
            Assert.AreEqual(2, alerts.Count);
            CollectionAssert.AreEquivalent(new[] { 12, 88 }, alerts.Select(a => a.Id).ToList());

            // Second tick with no expired envs and only env 88 still in TeardownFailed: should NOT re-alert 88, and should clear 12 from alerted set
            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), true)
                .Returns(Array.Empty<EnvironmentApiModel>());
            _environmentsPersistentSource.GetEphemeralEnvironments(null, EphemeralEnvironmentStates.TeardownFailed)
                .Returns(new[] { externalFailedEnv });
            _distributedLockService.IsEnabled.Returns(false);

            await sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);
            Assert.AreEqual(2, alerts.Count);

            // Third tick where env 12 re-enters TeardownFailed after recovery: should alert again for 12
            _environmentsPersistentSource.GetEphemeralEnvironments(null, EphemeralEnvironmentStates.TeardownFailed)
                .Returns(new[]
                {
                    externalFailedEnv,
                    new EnvironmentApiModel { EnvironmentId = 12, EnvironmentName = "eph-submit-zero", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.TeardownFailed }
                });
            await sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);
            Assert.AreEqual(3, alerts.Count);

            var envWithOwner = new EnvironmentApiModel
            {
                EnvironmentId = 89,
                EnvironmentName = "eph-owner",
                EnvironmentTier = "",
                EphemeralState = "",
                Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "owner@example.com" }
            };
            var envWithExplicitTierAndState = new EnvironmentApiModel
            {
                EnvironmentId = 90,
                EnvironmentName = "eph-owner-2",
                EnvironmentTier = "ephemeral",
                EphemeralState = EphemeralEnvironmentStates.TeardownFailed,
                Details = new EnvironmentDetailsApiModel { EnvironmentOwner = @"SEFE\owner@example.com" }
            };

            // Also cover LoggingTeardownFailureAlertPublisher.SendTeamsTeardownAlertAsync (null/disabled args, missing owner, missing Pid, success with/without DorcUiBaseUrl/tier/state, exception)
            var teamsClient = Substitute.For<Dorc.Monitor.Notifications.Teams.ITeamsConversationClient>();
            var adSearcher = Substitute.For<Dorc.Core.Interfaces.IActiveDirectorySearcher>();
            var teamsOpts = new Dorc.Monitor.Notifications.Teams.TeamsBotOptions { Enabled = true, DorcUiBaseUrl = "https://dorc.example.com/" };
            var teamsBotFallback = new Dorc.Monitor.Notifications.Teams.TeamsBotNotificationSink(
                Microsoft.Extensions.Options.Options.Create(teamsOpts),
                adSearcher,
                teamsClient,
                _requestsPersistentSource,
                new Dorc.Monitor.Notifications.Teams.DeploymentCompletionCardBuilder(
                    Microsoft.Extensions.Options.Options.Create(teamsOpts),
                    Substitute.For<IMonitorConfiguration>()),
                Substitute.For<ILoggerFactory>());
            Assert.IsFalse(await LoggingTeardownFailureAlertPublisher.SendTeamsTeardownAlertAsync(null, adSearcher, teamsOpts, externalFailedEnv, "r", CancellationToken.None, teamsBotFallback));
            Assert.IsFalse(await LoggingTeardownFailureAlertPublisher.SendTeamsTeardownAlertAsync(teamsClient, null, teamsOpts, externalFailedEnv, "r"));
            Assert.IsFalse(await LoggingTeardownFailureAlertPublisher.SendTeamsTeardownAlertAsync(teamsClient, adSearcher, null, externalFailedEnv, "r"));
            Assert.IsFalse(await LoggingTeardownFailureAlertPublisher.SendTeamsTeardownAlertAsync(teamsClient, adSearcher, new Dorc.Monitor.Notifications.Teams.TeamsBotOptions { Enabled = false }, externalFailedEnv, "r"));
            Assert.IsFalse(await LoggingTeardownFailureAlertPublisher.SendTeamsTeardownAlertAsync(teamsClient, adSearcher, teamsOpts, externalFailedEnv, "r"));
            var notifySvc = Substitute.For<Dorc.Monitor.Notifications.IDeploymentNotificationSink>();
            notifySvc.IsActive.Returns(true);
            notifySvc.UsesTeamsChannel.Returns(false);
            adSearcher.Search("throw@example.com").Returns<List<UserElementApiModel>>(_ => throw new InvalidOperationException("AD down"));
            Assert.IsFalse(await LoggingTeardownFailureAlertPublisher.SendTeamsTeardownAlertAsync(
                teamsClient,
                adSearcher,
                teamsOpts,
                new EnvironmentApiModel { EnvironmentId = 95, EnvironmentName = "eph-ad-throw", Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "throw@example.com" } },
                "r"));
            Assert.IsTrue(await LoggingTeardownFailureAlertPublisher.SendTeamsTeardownAlertAsync(
                teamsClient,
                adSearcher,
                teamsOpts,
                new EnvironmentApiModel { EnvironmentId = 95, EnvironmentName = "eph-ad-throw", Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "throw@example.com" } },
                "r",
                CancellationToken.None,
                notifySvc));
            adSearcher.Search("owner@example.com").Returns(
                (List<UserElementApiModel>)null!,
                new List<UserElementApiModel>
                {
                    new() { IsGroup = true, Username = "owner@example.com", Pid = "grp" },
                    new() { IsGroup = false, Username = "other", Email = "other@example.com", DisplayName = "Other", Pid = "other" }
                },
                new List<UserElementApiModel> { new() { IsGroup = false, Username = "owner@example.com", Pid = "S-1-5-21-1" } },
                new List<UserElementApiModel> { new() { IsGroup = false, Email = "owner@example.com", Pid = "S-1-5-21-1" } },
                new List<UserElementApiModel> { new() { IsGroup = false, DisplayName = "owner@example.com", Pid = "S-1-5-21-1" } });
            adSearcher.GetUserData("owner@example.com").Returns(
                (UserElementApiModel)null!,
                new UserElementApiModel { Pid = "" },
                new UserElementApiModel { Pid = "S-1-5-21-1" },
                new UserElementApiModel { Pid = "S-1-5-21-1" },
                new UserElementApiModel { Pid = "S-1-5-21-1" });
            Assert.IsFalse(await LoggingTeardownFailureAlertPublisher.SendTeamsTeardownAlertAsync(teamsClient, adSearcher, teamsOpts, envWithOwner, "r"));
            Assert.IsFalse(await LoggingTeardownFailureAlertPublisher.SendTeamsTeardownAlertAsync(teamsClient, adSearcher, teamsOpts, envWithOwner, "r"));
            teamsClient.CreateConversationAsync("S-1-5-21-1", Arg.Any<CancellationToken>()).Returns("conv-1");
            Assert.IsTrue(await LoggingTeardownFailureAlertPublisher.SendTeamsTeardownAlertAsync(teamsClient, adSearcher, teamsOpts, envWithOwner, "failed reason"));
            Assert.IsTrue(await LoggingTeardownFailureAlertPublisher.SendTeamsTeardownAlertAsync(teamsClient, adSearcher, new Dorc.Monitor.Notifications.Teams.TeamsBotOptions { Enabled = true, DorcUiBaseUrl = "" }, envWithExplicitTierAndState, "failed reason"));
            teamsClient.CreateConversationAsync("S-1-5-21-1", Arg.Any<CancellationToken>())
                .Returns<Task<string>>(_ => throw new InvalidOperationException("Teams API error"));
            Assert.IsFalse(await LoggingTeardownFailureAlertPublisher.SendTeamsTeardownAlertAsync(teamsClient, adSearcher, teamsOpts, envWithExplicitTierAndState, "failed reason"));

            // Also cover LoggingTeardownFailureAlertPublisher.SendNotificationAlertAsync (null service, NoOp service with/without eventsPublisher, missing recipient, success, exception)
            var eventsPub = Substitute.For<Dorc.Core.Interfaces.IDeploymentEventsPublisher>();
            Assert.IsFalse(await LoggingTeardownFailureAlertPublisher.SendNotificationAlertAsync(null, externalFailedEnv, "r"));
            Assert.IsFalse(await LoggingTeardownFailureAlertPublisher.SendNotificationAlertAsync(null, externalFailedEnv, "r", eventsPub));
            await eventsPub.Received(1).PublishRequestStatusChangedAsync(Arg.Any<Dorc.Core.Events.DeploymentRequestEventData>());
            Assert.IsFalse(await LoggingTeardownFailureAlertPublisher.SendNotificationAlertAsync(new Dorc.Monitor.Notifications.NoOpDeploymentNotificationSink(Substitute.For<ILoggerFactory>()), externalFailedEnv, "r"));
            Assert.IsFalse(await LoggingTeardownFailureAlertPublisher.SendNotificationAlertAsync(notifySvc, externalFailedEnv, "r"));
            Assert.IsTrue(await LoggingTeardownFailureAlertPublisher.SendNotificationAlertAsync(notifySvc, envWithOwner, "failed reason"));
            Assert.IsTrue(await LoggingTeardownFailureAlertPublisher.SendNotificationAlertAsync(notifySvc, envWithExplicitTierAndState, "failed reason"));
            notifySvc.NotifyRequestCompletedAsync(
                Arg.Any<DeploymentRequestApiModel>(),
                Arg.Any<string>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<DateTimeOffset>())
                .Returns<Task>(_ => throw new InvalidOperationException("Teams bot down"));
            Assert.IsFalse(await LoggingTeardownFailureAlertPublisher.SendNotificationAlertAsync(notifySvc, envWithOwner, "failed reason"));

            // Also cover OnTeardownFailedAlert == null branch, LoggingTeardownFailureAlertPublisher (with and without external sender), failed alert retry, and throwing alert publisher
            var loggingPublisher = new LoggingTeardownFailureAlertPublisher(Substitute.For<ILogger<LoggingTeardownFailureAlertPublisher>>());
            using var sutWithLoggingPublisher = CreateSut(TimeSpan.FromMilliseconds(5), loggingPublisher);
            await sutWithLoggingPublisher.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);

            // External sender returning true and false, and throwing
            var externalTruePublisher = new LoggingTeardownFailureAlertPublisher(
                Substitute.For<ILogger<LoggingTeardownFailureAlertPublisher>>(),
                (_, _, _) => Task.FromResult(true));
            Assert.IsTrue(await externalTruePublisher.PublishTeardownFailureAlertAsync(externalFailedEnv, "reason"));

            var externalFalsePublisher = new LoggingTeardownFailureAlertPublisher(
                Substitute.For<ILogger<LoggingTeardownFailureAlertPublisher>>(),
                (_, _, _) => Task.FromResult(false));
            Assert.IsFalse(await externalFalsePublisher.PublishTeardownFailureAlertAsync(externalFailedEnv, "reason"));

            var externalThrowPublisher = new LoggingTeardownFailureAlertPublisher(
                Substitute.For<ILogger<LoggingTeardownFailureAlertPublisher>>(),
                (_, _, _) => throw new InvalidOperationException("Teams webhook down"));
            Assert.IsFalse(await externalThrowPublisher.PublishTeardownFailureAlertAsync(externalFailedEnv, "reason"));

            // When PublishTeardownFailureAlertAsync returns false, the environment is NOT added to _alertedEnvironmentIds so next tick retries
            var retryCount = 0;
            var retryPublisher = Substitute.For<ITeardownFailureAlertPublisher>();
            retryPublisher.PublishTeardownFailureAlertAsync(Arg.Any<EnvironmentApiModel>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    retryCount++;
                    return Task.FromResult(retryCount >= 2);
                });
            _environmentsPersistentSource.GetEphemeralEnvironments(null, EphemeralEnvironmentStates.TeardownFailed)
                .Returns(new[] { externalFailedEnv });
            using var sutWithRetryPublisher = CreateSut(TimeSpan.FromMilliseconds(5), retryPublisher);
            await sutWithRetryPublisher.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);
            await sutWithRetryPublisher.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);
            await sutWithRetryPublisher.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);
            Assert.AreEqual(2, retryCount); // Tick 1 failed (false), Tick 2 succeeded (true), Tick 3 skipped because already alerted

            var throwingPublisher = Substitute.For<ITeardownFailureAlertPublisher>();
            throwingPublisher
                .PublishTeardownFailureAlertAsync(Arg.Any<EnvironmentApiModel>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns<Task<bool>>(_ => throw new InvalidOperationException("Alert failure"));
            using var sutWithThrowingPublisher = CreateSut(TimeSpan.FromMilliseconds(5), throwingPublisher);
            await sutWithThrowingPublisher.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);
        }

        [TestMethod]
        public async Task ReapExpiredEnvironmentsAsync_CoversDurableDiscoveryClaimSkipDeleteFallbackAndLockLoss()
        {
            using var lockLostCts = new CancellationTokenSource();
            var lockHandle = Substitute.For<IDistributedLock>();
            lockHandle.LockLostToken.Returns(_ => lockLostCts.Token);
            _distributedLockService.IsEnabled.Returns(true);
            _distributedLockService.TryAcquireLockAsync(
                EphemeralEnvironmentReaper.ReaperLockKey,
                EphemeralEnvironmentReaper.ReaperLockLeaseTimeMs,
                Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IDistributedLock?>(lockHandle));

            // Env 20: unclaimed (TryClaim returns false) -> skipped
            // Env 21: no components, DeleteEnvironmentInternal returns false -> falls back to UpdateEphemeralState(TornDown)
            // Env 22: no components, DeleteEnvironmentInternal throws -> transitions to TeardownFailed and alerts
            // Env 23: template has component 1, durable records have components 2, 3, 4 (inventory, component statuses, catalog inputs) + one throwing status lookup on env 24
            // Env 25: after lockLostCts is cancelled during Env 24, Env 25 is skipped due to linkedCts cancellation
            var expired = new[]
            {
                new EnvironmentApiModel { EnvironmentId = 20, EnvironmentName = "eph-unclaimed", IsEphemeral = true },
                new EnvironmentApiModel { EnvironmentId = 21, EnvironmentName = "eph-del-false", IsEphemeral = true },
                new EnvironmentApiModel { EnvironmentId = 30, EnvironmentName = "eph-retain-metadata", IsEphemeral = true, ExpiresAtUtc = DateTime.UnixEpoch },
                new EnvironmentApiModel { EnvironmentId = 29, EnvironmentName = "eph-cancelling-defer", IsEphemeral = true },
                new EnvironmentApiModel { EnvironmentId = 32, EnvironmentName = "eph-cancelling-defer-retain", IsEphemeral = true, ExpiresAtUtc = DateTime.UnixEpoch },
                new EnvironmentApiModel { EnvironmentId = 22, EnvironmentName = "eph-del-throws", IsEphemeral = true },
                new EnvironmentApiModel { EnvironmentId = 23, EnvironmentName = "eph-durable", IsEphemeral = true, TemplateId = 9, ExpiresAtUtc = DateTime.UnixEpoch },
                new EnvironmentApiModel { EnvironmentId = 28, EnvironmentName = "eph-durable-no-template", IsEphemeral = true, TemplateId = null },
                new EnvironmentApiModel { EnvironmentId = 26, EnvironmentName = "eph-unresolved-durable", IsEphemeral = true, TemplateId = 9 },
                new EnvironmentApiModel { EnvironmentId = 27, EnvironmentName = "eph-unresolved-project", IsEphemeral = true, TemplateId = 9 },
                new EnvironmentApiModel { EnvironmentId = 31, EnvironmentName = "eph-provisioning-unprovisioned", IsEphemeral = true, TemplateId = 9, EphemeralState = EphemeralEnvironmentStates.Provisioning },
                new EnvironmentApiModel { EnvironmentId = 35, EnvironmentName = "eph-no-template-unprovisioned", IsEphemeral = true, TemplateId = null, EphemeralState = EphemeralEnvironmentStates.Provisioning },
                new EnvironmentApiModel { EnvironmentId = 33, EnvironmentName = "eph-provfailed-unprovisioned", IsEphemeral = true, TemplateId = 9, EphemeralState = EphemeralEnvironmentStates.ProvisionFailed },
                new EnvironmentApiModel { EnvironmentId = 34, EnvironmentName = "eph-deferred-unprovisioned", IsEphemeral = true, TemplateId = 9, EphemeralState = EphemeralEnvironmentStates.TearingDown, ExpiresAtUtc = DateTime.UnixEpoch.AddSeconds(1) },
                new EnvironmentApiModel { EnvironmentId = 24, EnvironmentName = "eph-throw-discovery", IsEphemeral = true, TemplateId = 9 },
                new EnvironmentApiModel { EnvironmentId = 25, EnvironmentName = "eph-after-lock-lost", IsEphemeral = true }
            };
            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), true).Returns(expired);
            _requestsPersistentSource.GetRequestsWithStatus(DeploymentRequestStatus.Cancelling, isProd: false).Returns(new[]
            {
                new DeploymentRequestApiModel
                {
                    Id = 777,
                    EnvironmentName = "eph-cancelling-defer",
                    Status = DeploymentRequestStatus.Cancelling.ToString(),
                    RequestDetails = "<DeploymentRequestDetail />"
                },
                new DeploymentRequestApiModel
                {
                    Id = 778,
                    EnvironmentName = "eph-cancelling-defer-retain",
                    Status = DeploymentRequestStatus.Cancelling.ToString(),
                    RequestDetails = "<DeploymentRequestDetail />"
                }
            });

            _environmentsPersistentSource.TryClaimEphemeralEnvironmentForTeardown(
                    20,
                    true,
                    Arg.Any<DateTime>(),
                    out Arg.Any<string?>(),
                    Arg.Any<bool>(),
                    Arg.Any<DateTime?>())
                .Returns(false);
            _environmentsPersistentSource.DeleteEnvironmentInternal(21).Returns(false);
            _environmentsPersistentSource
                .When(x => x.DeleteEnvironmentInternal(22))
                .Do(_ => throw new InvalidOperationException("DB delete failure"));

            _environmentTemplatesPersistentSource.GetTemplateById(9).Returns(new EnvironmentTemplateApiModel
            {
                Id = 9,
                ProjectId = 40,
                ProvisionComponentIds = new List<int> { 1 }
            });
            _projectsPersistentSource.GetProject(40).Returns(new ProjectApiModel { ProjectId = 40, ProjectName = "DurableProj" });
            _environmentsPersistentSource.GetMappedProjects("eph-durable").Returns(new[]
            {
                new ProjectApiModel { ProjectId = 40, ProjectName = "DurableProj" },
                new ProjectApiModel { ProjectId = 41, ProjectName = "SecondaryProj" }
            });
            _environmentsPersistentSource.GetMappedProjects("eph-durable-no-template").Returns(new[]
            {
                new ProjectApiModel { ProjectId = 40, ProjectName = "DurableProj" },
                new ProjectApiModel { ProjectId = 41, ProjectName = "SecondaryProj" }
            });
            _requestsPersistentSource.GetProvisionedComponentIdsForEnvironment(28).Returns(new[] { 1, 11, 1, 111 });
            _requestsPersistentSource.GetProvisionedComponentDefinitionsForEnvironment(28).Returns(new (ProjectApiModel, ComponentApiModel)[]
            {
                (new ProjectApiModel { ProjectId = 40, ProjectName = "DurableProj" }, new ComponentApiModel { ComponentId = null, ComponentName = "NoIdComp", ComponentType = ComponentType.Terraform }),
                (new ProjectApiModel { ProjectId = 40, ProjectName = "DurableProj" }, new ComponentApiModel { ComponentId = 1, ComponentName = "Comp1", ComponentType = ComponentType.Terraform }),
                (new ProjectApiModel { ProjectId = 41, ProjectName = "SecondaryProj" }, new ComponentApiModel { ComponentId = 111, ComponentName = "PinnedComp111", ComponentType = ComponentType.Terraform, Children = new List<ComponentApiModel> { new() { ComponentId = 112, ComponentName = "NestedChild", ComponentType = ComponentType.Terraform } } })
            });
            _requestsPersistentSource.GetProvisionedProjectsForComponent(28, 1).Returns(new[] { "DurableProj", "SecondaryProj" });
            _requestsPersistentSource.GetProvisionedComponentIdsForEnvironment(23).Returns(new[] { 1, 10, 11, 12 });
            _requestsPersistentSource.GetProvisionedProjectsForComponent(23, 1).Returns(new[] { "DurableProj" });
            _requestsPersistentSource.GetProvisionedProjectsForComponent(23, 11).Returns(new[] { "SecondaryProj" });
            _requestsPersistentSource.GetLatestAppliedRequestForEnvironment("eph-durable", "DurableProj", 4).Returns(new DeploymentRequestApiModel
            {
                Project = "DurableProj",
                BuildUri = "vstfs:///Build/Build/99",
                DropLocation = @"\\drop\share",
                BuildNumber = "20260401.9"
            });
            _requestsPersistentSource.GetLatestAppliedRequestForEnvironment("eph-durable", "DurableProj", 1).Returns(new DeploymentRequestApiModel
            {
                Project = "DurableProj",
                BuildUri = "vstfs:///Build/Build/99",
                DropLocation = @"\\drop\share",
                BuildNumber = "20260401.9"
            });
            _requestsPersistentSource.GetLatestAppliedRequestForEnvironment("eph-durable", "DurableProj", 10).Returns(new DeploymentRequestApiModel
            {
                Project = "DurableProj",
                BuildUri = "vstfs:///Build/Build/99",
                DropLocation = @"\\drop\share",
                BuildNumber = "20260401.9"
            });
            _requestsPersistentSource.GetLatestAppliedRequestForEnvironment("eph-durable", "DurableProj", 2).Returns(new DeploymentRequestApiModel
            {
                Project = "DurableProj",
                BuildUri = "vstfs:///Build/Build/100",
                DropLocation = @"\\drop\share100",
                BuildNumber = "20260401.10"
            });
            _requestsPersistentSource.GetProvisionedComponentIdsForEnvironment(26).Returns(new[] { 999 });
            _requestsPersistentSource.GetProvisionedComponentIdsForEnvironment(27).Returns(new[] { 1 });
            _requestsPersistentSource.GetProvisionedProjectsForComponent(27, 1).Returns(new[] { "DurableProj", "RemovedProject" });
            _projectsPersistentSource.GetComponentsForProject(40).Returns(new[]
            {
                new ComponentApiModel { ComponentId = 1, ComponentName = "Comp1", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.AzureArtifact, IsEnabled = true },
                new ComponentApiModel { ComponentId = 2, ComponentName = "Comp2", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.AzureArtifact, IsEnabled = true },
                new ComponentApiModel { ComponentId = 3, ComponentName = "Comp3", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.Catalog, IsEnabled = true },
                new ComponentApiModel { ComponentId = 4, ComponentName = "Comp4", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.AzureArtifact, IsEnabled = true },
                new ComponentApiModel { ComponentId = 13, ComponentName = "SeededOnlyComp", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.Catalog, IsEnabled = true },
                new ComponentApiModel { ComponentId = 5, ComponentName = "PsComp", ComponentType = ComponentType.PowerShell, IsEnabled = true },
                new ComponentApiModel
                {
                    ComponentId = 6,
                    ComponentName = "ParentContainer",
                    ComponentType = ComponentType.Terraform,
                    IsEnabled = true,
                    Children = new List<ComponentApiModel> { new() { ComponentId = 10, ComponentName = "Comp10", ComponentType = ComponentType.Terraform, IsEnabled = true } }
                },
                new ComponentApiModel { ComponentId = 10, ComponentName = "Comp10", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.AzureArtifact, IsEnabled = true },
                new ComponentApiModel { ComponentId = 10, ComponentName = "Comp10", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.AzureArtifact, IsEnabled = true }
            });
            _projectsPersistentSource.GetComponentsForProject(41).Returns(new[]
            {
                new ComponentApiModel { ComponentId = 1, ComponentName = "Comp1", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.AzureArtifact, IsEnabled = true },
                new ComponentApiModel { ComponentId = 11, ComponentName = "Comp11", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.SharedFolder, IsEnabled = true },
                new ComponentApiModel { ComponentId = 12, ComponentName = "Comp12", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.SharedFolder, IsEnabled = true }
            });

            _requestsPersistentSource.GetTerraformInventoryForEnvironment(23).Returns(new[]
            {
                new TerraformInventoryProvenanceApiModel { ComponentId = 2 }
            });
            _environmentsPersistentSource.GetEnvironmentComponentStatuses(23).Returns(new List<EnvironmentComponentStatusModel>
            {
                new() { Component = "Comp3", Status = "Completed" },
                new() { Component = "Comp4", Status = "Failed" },
                new() { Component = "SeededOnlyComp", Status = "Cancelled" },
                new() { Component = "" }
            });
            _requestsPersistentSource.GetCatalogEnvironmentInputs(13, 23).Returns(new CatalogEnvironmentInputs
            {
                ComponentId = 13,
                EnvironmentId = 23,
                InputsJson = "{}"
            });

            _requestsPersistentSource.GetTerraformInventoryForEnvironment(24)
                .Returns((IEnumerable<TerraformInventoryProvenanceApiModel>)null!);
            _environmentsPersistentSource.GetEnvironmentComponentStatuses(24)
                .Returns(_ =>
                {
                    lockLostCts.Cancel();
                    return (IEnumerable<EnvironmentComponentStatusModel>)null!;
                });

            var submitted = new List<DeploymentRequest>();
            _requestsPersistentSource.SubmitRequest(Arg.Do<DeploymentRequest>(r => submitted.Add(r))).Returns(9001);

            using var sut = CreateSut();

            await sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);

            // Env 20 was not processed because TryClaim returned false
            _environmentsPersistentSource.DidNotReceive().DeleteEnvironmentInternal(20);
            // Env 21 transitioned to TeardownFailed when DeleteEnvironmentInternal returned false
            _environmentsPersistentSource.Received(1).UpdateEphemeralState(21, EphemeralEnvironmentStates.TeardownFailed);
            // Env 22 transitioned to TeardownFailed when DeleteEnvironmentInternal threw
            _environmentsPersistentSource.Received(1).UpdateEphemeralState(22, EphemeralEnvironmentStates.TeardownFailed);
            // Env 26 transitioned to TeardownFailed because provisioned component 999 could not be resolved in any project
            _environmentsPersistentSource.Received(1).UpdateEphemeralState(26, EphemeralEnvironmentStates.TeardownFailed);
            // Env 23 discovered Comp1 (template) + Comp10 & Comp11 (provisioned across multi-projects, excluding ParentContainer) + Comp2 (inventory) + Comp3/Comp4 (status), excluding SeededOnlyComp (which only had seeded CatalogEnvironmentInputs), reversed and batched contiguously per project
            var env23Reqs = submitted.Where(r => r.Environment == "eph-durable").ToList();
            Assert.AreEqual(4, env23Reqs.Count);
            Assert.AreEqual("DurableProj", env23Reqs[0].Project);
            Assert.AreEqual("Comp4|Comp3", env23Reqs[0].Components);
            Assert.AreEqual("20260401.9", env23Reqs[0].BuildNumber);
            Assert.AreEqual("vstfs:///Build/Build/99", env23Reqs[0].BuildUri);
            Assert.AreEqual(@"\\drop\share", env23Reqs[0].DropLocation);
            Assert.AreEqual("DurableProj", env23Reqs[1].Project);
            Assert.AreEqual("Comp2", env23Reqs[1].Components);
            Assert.AreEqual("20260401.10", env23Reqs[1].BuildNumber);
            Assert.AreEqual("SecondaryProj", env23Reqs[2].Project);
            Assert.AreEqual("Comp12|Comp11", env23Reqs[2].Components);
            Assert.AreEqual("ephemeral-ttl-destroy", env23Reqs[2].BuildNumber);
            Assert.AreEqual("DurableProj", env23Reqs[3].Project);
            Assert.AreEqual("Comp10|Comp1", env23Reqs[3].Components);
            // Env 24 had lockLostCts cancelled during component discovery, so pre-submit check skipped SubmitRequest for Env 24
            Assert.IsFalse(submitted.Any(r => r.Environment == "eph-throw-discovery"));
            // Env 25 was skipped because lockLostCts was cancelled during Env 24
            _environmentsPersistentSource.DidNotReceive().TryClaimEphemeralEnvironmentForTeardown(
                25,
                Arg.Any<bool>(),
                Arg.Any<DateTime>(),
                out Arg.Any<string?>(),
                Arg.Any<bool>(),
                Arg.Any<DateTime?>());
        }

        [TestMethod]
        public async Task ExecuteAsync_HandlesNormalLoopExceptionAndCancellation()
        {
            var callCount = 0;
            using var cts = new CancellationTokenSource();

            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), Arg.Any<bool>())
                .Returns(_ =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        throw new InvalidOperationException("Simulated transient DB failure");
                    }
                    if (callCount >= 3)
                    {
                        cts.Cancel();
                    }

                    return Array.Empty<EnvironmentApiModel>();
                });

            using var sut = CreateSut(TimeSpan.FromMilliseconds(20));

            await sut.StartAsync(cts.Token);
            await Task.Delay(60);
            await sut.StopAsync(CancellationToken.None);

            Assert.IsTrue(callCount >= 2);
        }

        [TestMethod]
        public async Task ReapExpiredEnvironmentsAsync_MultiProjectDestroy_AssignsSharedCorrelationIdAndBackfillsSiblingIds()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 50,
                EnvironmentName = "eph-multi-corr",
                IsEphemeral = true,
                EnvironmentIsProd = false
            };
            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), true)
                .Returns(new[] { env });
            _environmentsPersistentSource.GetMappedProjects("eph-multi-corr").Returns(new[]
            {
                new ProjectApiModel { ProjectId = 1, ProjectName = "ProjA" },
                new ProjectApiModel { ProjectId = 2, ProjectName = "ProjB" }
            });
            _projectsPersistentSource.GetComponentsForProject(1).Returns(new[]
            {
                new ComponentApiModel { ComponentId = 10, ComponentName = "CompA", ComponentType = ComponentType.Terraform, IsEnabled = true }
            });
            _projectsPersistentSource.GetComponentsForProject(2).Returns(new[]
            {
                new ComponentApiModel { ComponentId = 20, ComponentName = "CompB", ComponentType = ComponentType.Terraform, IsEnabled = true }
            });
            _requestsPersistentSource.GetProvisionedComponentIdsForEnvironment(50).Returns(new[] { 10, 20 });
            _requestsPersistentSource.GetProvisionedProjectsForComponent(50, 10).Returns(new[] { "ProjA" });
            _requestsPersistentSource.GetProvisionedProjectsForComponent(50, 20).Returns(new[] { "ProjB" });

            var submitted = new List<DeploymentRequest>();
            var nextIds = new Queue<int>(new[] { 9001, 9005 }); // Non-adjacent interleaved IDs
            _requestsPersistentSource.SubmitRequest(Arg.Do<DeploymentRequest>(r => submitted.Add(r)))
                .Returns(_ => nextIds.Dequeue());
            _requestsPersistentSource.GetRequest(9001).Returns(new DeploymentRequestApiModel
            {
                Id = 9001,
                EnvironmentName = "eph-multi-corr",
                RequestDetails = new DeploymentRequestDetailSerializer().Serialize(new DeploymentRequestDetail
                {
                    EnvironmentName = "eph-multi-corr",
                    Components = new List<string> { "CompB" },
                    Properties = new List<PropertyPair>()
                })
            });

            using var sut = CreateSut();
            await sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);

            Assert.HasCount(2, submitted);
            var corr0 = new DeploymentRequestDetailSerializer().Deserialize(submitted[0].RequestDetails)
                .Properties?.FirstOrDefault(p => p.Name == EphemeralEnvironmentReaper.DestroyBatchCorrelationPropertyName)?.Value;
            var corr1 = new DeploymentRequestDetailSerializer().Deserialize(submitted[1].RequestDetails)
                .Properties?.FirstOrDefault(p => p.Name == EphemeralEnvironmentReaper.DestroyBatchCorrelationPropertyName)?.Value;
            Assert.IsFalse(string.IsNullOrWhiteSpace(corr0));
            Assert.AreEqual(corr0, corr1);
            _requestsPersistentSource.Received(1).UpdateRequestDetails(
                9001,
                Arg.Is<string>(xml => xml.Contains("<Value>9005</Value>", StringComparison.Ordinal)));
        }

        [TestMethod]
        public async Task SendTeamsTeardownAlertAsync_WhenTeamsSendThrows_FallsBackToActiveNonTeamsSink()
        {
            var teamsClient = Substitute.For<Dorc.Monitor.Notifications.Teams.ITeamsConversationClient>();
            var adSearcher = Substitute.For<Dorc.Core.Interfaces.IActiveDirectorySearcher>();
            var teamsOpts = new Dorc.Monitor.Notifications.Teams.TeamsBotOptions { Enabled = true };
            var fallbackSink = Substitute.For<Dorc.Monitor.Notifications.IDeploymentNotificationSink>();
            fallbackSink.IsActive.Returns(true);
            fallbackSink.UsesTeamsChannel.Returns(false);

            adSearcher.GetUserData("owner@example.com").Returns(new UserElementApiModel { Pid = "S-1-5-21-99" });
            teamsClient.CreateConversationAsync("S-1-5-21-99", Arg.Any<CancellationToken>())
                .Returns<Task<string>>(_ => throw new InvalidOperationException("Teams outage"));

            var env = new EnvironmentApiModel
            {
                EnvironmentId = 91,
                EnvironmentName = "eph-teams-fallback",
                Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "owner@example.com" }
            };

            var delivered = await LoggingTeardownFailureAlertPublisher.SendTeamsTeardownAlertAsync(
                teamsClient,
                adSearcher,
                teamsOpts,
                env,
                "destroy failed",
                CancellationToken.None,
                fallbackSink,
                logger: Substitute.For<ILogger>());

            Assert.IsTrue(delivered);
            await fallbackSink.Received(1).NotifyRequestCompletedAsync(
                Arg.Any<DeploymentRequestApiModel>(),
                Arg.Any<string>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<DateTimeOffset>());
        }

        [TestMethod]
        public async Task ReapExpiredEnvironmentsAsync_EmptyPlanAndDeleteFails_TransitionsToTeardownFailedAndAlerts()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 201,
                EnvironmentName = "eph-empty-delete-fail",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-10)
            };
            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), true)
                .Returns(new[] { env });
            _environmentsPersistentSource.GetMappedProjects(env.EnvironmentName)
                .Returns(Array.Empty<ProjectApiModel>());
            _environmentsPersistentSource.DeleteEnvironmentInternal(env.EnvironmentId)
                .Returns(false);

            var alertPublisher = Substitute.For<ITeardownFailureAlertPublisher>();
            alertPublisher.PublishTeardownFailureAlertAsync(env, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(true));

            using var sut = CreateSut(alertPublisher: alertPublisher);
            await sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);

            _environmentsPersistentSource.Received(1).UpdateEphemeralState(env.EnvironmentId, EphemeralEnvironmentStates.TeardownFailed);
            _environmentsPersistentSource.DidNotReceive().UpdateEphemeralState(env.EnvironmentId, EphemeralEnvironmentStates.TornDown);
            await alertPublisher.Received(1).PublishTeardownFailureAlertAsync(
                env,
                Arg.Is<string>(r => r.Contains("Failed to delete", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>());
        }

        [TestMethod]
        public async Task ReapExpiredEnvironmentsAsync_CooperativeCancellation_RethrowsWithoutMarkingTeardownFailed()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 202,
                EnvironmentName = "eph-cancel-shutdown",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-10)
            };
            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), true)
                .Returns(new[] { env });

            using var cts = new CancellationTokenSource();
            var activityReader = Substitute.For<IEphemeralRequestActivityReader>();
            activityReader.GetNonTerminalRequestsForEnvironment(env.EnvironmentName, null)
                .Returns(_ =>
                {
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                });

            using var sut = CreateSut(requestActivityReader: activityReader);
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, cts.Token));

            _environmentsPersistentSource.DidNotReceive().UpdateEphemeralState(env.EnvironmentId, EphemeralEnvironmentStates.TeardownFailed);
        }

        [TestMethod]
        public async Task ReapExpiredEnvironmentsAsync_PostClaimSnapshotCatchesRequestThatBecameActiveAfterPreClaimRead()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 203,
                EnvironmentName = "eph-post-claim-race",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.TearingDown,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-10)
            };
            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), true)
                .Returns(new[] { env });

            var lateActiveRequest = new DeploymentRequestApiModel
            {
                Id = 8801,
                EnvironmentName = env.EnvironmentName,
                Status = DeploymentRequestStatus.Running.ToString(),
                RequestDetails = "<DeploymentRequestDetail />"
            };
            var preClaimSnapshot = Array.Empty<DeploymentRequestApiModel>();
            var postClaimSnapshot = new[] { lateActiveRequest };

            var activityReader = Substitute.For<IEphemeralRequestActivityReader>();
            activityReader.GetNonTerminalRequestsForEnvironment(env.EnvironmentName, null)
                .Returns(preClaimSnapshot, postClaimSnapshot);
            activityReader.HasActiveDestroyRequest(env.EnvironmentName, preClaimSnapshot).Returns(false);
            activityReader.SelectInFlightNonDestroyRequests(env.EnvironmentName, postClaimSnapshot)
                .Returns(new[]
                {
                    new InFlightNonDestroyRequestDecision(
                        lateActiveRequest,
                        DeploymentRequestStatus.Cancelling,
                        RequiresWaitForCancellation: true)
                });
            activityReader.HasInFlightCancellingNonDestroyRequests(env.EnvironmentName, postClaimSnapshot).Returns(true);

            using var sut = CreateSut(requestActivityReader: activityReader);
            await sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);

            // Must have taken a fresh post-claim snapshot and post-cancel re-read (3 calls total: pre-claim guard + post-claim + post-cancel)
            activityReader.Received(3).GetNonTerminalRequestsForEnvironment(env.EnvironmentName, null);
            _requestsPersistentSource.Received(1).UpdateRequestStatus(
                8801,
                DeploymentRequestStatus.Cancelling,
                EphemeralEnvironmentReaper.ReaperActor,
                Arg.Any<DateTimeOffset>());
            _environmentsPersistentSource.Received(1).RenewEphemeralTeardownClaim(env.EnvironmentId, Arg.Any<DateTime>());
            _environmentsPersistentSource.DidNotReceive().DeleteEnvironmentInternal(env.EnvironmentId);
            _requestsPersistentSource.DidNotReceive().SubmitRequest(Arg.Any<DeploymentRequest>());
        }

        [TestMethod]
        public async Task ReapExpiredEnvironmentsAsync_CancellationTokenCancelsMidBatchSubmission()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 204,
                EnvironmentName = "eph-mid-batch-cancel",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-10)
            };
            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), true)
                .Returns(new[] { env });

            var batch1 = new EphemeralTeardownBatch(
                new ProjectApiModel { ProjectId = 1, ProjectName = "ProjA" },
                new[] { new ComponentApiModel { ComponentId = 10, ComponentName = "CompA", ComponentType = ComponentType.Terraform, IsEnabled = true } });
            var batch2 = new EphemeralTeardownBatch(
                new ProjectApiModel { ProjectId = 2, ProjectName = "ProjB" },
                new[] { new ComponentApiModel { ComponentId = 20, ComponentName = "CompB", ComponentType = ComponentType.Terraform, IsEnabled = true } });

            var planner = Substitute.For<IEphemeralTeardownPlanner>();
            planner.ResolveTeardownPlan(env, null, true)
                .Returns(new EphemeralTeardownPlan(new[] { batch1, batch2 }, false));
            planner.BuildDestroyBatchProperties(
                    Arg.Any<int>(),
                    Arg.Any<EphemeralTeardownBatch>(),
                    Arg.Any<IReadOnlyList<RequestProperty>?>(),
                    Arg.Any<int>(),
                    Arg.Any<bool>(),
                    Arg.Any<string?>(),
                    Arg.Any<IReadOnlyList<int>?>())
                .Returns(new List<RequestProperty>());

            using var cts = new CancellationTokenSource();
            var submitCount = 0;
            _requestsPersistentSource.SubmitRequest(Arg.Any<DeploymentRequest>())
                .Returns(_ =>
                {
                    submitCount++;
                    cts.Cancel();
                    return 9101;
                });

            using var sut = CreateSut(teardownPlanner: planner);
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, cts.Token));

            Assert.AreEqual(1, submitCount);
            _environmentsPersistentSource.DidNotReceive().UpdateEphemeralState(env.EnvironmentId, EphemeralEnvironmentStates.TeardownFailed);
        }

        [TestMethod]
        public async Task ReapExpiredEnvironmentsAsync_PartialBatchSubmissionFailure_KeepsTearingDownWithoutMarkingTeardownFailed()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 205,
                EnvironmentName = "eph-partial-batch-fail",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-10)
            };
            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), true)
                .Returns(new[] { env });

            var batch1 = new EphemeralTeardownBatch(
                new ProjectApiModel { ProjectId = 1, ProjectName = "ProjA" },
                new[] { new ComponentApiModel { ComponentId = 10, ComponentName = "CompA", ComponentType = ComponentType.Terraform, IsEnabled = true } });
            var batch2 = new EphemeralTeardownBatch(
                new ProjectApiModel { ProjectId = 2, ProjectName = "ProjB" },
                new[] { new ComponentApiModel { ComponentId = 20, ComponentName = "CompB", ComponentType = ComponentType.Terraform, IsEnabled = true } });

            var planner = Substitute.For<IEphemeralTeardownPlanner>();
            planner.ResolveTeardownPlan(env, null, true)
                .Returns(new EphemeralTeardownPlan(new[] { batch1, batch2 }, false));
            planner.BuildDestroyBatchProperties(
                    Arg.Any<int>(),
                    Arg.Any<EphemeralTeardownBatch>(),
                    Arg.Any<IReadOnlyList<RequestProperty>?>(),
                    Arg.Any<int>(),
                    Arg.Any<bool>(),
                    Arg.Any<string?>(),
                    Arg.Any<IReadOnlyList<int>?>())
                .Returns(new List<RequestProperty>());

            var nextIds = new Queue<int>(new[] { 9201, 0 });
            _requestsPersistentSource.SubmitRequest(Arg.Any<DeploymentRequest>())
                .Returns(_ => nextIds.Dequeue());

            using var sut = CreateSut(teardownPlanner: planner);
            await sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);

            _environmentsPersistentSource.DidNotReceive().UpdateEphemeralState(env.EnvironmentId, EphemeralEnvironmentStates.TeardownFailed);
            _environmentsPersistentSource.Received(1).RenewEphemeralTeardownClaim(env.EnvironmentId, Arg.Any<DateTime>());
        }

        [TestMethod]
        public async Task ReapExpiredEnvironmentsAsync_TeardownFailedWithActiveDestroy_SkipsRetryClaim()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 206,
                EnvironmentName = "eph-failed-active-destroy",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.TeardownFailed,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-10)
            };
            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), true)
                .Returns(new[] { env });

            var destroyXml = new DeploymentRequestDetailSerializer().Serialize(new DeploymentRequestDetail
            {
                EnvironmentName = env.EnvironmentName,
                Components = new List<string> { "CompA" },
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue)
                }
            });
            _requestsPersistentSource.GetRequestsForEnvironmentWithStatuses(
                    env.EnvironmentName,
                    Arg.Any<IReadOnlyCollection<DeploymentRequestStatus>>(),
                    true)
                .Returns(new[]
                {
                    new DeploymentRequestApiModel
                    {
                        Id = 9301,
                        EnvironmentName = env.EnvironmentName,
                        Status = DeploymentRequestStatus.Running.ToString(),
                        RequestDetails = destroyXml
                    }
                });

            using var sut = CreateSut();
            await sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);

            _environmentsPersistentSource.DidNotReceive().TryClaimEphemeralEnvironmentForTeardown(
                env.EnvironmentId,
                Arg.Any<bool>(),
                Arg.Any<DateTime>(),
                out Arg.Any<string?>(),
                Arg.Any<bool>(),
                Arg.Any<DateTime?>());
            _requestsPersistentSource.DidNotReceive().SubmitRequest(Arg.Any<DeploymentRequest>());
        }

        [TestMethod]
        public async Task EphemeralTeardownAlertDispatcher_ConcurrentEmitAndPrune_IsThreadSafe()
        {
            var publisher = Substitute.For<ITeardownFailureAlertPublisher>();
            publisher.PublishTeardownFailureAlertAsync(
                    Arg.Any<EnvironmentApiModel>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    await Task.Yield();
                    return true;
                });

            var dispatcher = new EphemeralTeardownAlertDispatcher(
                Substitute.For<ILogger<EphemeralTeardownAlertDispatcher>>(),
                publisher);

            var environments = Enumerable.Range(1, 64)
                .Select(i => new EnvironmentApiModel
                {
                    EnvironmentId = i,
                    EnvironmentName = $"eph-concurrent-{i}",
                    IsEphemeral = true,
                    EphemeralState = EphemeralEnvironmentStates.TeardownFailed
                })
                .ToList();

            var tasks = new List<Task>();
            for (var worker = 0; worker < 8; worker++)
            {
                var capturedWorker = worker;
                tasks.Add(Task.Run(async () =>
                {
                    foreach (var env in environments)
                    {
                        await dispatcher.EmitTeardownFailedAlertOnceAsync(env, $"failure-{capturedWorker}", CancellationToken.None);
                    }

                    await dispatcher.EmitAlertsForTeardownFailedEnvironmentsAsync(
                        environments.Take(32).ToList(),
                        CancellationToken.None);
                }));
            }

            await Task.WhenAll(tasks);

            // Re-emitting for an environment still in the retained set must be a no-op (already alerted)
            var alertCountBefore = publisher.ReceivedCalls().Count();
            await dispatcher.EmitTeardownFailedAlertOnceAsync(environments[0], "repeat", CancellationToken.None);
            Assert.AreEqual(alertCountBefore, publisher.ReceivedCalls().Count());
        }

        [TestMethod]
        public async Task EphemeralTeardownAlertDispatcher_OverlappingCallsForSameEnvironment_InvokesPublisherOnlyOnce()
        {
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var publishEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var publishCount = 0;

            var publisher = Substitute.For<ITeardownFailureAlertPublisher>();
            publisher.PublishTeardownFailureAlertAsync(
                    Arg.Any<EnvironmentApiModel>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    Interlocked.Increment(ref publishCount);
                    publishEntered.TrySetResult(true);
                    return await gate.Task;
                });

            var dispatcher = new EphemeralTeardownAlertDispatcher(
                Substitute.For<ILogger<EphemeralTeardownAlertDispatcher>>(),
                publisher);

            var env = new EnvironmentApiModel
            {
                EnvironmentId = 9501,
                EnvironmentName = "eph-overlapping-alert",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.TeardownFailed
            };

            var firstCall = dispatcher.EmitTeardownFailedAlertOnceAsync(env, "failure-1", CancellationToken.None);
            try
            {
                await publishEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // Second overlapping call while first is still awaiting publisher must skip immediately
                var secondCall = dispatcher.EmitTeardownFailedAlertOnceAsync(env, "failure-2", CancellationToken.None);
                await secondCall.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                gate.TrySetResult(true);
            }

            await firstCall.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(1, publishCount);
            await publisher.Received(1).PublishTeardownFailureAlertAsync(
                Arg.Is<EnvironmentApiModel>(e => e.EnvironmentId == 9501),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>());
        }

        [TestMethod]
        public async Task EphemeralTeardownAlertDispatcher_PruneAndReenterWhilePriorEpisodeGated_DeliversNewEpisodeAlert()
        {
            var firstGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var publishCount = 0;

            var publisher = Substitute.For<ITeardownFailureAlertPublisher>();
            publisher.PublishTeardownFailureAlertAsync(
                    Arg.Any<EnvironmentApiModel>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    var callIndex = Interlocked.Increment(ref publishCount);
                    if (callIndex == 1)
                    {
                        firstEntered.TrySetResult(true);
                        return await firstGate.Task;
                    }

                    return true;
                });

            var dispatcher = new EphemeralTeardownAlertDispatcher(
                Substitute.For<ILogger<EphemeralTeardownAlertDispatcher>>(),
                publisher);

            var env = new EnvironmentApiModel
            {
                EnvironmentId = 9502,
                EnvironmentName = "eph-episode-generation",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.TeardownFailed
            };

            var firstEpisodeCall = dispatcher.EmitTeardownFailedAlertOnceAsync(env, "episode-1", CancellationToken.None);
            try
            {
                await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // Prune while episode 1's publisher call is still in flight
                await dispatcher.EmitAlertsForTeardownFailedEnvironmentsAsync(
                    Array.Empty<EnvironmentApiModel>(),
                    CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

                // Re-enter TeardownFailed in a new episode while episode 1 is still gated -> MUST deliver a new alert
                await dispatcher.EmitTeardownFailedAlertOnceAsync(env, "episode-2", CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                firstGate.TrySetResult(true);
            }

            await firstEpisodeCall.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(2, publishCount);
            await publisher.Received(2).PublishTeardownFailureAlertAsync(
                Arg.Is<EnvironmentApiModel>(e => e.EnvironmentId == 9502),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>());
        }

        [TestMethod]
        public async Task ReapExpiredEnvironmentsAsync_PostCancelRereadDetectsActiveRequest_DefersWithoutSubmittingDestroy()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 9601,
                EnvironmentName = "eph-post-cancel-active",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5)
            };
            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), true)
                .Returns(new[] { env });
            _environmentsPersistentSource.TryClaimEphemeralEnvironmentForTeardown(
                    env.EnvironmentId,
                    true,
                    Arg.Any<DateTime>(),
                    out Arg.Any<string?>(),
                    false,
                    Arg.Any<DateTime?>())
                .Returns(true);

            var applyXml = new DeploymentRequestDetailSerializer().Serialize(new DeploymentRequestDetail
            {
                EnvironmentName = env.EnvironmentName,
                Components = new List<string> { "CompA" }
            });
            var callCount = 0;
            _requestsPersistentSource.GetRequestsForEnvironmentWithStatuses(
                    env.EnvironmentName,
                    Arg.Any<IReadOnlyCollection<DeploymentRequestStatus>>(),
                    true)
                .Returns(_ =>
                {
                    callCount++;
                    // Post-claim sees nothing; post-cancel re-read sees a newly started Running request
                    if (callCount < 2)
                    {
                        return Array.Empty<DeploymentRequestApiModel>();
                    }

                    return new[]
                    {
                        new DeploymentRequestApiModel
                        {
                            Id = 96011,
                            EnvironmentName = env.EnvironmentName,
                            Status = DeploymentRequestStatus.Running.ToString(),
                            RequestDetails = applyXml
                        }
                    };
                });

            using var sut = CreateSut();
            await sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);

            Assert.AreEqual(2, callCount);
            _environmentsPersistentSource.Received(1).RenewEphemeralTeardownClaim(env.EnvironmentId, Arg.Any<DateTime>());
            _requestsPersistentSource.DidNotReceive().SubmitRequest(Arg.Any<DeploymentRequest>());
            _environmentsPersistentSource.DidNotReceive().DeleteEnvironmentInternal(env.EnvironmentId);
        }

        [TestMethod]
        public async Task ReapExpiredEnvironmentsAsync_RetainWithForceDeleteNoComponentsSentinel_DeletesEmptyPlanAndPreservesSentinelOnPartialBatch()
        {
            // 1) Empty teardown plan with RetainWithForceDeleteNoComponentsExpiryUtc sentinel -> deletes metadata instead of retaining
            var emptyEnv = new EnvironmentApiModel
            {
                EnvironmentId = 9701,
                EnvironmentName = "eph-force-delete-empty",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.TearingDown,
                ExpiresAtUtc = EphemeralTeardownSentinels.RetainWithForceDeleteNoComponentsExpiryUtc
            };
            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), true)
                .Returns(new[] { emptyEnv });
            _environmentsPersistentSource.GetMappedProjects(emptyEnv.EnvironmentName)
                .Returns(Array.Empty<ProjectApiModel>());
            _environmentsPersistentSource.DeleteEnvironmentInternal(emptyEnv.EnvironmentId).Returns(true);

            using var sut = CreateSut();
            await sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);

            _environmentsPersistentSource.Received(1).DeleteEnvironmentInternal(emptyEnv.EnvironmentId);
            _environmentsPersistentSource.DidNotReceive().UpdateEphemeralState(emptyEnv.EnvironmentId, EphemeralEnvironmentStates.TornDown);

            // 2) Partial-batch failure with RetainWithForceDeleteNoComponentsExpiryUtc -> preserves sentinel on UpdateEphemeralState(TeardownFailed, sentinel)
            var partialEnv = new EnvironmentApiModel
            {
                EnvironmentId = 9702,
                EnvironmentName = "eph-force-delete-partial",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.TearingDown,
                ExpiresAtUtc = EphemeralTeardownSentinels.RetainWithForceDeleteNoComponentsExpiryUtc
            };
            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), true)
                .Returns(new[] { partialEnv });
            _environmentsPersistentSource.GetMappedProjects(partialEnv.EnvironmentName)
                .Returns(new[]
                {
                    new ProjectApiModel { ProjectId = 971, ProjectName = "Proj1" },
                    new ProjectApiModel { ProjectId = 972, ProjectName = "Proj2" }
                });
            _requestsPersistentSource.GetProvisionedComponentIdsForEnvironment(partialEnv.EnvironmentId)
                .Returns((IReadOnlyList<int>)null!);
            _projectsPersistentSource.GetComponentsForProject(971).Returns(new[]
            {
                new ComponentApiModel { ComponentId = 1, ComponentName = "C1", ComponentType = ComponentType.Terraform, IsEnabled = true }
            });
            _projectsPersistentSource.GetComponentsForProject(972).Returns(new[]
            {
                new ComponentApiModel { ComponentId = 2, ComponentName = "C2", ComponentType = ComponentType.Terraform, IsEnabled = true }
            });
            var submitAttempt = 0;
            _requestsPersistentSource.SubmitRequest(Arg.Any<DeploymentRequest>())
                .Returns(_ => ++submitAttempt == 1 ? 97001 : 0);

            await sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);

            _environmentsPersistentSource.Received(1).TryClaimEphemeralEnvironmentForTeardown(
                partialEnv.EnvironmentId,
                true,
                Arg.Any<DateTime>(),
                out Arg.Any<string?>(),
                true,
                EphemeralTeardownSentinels.RetainWithForceDeleteNoComponentsExpiryUtc);
            _environmentsPersistentSource.Received(1).RenewEphemeralTeardownClaim(
                partialEnv.EnvironmentId,
                Arg.Any<DateTime>());
            _environmentsPersistentSource.DidNotReceive().UpdateEphemeralState(
                partialEnv.EnvironmentId,
                EphemeralEnvironmentStates.TearingDown,
                Arg.Any<DateTime?>());
        }

        [TestMethod]
        public async Task ReapExpiredEnvironmentsAsync_PartialBatchFailureAfterEarlierBatchTeardownFailed_DoesNotOverwriteTeardownFailed()
        {
            var currentState = EphemeralEnvironmentStates.Ready;
            var partialEnv = new EnvironmentApiModel
            {
                EnvironmentId = 9703,
                EnvironmentName = "eph-partial-teardown-failed-race",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5)
            };

            _environmentsPersistentSource.GetExpiredEphemeralEnvironments(Arg.Any<DateTime>(), true)
                .Returns(new[] { partialEnv });
            _environmentsPersistentSource.TryClaimEphemeralEnvironmentForTeardown(
                    partialEnv.EnvironmentId,
                    true,
                    Arg.Any<DateTime>(),
                    out Arg.Any<string?>(),
                    false,
                    EphemeralTeardownSentinels.DeleteMetadataExpiryUtc)
                .Returns(_ =>
                {
                    currentState = EphemeralEnvironmentStates.TearingDown;
                    return true;
                });
            _environmentsPersistentSource.RenewEphemeralTeardownClaim(partialEnv.EnvironmentId, Arg.Any<DateTime>())
                .Returns(_ => string.Equals(currentState, EphemeralEnvironmentStates.TearingDown, StringComparison.OrdinalIgnoreCase));
            _environmentsPersistentSource.GetMappedProjects(partialEnv.EnvironmentName)
                .Returns(new[]
                {
                    new ProjectApiModel { ProjectId = 973, ProjectName = "ProjA" },
                    new ProjectApiModel { ProjectId = 974, ProjectName = "ProjB" }
                });
            _requestsPersistentSource.GetProvisionedComponentIdsForEnvironment(partialEnv.EnvironmentId)
                .Returns((IReadOnlyList<int>)null!);
            _projectsPersistentSource.GetComponentsForProject(973).Returns(new[]
            {
                new ComponentApiModel { ComponentId = 11, ComponentName = "CA", ComponentType = ComponentType.Terraform, IsEnabled = true }
            });
            _projectsPersistentSource.GetComponentsForProject(974).Returns(new[]
            {
                new ComponentApiModel { ComponentId = 12, ComponentName = "CB", ComponentType = ComponentType.Terraform, IsEnabled = true }
            });

            var submitAttempt = 0;
            _requestsPersistentSource.SubmitRequest(Arg.Any<DeploymentRequest>())
                .Returns(_ =>
                {
                    if (++submitAttempt == 1)
                    {
                        // Simulate earlier batch already failing and moving environment to TeardownFailed
                        currentState = EphemeralEnvironmentStates.TeardownFailed;
                        return 97301;
                    }

                    return 0;
                });

            using var sut = CreateSut();
            await sut.ReapExpiredEnvironmentsAsync(DateTime.UtcNow, CancellationToken.None);

            Assert.AreEqual(EphemeralEnvironmentStates.TeardownFailed, currentState);
            _environmentsPersistentSource.Received(1).RenewEphemeralTeardownClaim(
                partialEnv.EnvironmentId,
                Arg.Any<DateTime>());
            _environmentsPersistentSource.DidNotReceive().UpdateEphemeralState(
                partialEnv.EnvironmentId,
                EphemeralEnvironmentStates.TearingDown,
                Arg.Any<DateTime?>());
            _environmentsPersistentSource.DidNotReceive().UpdateEphemeralState(
                partialEnv.EnvironmentName,
                EphemeralEnvironmentStates.TearingDown,
                Arg.Any<DateTime?>());
        }

        [TestMethod]
        public async Task SubmitDestroyBatchesAsync_PowerShellBatch_UsesIncarnationPinnedProvisionRequestAndPreservesAuthoritativeSharedHostsAndOverrides()
        {
            var serializer = new DeploymentRequestDetailSerializer();
            var serversSource = Substitute.For<IServersPersistentSource>();
            serversSource.GetServersForEnvId(42).Returns(new[]
            {
                new ServerApiModel { ServerId = 1, Name = "shared-vm-01.corp" }
            });
            var databasesSource = Substitute.For<IDatabasesPersistentSource>();
            databasesSource.GetDatabasesForEnvId(42).Returns(new[]
            {
                new DatabaseApiModel { Id = 2, Name = "SharedDb", ServerName = "shared-sql-01.corp" }
            });

            var env = new EnvironmentApiModel
            {
                EnvironmentId = 9801,
                EnvironmentName = "eph-ps-reap",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                ParentId = 42,
                EphemeralState = EphemeralEnvironmentStates.TearingDown
            };
            var project = new ProjectApiModel { ProjectId = 77, ProjectName = "PsProject" };
            var psComponent = new ComponentApiModel
            {
                ComponentId = 7701,
                ComponentName = "PS-Provision-Teardown",
                ComponentType = ComponentType.PowerShell,
                IsEnabled = true
            };
            var batch = new EphemeralTeardownBatch(project, new[] { psComponent });

            var priorProvisionXml = serializer.Serialize(new DeploymentRequestDetail
            {
                EnvironmentName = env.EnvironmentName,
                Components = new List<string> { psComponent.ComponentName },
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.EphemeralOperationPropertyName, TerraformDestroyOperationConstants.EphemeralOperationProvisionValue),
                    new(TerraformDestroyOperationConstants.InheritedSharedHostNamesPropertyName, "catalog-shared.corp"),
                    new("VmPrefix", "eph-9801"),
                    new("PS-Provision-Teardown:ScopedOnly", "skip-me")
                }
            });

            _requestsPersistentSource.GetProvisionedRequestPropertiesForEnvironment(9801, "PsProject")
                .Returns(Array.Empty<RequestProperty>());
            _requestsPersistentSource.GetLatestAppliedRequestForEnvironment("eph-ps-reap", "PsProject", 7701)
                .Returns((DeploymentRequestApiModel?)null);
            _requestsPersistentSource.FindLatestNonDestroyPowerShellProvisionRequest("eph-ps-reap", "PsProject", 9801)
                .Returns(new DeploymentRequestApiModel
                {
                    Id = 4401,
                    Project = "PsProject",
                    EnvironmentName = "eph-ps-reap",
                    BuildNumber = "2026.12.23.1",
                    BuildUri = "vstfs:///Build/Build/4401",
                    DropLocation = "C:\\Drops\\4401",
                    RequestDetails = priorProvisionXml
                });

            DeploymentRequest? submittedRequest = null;
            _requestsPersistentSource.SubmitRequest(Arg.Do<DeploymentRequest>(r => submittedRequest = r))
                .Returns(98100);

            var submitter = new EphemeralDestroyBatchSubmitter(
                Substitute.For<ILogger<EphemeralDestroyBatchSubmitter>>(),
                _requestsPersistentSource,
                _environmentTemplatesPersistentSource,
                serializer,
                _teardownPlanner,
                serversSource,
                databasesSource);

            var result = await submitter.SubmitDestroyBatchesAsync(
                env,
                new[] { batch },
                retainMetadataAfterTeardown: false,
                actor: "system:reaper");

            Assert.IsNull(result.Failure);
            CollectionAssert.AreEqual(new[] { 98100 }, result.SubmittedRequestIds.ToList());
            _requestsPersistentSource.Received(1).FindLatestNonDestroyPowerShellProvisionRequest(
                "eph-ps-reap",
                "PsProject",
                9801);
            Assert.IsNotNull(submittedRequest);
            Assert.AreEqual("2026.12.23.1", submittedRequest.BuildNumber);

            var detail = serializer.Deserialize(submittedRequest.RequestDetails);
            Assert.AreEqual("C:\\Drops\\4401", detail.BuildDetail.DropLocation);
            Assert.AreEqual("vstfs:///Build/Build/4401", detail.BuildDetail.Uri);

            var propByName = detail.Properties.ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
            Assert.AreEqual("eph-9801", propByName["VmPrefix"]);
            Assert.IsFalse(propByName.ContainsKey("PS-Provision-Teardown:ScopedOnly"));
            Assert.AreEqual(
                TerraformDestroyOperationConstants.EphemeralOperationDestroyValue,
                propByName[TerraformDestroyOperationConstants.EphemeralOperationPropertyName]);
            Assert.AreEqual(
                "catalog-shared.corp,shared-sql-01.corp,shared-vm-01.corp",
                propByName[TerraformDestroyOperationConstants.InheritedSharedHostNamesPropertyName]);
        }

        [TestMethod]
        public async Task SubmitDestroyBatchesAsync_PowerShellBatch_SkipsSensitiveAndSecurePropertiesFromPriorProvisionRequest()
        {
            var serializer = new DeploymentRequestDetailSerializer();
            var propertiesSource = Substitute.For<IPropertiesPersistentSource>();
            propertiesSource.IsPropertySecure("DbAdminSecret").Returns(true);
            propertiesSource.IsPropertySecure("VmPrefix").Returns(false);

            var env = new EnvironmentApiModel
            {
                EnvironmentId = 9802,
                EnvironmentName = "eph-ps-sensitive-skip",
                IsEphemeral = true,
                EnvironmentIsProd = false,
                EphemeralState = EphemeralEnvironmentStates.TearingDown
            };
            var project = new ProjectApiModel { ProjectId = 78, ProjectName = "PsProject" };
            var psComponent = new ComponentApiModel
            {
                ComponentId = 7801,
                ComponentName = "PS-Teardown",
                ComponentType = ComponentType.PowerShell,
                IsEnabled = true
            };
            var batch = new EphemeralTeardownBatch(project, new[] { psComponent });

            var priorProvisionXml = serializer.Serialize(new DeploymentRequestDetail
            {
                EnvironmentName = env.EnvironmentName,
                Components = new List<string> { psComponent.ComponentName },
                Properties = new List<PropertyPair>
                {
                    new("VmPrefix", "eph-9802"),
                    new("InlineToken", "s3cr3t-token") { IsSensitive = true },
                    new("DbAdminSecret", "s3cr3t-db-pw")
                }
            });

            _requestsPersistentSource.GetProvisionedRequestPropertiesForEnvironment(9802, "PsProject")
                .Returns(Array.Empty<RequestProperty>());
            _requestsPersistentSource.GetLatestAppliedRequestForEnvironment("eph-ps-sensitive-skip", "PsProject", 7801)
                .Returns((DeploymentRequestApiModel?)null);
            _requestsPersistentSource.FindLatestNonDestroyPowerShellProvisionRequest("eph-ps-sensitive-skip", "PsProject", 9802)
                .Returns(new DeploymentRequestApiModel
                {
                    Id = 4402,
                    Project = "PsProject",
                    EnvironmentName = "eph-ps-sensitive-skip",
                    BuildNumber = "2026.12.23.2",
                    BuildUri = "vstfs:///Build/Build/4402",
                    DropLocation = "C:\\Drops\\4402",
                    RequestDetails = priorProvisionXml
                });

            DeploymentRequest? submittedRequest = null;
            _requestsPersistentSource.SubmitRequest(Arg.Do<DeploymentRequest>(r => submittedRequest = r))
                .Returns(98200);

            var submitter = new EphemeralDestroyBatchSubmitter(
                Substitute.For<ILogger<EphemeralDestroyBatchSubmitter>>(),
                _requestsPersistentSource,
                _environmentTemplatesPersistentSource,
                serializer,
                _teardownPlanner,
                propertiesPersistentSource: propertiesSource);

            var result = await submitter.SubmitDestroyBatchesAsync(
                env,
                new[] { batch },
                retainMetadataAfterTeardown: false,
                actor: "system:reaper");

            Assert.IsNull(result.Failure);
            Assert.IsNotNull(submittedRequest);
            var detail = serializer.Deserialize(submittedRequest.RequestDetails);
            Assert.IsTrue(detail.Properties.Any(p => p.Name == "VmPrefix" && p.Value == "eph-9802"));
            Assert.IsFalse(detail.Properties.Any(p => p.Name == "InlineToken"));
            Assert.IsFalse(detail.Properties.Any(p => p.Name == "DbAdminSecret"));
        }
    }
}
