using Dorc.Core.Events;
using Dorc.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace Dorc.Api.Events
{
    /// <summary>
    /// SignalR hub for deployment events
    /// </summary>
    /// <remarks>
    /// You can generate Typescript client for that SignalR hub using the following command:
    /// <code>dotnet tsrts --project Dorc.Core/Dorc.Core.csproj --output Dorc-web/src/services/ServerEvents/DeploymentEventsGenerated</code>
    /// </remarks>
    [Authorize]
    public sealed class DeploymentsHub : Hub<IDeploymentsEventsClient>, IDeploymentEventsHub
    {
        private readonly IDeploymentSubscriptionsGroupTracker _tracker;
        private readonly ILogger<DeploymentsHub> _logger;

        public DeploymentsHub(
            IDeploymentSubscriptionsGroupTracker tracker,
            ILogger<DeploymentsHub> logger)
        {
            _tracker = tracker;
            _logger = logger;
        }

        public static string GetGroupName(int requestId) => $"req:{requestId}";

        public override Task OnConnectedAsync()
        {
            _tracker.RegisterConnection(Context.ConnectionId);
            return base.OnConnectedAsync();
        }

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            // Get all groups this connection was part of and remove from Azure SignalR
            var groupsForConnection = _tracker.GetGroupsForConnection(Context.ConnectionId);
                
            if (groupsForConnection.Count > 0)
            {
                // Explicitly remove current connection from all groups in Azure SignalR
                foreach (var groupName in groupsForConnection)
                {
                    try
                    {
                        await Groups.RemoveFromGroupAsync(Context.ConnectionId, groupName);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, 
                            "Failed to remove connection {ConnectionId} from group {GroupName}", 
                            Context.ConnectionId, groupName);
                    }
                }
            }
                
            _tracker.UnregisterConnection(Context.ConnectionId);
            
            await base.OnDisconnectedAsync(exception);
        }

        // Group management: clients call these to scope updates to a request
        public async Task JoinRequestGroup(int requestId)
        {
            if (requestId <= 0)
            {
                throw new HubException("Invalid requestId");
            }
            if (Context.User?.Identity?.IsAuthenticated != true)
            {
                throw new HubException("Not authorized");
            }

            var groupName = _tracker.GetGroupName(requestId);
            await Groups.AddToGroupAsync(Context.ConnectionId, groupName);
            _tracker.JoinGroup(Context.ConnectionId, requestId);
        }

        public async Task LeaveRequestGroup(int requestId)
        {
            var groupName = _tracker.GetGroupName(requestId);
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, groupName);
            _tracker.LeaveGroup(Context.ConnectionId, requestId);
        }

        public async Task BroadcastNewRequestAsync(DeploymentRequestEventData eventData)
        {
            if (!CanBroadcast(Context.User))
            {
                throw new HubException("Not authorized");
            }

            await Clients.Others.OnDeploymentRequestStarted(eventData);
        }

        public async Task BroadcastRequestStatusChangedAsync(DeploymentRequestEventData eventData)
        {
            if (!CanBroadcast(Context.User))
            {
                throw new HubException("Not authorized");
            }

            var groupName = _tracker.GetGroupName(eventData.RequestId);
            var callerId = Context.ConnectionId;

            var unsubscribed = _tracker.GetUnsubscribedConnections(callerId);

            if (unsubscribed.Count > 0)
            {
                await Clients.Clients(unsubscribed).OnDeploymentRequestStatusChanged(eventData);
            }
            
            try
            {
                await Clients.GroupExcept(groupName, new[] { callerId }).OnDeploymentRequestStatusChanged(eventData);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error broadcasting request status change to group {groupName} from connection {callerId}");
                _tracker.LeaveGroup(Context.ConnectionId, eventData.RequestId);
                throw;
            }
        }

        public async Task BroadcastResultStatusChangedAsync(DeploymentResultEventData eventData)
        {
            if (!CanBroadcast(Context.User))
            {
                throw new HubException("Not authorized");
            }

            var groupName = _tracker.GetGroupName(eventData.RequestId);
            try
            { 
                await Clients.OthersInGroup(groupName).OnDeploymentResultStatusChanged(eventData);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error broadcasting result status change to group {groupName}");
                _tracker.LeaveGroup(Context.ConnectionId, eventData.RequestId);
                throw;
            }
        }

        private static bool CanBroadcast(System.Security.Claims.ClaimsPrincipal? user)
        {
            return user?.IsInRole("Admin") == true || user?.IsInRole("Dorc.Monitor.Publish") == true;
        }
    }
}


