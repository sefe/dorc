using Dorc.Api.Events;
using Dorc.Core.Events;
using Dorc.Core.Interfaces;
using Dorc.Core.Configuration;
using Dorc.Core.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using NSubstitute;
using System.Security.Claims;

namespace Dorc.Api.Tests.Events
{
    /// <summary>
    /// Covers the two thin API-side bridges between the Kafka substrate and
    /// the SignalR pipeline: the Kafka→SignalR result projection
    /// (<see cref="SignalRDeploymentResultBroadcaster"/>) and the
    /// dual-publish fallback adapter
    /// (<see cref="FallbackDeploymentEventPublisher"/>).
    /// </summary>
    [TestClass]
    public class DeploymentEventBridgeTests
    {
        private static DeploymentResultEventData ResultEvent(int requestId = 42) => new(
            ResultId: 7, RequestId: requestId, ComponentId: 1, Status: "Running",
            StartedTime: null, CompletedTime: null, Timestamp: DateTimeOffset.UtcNow);

        private static DeploymentRequestEventData RequestEvent(int requestId = 42) => new(
            RequestId: requestId, Status: "Pending",
            StartedTime: DateTimeOffset.UtcNow, CompletedTime: null, Timestamp: DateTimeOffset.UtcNow);

        private static (IHubContext<DeploymentsHub, IDeploymentsEventsClient> hub,
                        IDeploymentsEventsClient groupClient,
                        IDeploymentSubscriptionsGroupTracker tracker) HubFixture(string groupName)
        {
            var hub = Substitute.For<IHubContext<DeploymentsHub, IDeploymentsEventsClient>>();
            var clients = Substitute.For<IHubClients<IDeploymentsEventsClient>>();
            var groupClient = Substitute.For<IDeploymentsEventsClient>();
            hub.Clients.Returns(clients);
            clients.Group(groupName).Returns(groupClient);
            var tracker = Substitute.For<IDeploymentSubscriptionsGroupTracker>();
            return (hub, groupClient, tracker);
        }

        [TestMethod]
        public async Task Broadcaster_DispatchesToTheRequestSubscriptionGroup()
        {
            var (hub, groupClient, tracker) = HubFixture("deployments-42");
            tracker.GetGroupName(42).Returns("deployments-42");
            var sut = new SignalRDeploymentResultBroadcaster(hub, tracker);
            var ev = ResultEvent(42);

            await sut.BroadcastAsync(ev, CancellationToken.None);

            await groupClient.Received(1).OnDeploymentResultStatusChanged(ev);
        }

        [TestMethod]
        public async Task Broadcaster_UsesTrackerGroupNamePerRequestId()
        {
            var (hub, groupClient, tracker) = HubFixture("deployments-7");
            tracker.GetGroupName(7).Returns("deployments-7");
            var sut = new SignalRDeploymentResultBroadcaster(hub, tracker);

            await sut.BroadcastAsync(ResultEvent(7), CancellationToken.None);

            tracker.Received(1).GetGroupName(7);
            await groupClient.Received(1).OnDeploymentResultStatusChanged(
                Arg.Is<DeploymentResultEventData>(e => e.RequestId == 7));
        }

        [TestMethod]
        public async Task Fallback_NewRequest_ForwardsToDirectPublisher()
        {
            var hub = Substitute.For<IHubContext<DeploymentsHub, IDeploymentsEventsClient>>();
            var clients = Substitute.For<IHubClients<IDeploymentsEventsClient>>();
            var all = Substitute.For<IDeploymentsEventsClient>();
            hub.Clients.Returns(clients);
            clients.Group(DeploymentsHub.SubscribersGroupName).Returns(all);
            var tracker = Substitute.For<IDeploymentSubscriptionsGroupTracker>();
            var sut = new FallbackDeploymentEventPublisher(new DirectDeploymentEventPublisher(hub, tracker));
            var ev = RequestEvent();

            await sut.PublishNewRequestAsync(ev);

            await all.Received(1).OnDeploymentRequestStarted(ev);
        }

        [TestMethod]
        public async Task Fallback_RequestStatusChanged_ForwardsToSubscriptionGroup()
        {
            var (hub, groupClient, tracker) = HubFixture("deployments-42");
            tracker.GetGroupName(42).Returns("deployments-42");
            tracker.GetUnsubscribedConnections().Returns(new List<string>());
            var sut = new FallbackDeploymentEventPublisher(new DirectDeploymentEventPublisher(hub, tracker));
            var ev = RequestEvent(42);

            await sut.PublishRequestStatusChangedAsync(ev);

            await groupClient.Received(1).OnDeploymentRequestStatusChanged(ev);
        }

        [TestMethod]
        public async Task Fallback_ResultStatusChanged_ForwardsToDirectPublisher()
        {
            var hub = Substitute.For<IHubContext<DeploymentsHub, IDeploymentsEventsClient>>();
            var clients = Substitute.For<IHubClients<IDeploymentsEventsClient>>();
            var others = Substitute.For<IDeploymentsEventsClient>();
            hub.Clients.Returns(clients);
            var tracker = Substitute.For<IDeploymentSubscriptionsGroupTracker>();
            tracker.GetGroupName(42).Returns("deployments-42");
            clients.Group("deployments-42").Returns(others);
            var sut = new FallbackDeploymentEventPublisher(new DirectDeploymentEventPublisher(hub, tracker));
            var ev = ResultEvent(42);

            await sut.PublishResultStatusChangedAsync(ev);

            await others.Received(1).OnDeploymentResultStatusChanged(ev);
        }

        [TestMethod]
        public void ReferenceTokenSelector_HubsQueryStringAndAuthorizationHeader_ForwardsReferenceTokensOnly()
        {
            var selector = Dorc.Api.Security.ReferenceTokenSelector.ForwardReferenceToken("introspection");

            var hubRefCtx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            hubRefCtx.Request.Path = "/hubs/deployments";
            hubRefCtx.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString("?access_token=opaque_ref_token_without_dot");
            Assert.AreEqual("introspection", selector(hubRefCtx));

            var hubJwtCtx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            hubJwtCtx.Request.Path = "/hubs/deployments";
            hubJwtCtx.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString("?access_token=header.payload.signature");
            Assert.IsNull(selector(hubJwtCtx));

            var nonHubQueryCtx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            nonHubQueryCtx.Request.Path = "/RefDataProjects";
            nonHubQueryCtx.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString("?access_token=opaque_ref_token_without_dot");
            Assert.IsNull(selector(nonHubQueryCtx));

            var malformedHeaderCtx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            malformedHeaderCtx.Request.Headers["Authorization"] = "BearerOnlyOnePart";
            Assert.IsNull(selector(malformedHeaderCtx));
        }

        [TestMethod]
        public async Task DeploymentsHub_BroadcastMethodsAllowPublisherRoleWithoutAdmin()
        {
            var tracker = Substitute.For<IDeploymentSubscriptionsGroupTracker>();
            tracker.GetGroupName(42).Returns("req:42");
            tracker.GetUnsubscribedConnections(Arg.Any<string>()).Returns(new List<string>());
            var clients = Substitute.For<IHubCallerClients<IDeploymentsEventsClient>>();
            var recipients = Substitute.For<IDeploymentsEventsClient>();
            clients.OthersInGroup(DeploymentsHub.SubscribersGroupName).Returns(recipients);
            clients.GroupExcept("req:42", Arg.Any<IReadOnlyList<string>>()).Returns(recipients);
            clients.OthersInGroup("req:42").Returns(recipients);
            var hub = CreateHub(tracker, clients, PrincipalWithRole("Dorc.Monitor.Publish"));
            var requestEvent = RequestEvent(42);
            var resultEvent = ResultEvent(42);

            await hub.BroadcastNewRequestAsync(requestEvent);
            await hub.BroadcastRequestStatusChangedAsync(requestEvent);
            await hub.BroadcastResultStatusChangedAsync(resultEvent);

            await recipients.Received(1).OnDeploymentRequestStarted(requestEvent);
            await recipients.Received(1).OnDeploymentRequestStatusChanged(requestEvent);
            await recipients.Received(1).OnDeploymentResultStatusChanged(resultEvent);
        }

        [TestMethod]
        public async Task DeploymentsHub_BroadcastMethodsContinueToAllowAdminRole()
        {
            var tracker = Substitute.For<IDeploymentSubscriptionsGroupTracker>();
            var clients = Substitute.For<IHubCallerClients<IDeploymentsEventsClient>>();
            var recipients = Substitute.For<IDeploymentsEventsClient>();
            clients.OthersInGroup(DeploymentsHub.SubscribersGroupName).Returns(recipients);
            var hub = CreateHub(tracker, clients, PrincipalWithRole("Admin"));
            var requestEvent = RequestEvent(42);

            await hub.BroadcastNewRequestAsync(requestEvent);

            await recipients.Received(1).OnDeploymentRequestStarted(requestEvent);
        }

        [TestMethod]
        public async Task DeploymentsHub_PublisherOnlyCanPublishButCannotSubscribeOrReceiveEvents()
        {
            var tracker = new DeploymentSubscriptionsGroupTracker();
            var clients = Substitute.For<IHubCallerClients<IDeploymentsEventsClient>>();
            var subscribers = Substitute.For<IDeploymentsEventsClient>();
            clients.OthersInGroup(DeploymentsHub.SubscribersGroupName).Returns(subscribers);
            var hub = CreateHub(tracker, clients, PrincipalWithRole("Dorc.Monitor.Publish"), canSubscribe: false);
            hub.Groups = Substitute.For<IGroupManager>();

            await hub.OnConnectedAsync();
            await Assert.ThrowsExactlyAsync<HubException>(() => hub.JoinRequestGroup(42));
            await hub.BroadcastNewRequestAsync(RequestEvent());

            Assert.AreEqual(0, tracker.GetUnsubscribedConnections().Count);
            await hub.Groups.DidNotReceiveWithAnyArgs().AddToGroupAsync(default!, default!);
            await subscribers.Received(1).OnDeploymentRequestStarted(Arg.Any<DeploymentRequestEventData>());
            _ = clients.DidNotReceive().All;
            _ = clients.DidNotReceive().Others;
        }

        [TestMethod]
        public async Task DeploymentsHub_AuthorizedSubscriberJoinsBroadcastAndRequestGroups()
        {
            var tracker = new DeploymentSubscriptionsGroupTracker();
            var hub = CreateHub(tracker, Substitute.For<IHubCallerClients<IDeploymentsEventsClient>>(),
                PrincipalWithRole("Dorc.Api.Access"));
            hub.Groups = Substitute.For<IGroupManager>();

            await hub.OnConnectedAsync();
            CollectionAssert.Contains(tracker.GetUnsubscribedConnections().ToList(), "connection-1");
            await hub.JoinRequestGroup(42);

            await hub.Groups.Received(1).AddToGroupAsync("connection-1", DeploymentsHub.SubscribersGroupName);
            await hub.Groups.Received(1).AddToGroupAsync("connection-1", "req:42");
            CollectionAssert.Contains(tracker.GetGroupsForConnection("connection-1").ToList(), "req:42");
        }

        private static DeploymentsHub CreateHub(
            IDeploymentSubscriptionsGroupTracker tracker,
            IHubCallerClients<IDeploymentsEventsClient> clients,
            ClaimsPrincipal user,
            bool canSubscribe = true)
        {
            var authorization = Substitute.For<IAuthorizationService>();
            authorization.AuthorizeAsync(user, Arg.Any<object?>(), "ApiGlobalScopeAuthorizationPolicy")
                .Returns(canSubscribe ? AuthorizationResult.Success() : AuthorizationResult.Failed());
            var configuration = Substitute.For<IConfigurationSettings>();
            configuration.GetAuthenticationScheme().Returns(ConfigAuthScheme.OAuth);
            var hub = new DeploymentsHub(tracker, Substitute.For<Microsoft.Extensions.Logging.ILogger<DeploymentsHub>>(),
                authorization, configuration);
            hub.Context = Substitute.For<HubCallerContext>();
            hub.Context.ConnectionId.Returns("connection-1");
            hub.Context.User.Returns(user);
            hub.Clients = clients;
            return hub;
        }

        private static ClaimsPrincipal PrincipalWithRole(string role)
        {
            var validationParameters =
                Dorc.Api.Security.OAuthJwtBearerConfiguration.CreateTokenValidationParameters("issuer", "api");
            var identity = validationParameters.CreateClaimsIdentity(null!, "issuer");
            identity.AddClaim(new Claim("roles", role));
            return new ClaimsPrincipal(identity);
        }
    }
}
