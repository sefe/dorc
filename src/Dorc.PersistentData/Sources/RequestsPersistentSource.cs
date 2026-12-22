using Dorc.ApiModel;
using Dorc.ApiModel.Extensions;
using Dorc.PersistentData.Contexts;
using Dorc.PersistentData.Extensions;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.Services.Common;
using System.Security.Principal;
using System.Data;

namespace Dorc.PersistentData.Sources
{
    public partial class RequestsPersistentSource : IRequestsPersistentSource
    {
        private readonly IDeploymentContextFactory _contextFactory;
        private readonly IClaimsPrincipalReader _claimsPrincipalReader;

        public RequestsPersistentSource(
            IDeploymentContextFactory contextFactory,
            IClaimsPrincipalReader claimsPrincipalReader
            )
        {
            _contextFactory = contextFactory;
            _claimsPrincipalReader = claimsPrincipalReader;
        }

        public DeploymentRequestApiModel GetRequest(int requestId)
        {
            using (var context = _contextFactory.GetContext())
            {
                return MapToDeploymentRequestApiModel(context.DeploymentRequests.FirstOrDefault(x => x.Id == requestId));
            }
        }

        public DeploymentRequestApiModel? GetRequestForUser(int requestId, IPrincipal user)
        {
            string username = _claimsPrincipalReader.GetUserLogin(user);
            var userSids = _claimsPrincipalReader.GetSidsForUser(user);

            using (var context = _contextFactory.GetContext())
            {
                var reqStatusesQueryable = RequestsStatusPersistentSource
                    .GetDeploymentRequestApiModels(context, username, userSids).Where(req => req.Id == requestId);

                return reqStatusesQueryable.ToList().FirstOrDefault();
            }
        }

        public RequestStatusDto GetRequestStatus(int requestId)
        {
            using (var context = _contextFactory.GetContext())
            {
                var deploymentRequest = context.DeploymentRequests.FirstOrDefault(x => x.Id == requestId);
                return MapToRequestStatusDto(deploymentRequest);
            }
        }

        public IEnumerable<DeploymentRequestApiModel> GetRequestsWithStatus(DeploymentRequestStatus status, bool isProd)
        {
            using (var context = _contextFactory.GetContext())
            {
                return context.DeploymentRequests.AsNoTracking()
                    .Where(r => status.ToString() == r.Status
                        && r.IsProd == isProd)
                    .ToList().Select(MapToDeploymentRequestApiModel)
                    .Where(r => r != null) // Filter out failed mappings
                    .ToList();
            }
        }

        public IEnumerable<DeploymentRequestApiModel> GetRequestsWithStatus(DeploymentRequestStatus status1, DeploymentRequestStatus status2, bool isProd)
        {
            using (var context = _contextFactory.GetContext())
            {
                return context.DeploymentRequests.AsNoTracking()
                    .Where(r => (status1.ToString() == r.Status || status2.ToString() == r.Status)
                        && r.IsProd == isProd)
                    .ToList().Select(MapToDeploymentRequestApiModel)
                    .Where(r => r != null) // Filter out failed mappings
                    .ToList();
            }
        }

        public IEnumerable<DeploymentRequestApiModel> GetRequestsWithStatus(DeploymentRequestStatus status1, DeploymentRequestStatus status2, DeploymentRequestStatus status3, bool isProd)
        {
            using (var context = _contextFactory.GetContext())
            {
                return context.DeploymentRequests.AsNoTracking()
                    .Where(r => (status1.ToString() == r.Status || status2.ToString() == r.Status || status3.ToString() == r.Status)
                        && r.IsProd == isProd)
                    .ToList().Select(MapToDeploymentRequestApiModel)
                    .Where(r => r != null) // Filter out failed mappings
                    .ToList();
            }
        }

        public IEnumerable<DeploymentRequestApiModel> GetRequestsWithStatus(DeploymentRequestStatus status1, DeploymentRequestStatus status2, DeploymentRequestStatus status3, DeploymentRequestStatus status4, bool isProd)
        {
            using (var context = _contextFactory.GetContext())
            {
                return context.DeploymentRequests.AsNoTracking()
                    .Where(r => (status1.ToString() == r.Status || status2.ToString() == r.Status || status3.ToString() == r.Status || status4.ToString() == r.Status)
                        && r.IsProd == isProd)
                    .ToList().Select(MapToDeploymentRequestApiModel)
                    .Where(r => r != null) // Filter out failed mappings
                    .ToList();
            }
        }

        public IEnumerable<DeploymentRequestApiModel> GetRequestsForEnvironmentWithStatuses(
            string environmentName,
            IReadOnlyCollection<DeploymentRequestStatus> statuses,
            bool nonProdOnly = true)
        {
            if (string.IsNullOrWhiteSpace(environmentName) || statuses is null || statuses.Count == 0)
            {
                return Array.Empty<DeploymentRequestApiModel>();
            }

            var statusNames = statuses
                .Select(s => s.ToString())
                .Distinct(StringComparer.Ordinal)
                .ToList();

            using var context = _contextFactory.GetContext();
            return context.DeploymentRequests.AsNoTracking()
                .Where(r => r.Environment == environmentName
                    && (!nonProdOnly || !r.IsProd)
                    && r.Status != null
                    && statusNames.Contains(r.Status))
                .ToList()
                .Select(MapToDeploymentRequestApiModel)
                .Where(r => r != null)
                .ToList();
        }

        private static readonly string[] FailedOrCancelledRequestStatuses =
        {
            DeploymentRequestStatus.Failed.ToString(),
            DeploymentRequestStatus.Errored.ToString(),
            DeploymentRequestStatus.Cancelled.ToString(),
            DeploymentRequestStatus.Abandoned.ToString()
        };

        public bool HasRequestWithProperty(
            string environmentName,
            string propertyName,
            string propertyValue,
            bool excludeFailedAndCancelled = false)
        {
            if (string.IsNullOrWhiteSpace(environmentName)
                || string.IsNullOrWhiteSpace(propertyName)
                || string.IsNullOrWhiteSpace(propertyValue))
            {
                return false;
            }

            var trimmedName = propertyName.Trim();
            var trimmedValue = propertyValue.Trim();

            using var context = _contextFactory.GetContext();
            var query = context.DeploymentRequests
                .AsNoTracking()
                .Where(r => r.Environment == environmentName
                    && !r.IsProd
                    && r.RequestDetails != null
                    && r.RequestDetails.Contains(trimmedName)
                    && r.RequestDetails.Contains(trimmedValue));

            if (excludeFailedAndCancelled)
            {
                query = query.Where(r => r.Status == null || !FailedOrCancelledRequestStatuses.Contains(r.Status));
            }

            var candidates = query
                .Select(r => r.RequestDetails)
                .ToList();

            return candidates.Any(xml =>
                TerraformRequestXmlInspector.HasExactPropertyValue(xml, trimmedName, trimmedValue));
        }

        public IEnumerable<DeploymentResultApiModel> GetDeploymentResultsForRequest(int requestId)
        {
            using (var context = _contextFactory.GetContext())
            {
                var results = context.DeploymentResults
                    .Include(result => result.DeploymentRequest)
                    .Include(result => result.Component)
                    .Where(result => result.DeploymentRequest.Id == requestId)
                    .OrderBy(result => result.Id)
                    .ToList();
                return MapToDeploymentResultModels(results, context).ToList();
            }
        }

        public IEnumerable<DeploymentResultApiModel> GetDeploymentResultsForRequest(int requestId, int componentId)
        {
            using (var context = _contextFactory.GetContext())
            {
                var results = context.DeploymentResults
                    .Include(results => results.Component)
                    .Include(results => results.DeploymentRequest)
                    .Where(result => result.DeploymentRequest.Id == requestId
                        && result.Component.Id == componentId)
                    .ToList();

                return MapToDeploymentResultModels(results, context).ToList();
            }
        }

        public void ClearAllDeploymentResults(DeploymentRequestApiModel deploymentRequest)
        {
            using (var context = _contextFactory.GetContext())
            {
                context.DeploymentResults
                    .Where(result => result.DeploymentRequest.Id == deploymentRequest.Id)
                    .ExecuteDelete();
            }
        }

        public void ClearAllDeploymentResults(IList<int> deploymentRequestIds)
        {
            using (var context = _contextFactory.GetContext())
            {
                context.DeploymentResults
                    .Where(result => deploymentRequestIds.Contains(result.DeploymentRequest.Id))
                    .ExecuteDelete();
            }
        }

        public DeploymentResultApiModel GetDeploymentResults(int resultId)
        {
            using (var context = _contextFactory.GetContext())
            {
                var deploymentResult = context.DeploymentResults
                    .Include(results => results.Component)
                    .Include(results => results.DeploymentRequest)
                    .FirstOrDefault(x => x.Id == resultId);
                if (deploymentResult != null)
                    return MapToDeploymentResultModel(deploymentResult, context);
            }

            return null;
        }

        public void SaveDeploymentResults(IEnumerable<ComponentApiModel> components, int requestId)
        {
            using (var context = _contextFactory.GetContext())
            {
                var pinnedDefinitions = context.DeploymentRequestDefinitions.AsNoTracking()
                    .Where(d => d.DeploymentRequestId == requestId)
                    .ToDictionary(d => d.ComponentId, d => d.DefinitionJson);

                foreach (ComponentApiModel component in components)
                {
                    var componentId = component.ComponentId ?? 0;
                    var deploymentResult = new DeploymentResult
                    {
                        Component = context.Components.First(c => c.Id == componentId),
                        DeploymentRequest = context.DeploymentRequests.First(dr => dr.Id == requestId),
                        Status = DeploymentResultStatus.Pending.ToString()
                    };
                    var isEnabled = pinnedDefinitions.TryGetValue(componentId, out var definitionJson)
                        ? System.Text.Json.JsonSerializer.Deserialize<ComponentApiModel>(definitionJson)?.IsEnabled ?? component.IsEnabled
                        : deploymentResult.Component.IsEnabled;
                    if (!isEnabled)
                    {
                        deploymentResult.Status = DeploymentResultStatus.Disabled.ToString();
                    }

                    context.DeploymentResults.Add(deploymentResult);
                }

                context.SaveChanges();
            }
        }

        public DeploymentResultApiModel CreateDeploymentResult(int componentId, int requestId/*, string logFilePath*/)
        {
            using (var context = _contextFactory.GetContext())
            {
                var deploymentResult = new DeploymentResult
                {
                    Component = context.Components.First(c => c.Id == componentId),
                    DeploymentRequest = context.DeploymentRequests.First(dr => dr.Id == requestId),
                    Status = DeploymentResultStatus.Pending.ToString()
                };

                var pinnedDefinitionJson = context.DeploymentRequestDefinitions.AsNoTracking()
                    .Where(d => d.DeploymentRequestId == requestId && d.ComponentId == componentId)
                    .Select(d => d.DefinitionJson)
                    .FirstOrDefault();
                var isEnabled = !string.IsNullOrEmpty(pinnedDefinitionJson)
                    ? System.Text.Json.JsonSerializer.Deserialize<ComponentApiModel>(pinnedDefinitionJson)?.IsEnabled ?? deploymentResult.Component.IsEnabled
                    : deploymentResult.Component.IsEnabled;

                if (!isEnabled)
                {
                    deploymentResult.Status = DeploymentResultStatus.Disabled.ToString();
                }

                context.DeploymentResults.Add(deploymentResult);

                context.SaveChanges();

                return MapToDeploymentResultModel(deploymentResult, context);
            }
        }

        public string GetRequestLog(int id)
        {
            using (var context = _contextFactory.GetContext())
            {
                return context.DeploymentRequests.FirstOrDefault(r => r.Id == id)?.Log;
            }
        }

        public bool UpdateUncLogPath(DeploymentRequestApiModel deploymentRequest, string uncLogPath)
        {
            using (var context = _contextFactory.GetContext())
            {
                int rowsAffected = context.DeploymentRequests
                    .Where(r => r.Id == deploymentRequest.Id)
                    .ExecuteUpdate(setters => setters
                        .SetProperty(b => b.UncLogPath, uncLogPath));

                if (rowsAffected == 0)
                {
                    return false;
                }

                deploymentRequest.UncLogPath = uncLogPath;
                return true;
            }
        }

        public bool UpdateUncLogPath(int requestId, string uncLogPath)
        {
            using (var context = _contextFactory.GetContext())
            {
                int rowsAffected = context.DeploymentRequests
                    .Where(r => r.Id == requestId)
                    .ExecuteUpdate(setters => setters
                        .SetProperty(b => b.UncLogPath, uncLogPath));

                if (rowsAffected == 0)
                {
                    return false;
                }

                return true;
            }
        }
        
        public int UpdateNonProcessedRequest(
            DeploymentRequestApiModel deploymentRequest,
            DeploymentRequestStatus status,
            DateTimeOffset requestedTime)
        {
            using (var context = _contextFactory.GetContext())
            {
                int affectedRows = context.DeploymentRequests
                    .Where(request => request.Id == deploymentRequest.Id
                        && request.Status == deploymentRequest.Status.ToString())
                    .ExecuteUpdate(setters => setters
                        .SetProperty(request => request.Status, status.ToString())
                        .SetProperty(request => request.RequestedTime, requestedTime));

                if (affectedRows > 0)
                {
                    deploymentRequest.Status = status.ToString();
                    deploymentRequest.RequestedTime = requestedTime;
                }

                return affectedRows;
            }
        }

        public void UpdateRequestStatus(int requestId, DeploymentRequestStatus status)
        {
            using (var context = _contextFactory.GetContext())
            {
                context.DeploymentRequests
                    .Where(r => r.Id == requestId)
                    .ExecuteUpdate(setters => setters
                        .SetProperty(b => b.Status, status.ToString()));
            }
        }

        public TerraformPlanApproval? GetTerraformPlanApproval(int deploymentResultId)
        {
            using var context = _contextFactory.GetContext();
            return context.TerraformPlanApprovals.AsNoTracking()
                .Where(approval => approval.DeploymentResultId == deploymentResultId)
                .OrderByDescending(approval => approval.Id)
                .FirstOrDefault();
        }

        public TerraformDeploymentReceipt? GetTerraformDeploymentReceipt(int deploymentResultId)
        {
            using var context = _contextFactory.GetContext();
            return context.TerraformDeploymentReceipts.AsNoTracking()
                .SingleOrDefault(receipt => receipt.DeploymentResultId == deploymentResultId);
        }

        public void SaveTerraformDeploymentReceipt(TerraformDeploymentReceipt receipt)
        {
            using var context = _contextFactory.GetContext();
            if (string.IsNullOrWhiteSpace(receipt.Operation))
                receipt.Operation = "Plan";
            context.TerraformDeploymentReceipts.Add(receipt);
            context.SaveChanges();
        }

        public DeploymentResultApiModel? GetArchivedDeploymentResult(int deploymentResultId)
        {
            using var context = _contextFactory.GetContext();
            var archived = context.DeploymentResultAttempts.AsNoTracking()
                .Where(result => result.DeploymentResultId == deploymentResultId)
                .Select(result => new DeploymentResultApiModel
                {
                    Id = deploymentResultId,
                    RequestId = result.DeploymentRequestAttempt.DeploymentRequest.Id,
                    ComponentId = result.ComponentId,
                    ComponentName = result.ComponentName,
                    Status = result.Status,
                    StartedTime = result.StartedTime,
                    CompletedTime = result.CompletedTime
                }).FirstOrDefault();

            if (archived == null)
                return null;

            var evidence = DeploymentSourceEvidence.Read(context, archived.RequestId, archived.ComponentId, deploymentResultId);
            if (evidence != null)
            {
                if (!string.IsNullOrEmpty(evidence.ComponentName))
                    archived.ComponentName = evidence.ComponentName;
                archived.ProjectId = evidence.ProjectId;
                archived.DefinitionRevision = evidence.Revision;
                archived.SourceRevisionLabel = evidence.Label;
                archived.IsTerraform = evidence.IsTerraform;
            }

            return archived;
        }

        public bool TryConfirmTerraformPlan(DeploymentResultApiModel result, TerraformPlanApproval approval)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(approval.ApprovedBy);
            if (approval.DeploymentResultId != result.Id || approval.DeploymentRequestId != result.RequestId)
                throw new ArgumentException("Approval identity does not match the deployment result.", nameof(approval));

            using var strategyContext = _contextFactory.GetContext();
            return strategyContext.Database.CreateExecutionStrategy().Execute(() =>
            {
                using var context = _contextFactory.GetContext();
                using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);
                var isAutoApprove = string.Equals(
                    approval.ApprovedBy,
                    TerraformPlanApproval.EphemeralAutoApproveActor,
                    StringComparison.OrdinalIgnoreCase);
                var parentUpdated = context.DeploymentRequests
                    .Where(request => request.Id == result.RequestId &&
                        (request.Status == DeploymentRequestStatus.WaitingConfirmation.ToString() ||
                         request.Status == DeploymentRequestStatus.Confirmed.ToString() ||
                         (isAutoApprove && request.Status == DeploymentRequestStatus.Running.ToString())))
                    .ExecuteUpdate(setters => setters.SetProperty(
                        request => request.Status,
                        request => isAutoApprove && request.Status == DeploymentRequestStatus.Running.ToString()
                            ? DeploymentRequestStatus.Running.ToString()
                            : DeploymentRequestStatus.Confirmed.ToString()));
                if (parentUpdated == 0)
                    return false;

                var resultUpdated = context.DeploymentResults
                    .Where(item => item.Id == result.Id && item.DeploymentRequest.Id == result.RequestId &&
                        item.Status == DeploymentResultStatus.WaitingConfirmation.ToString())
                    .ExecuteUpdate(setters => setters.SetProperty(item => item.Status,
                        DeploymentResultStatus.Confirmed.ToString()));
                if (resultUpdated == 0)
                    return false;

                context.TerraformPlanApprovals.Add(new TerraformPlanApproval
                {
                    DeploymentResultId = approval.DeploymentResultId,
                    DeploymentRequestId = approval.DeploymentRequestId,
                    ApprovedBy = approval.ApprovedBy,
                    ApprovedAt = approval.ApprovedAt,
                    PlanSha256 = approval.PlanSha256,
                    SourceSha256 = approval.SourceSha256,
                    PlanContentSha256 = approval.PlanContentSha256
                });
                context.SaveChanges();
                transaction.Commit();
                result.Status = DeploymentResultStatus.Confirmed.ToString();
                return true;
            });
        }

        public bool TryDeclineTerraformPlan(DeploymentResultApiModel result, string user, DateTimeOffset declinedAt)
        {
            using var strategyContext = _contextFactory.GetContext();
            return strategyContext.Database.CreateExecutionStrategy().Execute(() =>
            {
                using var context = _contextFactory.GetContext();
                using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);
                var parentUpdated = context.DeploymentRequests
                    .Where(request => request.Id == result.RequestId &&
                        (request.Status == DeploymentRequestStatus.WaitingConfirmation.ToString() ||
                         request.Status == DeploymentRequestStatus.Confirmed.ToString()))
                    .ExecuteUpdate(setters => setters
                        .SetProperty(request => request.Status, DeploymentRequestStatus.Cancelled.ToString())
                        .SetProperty(request => request.CancelledBy, user)
                        .SetProperty(request => request.CancelledTime, declinedAt)
                        .SetProperty(request => request.CompletedTime, declinedAt));
                if (parentUpdated == 0)
                    return false;

                var resultUpdated = context.DeploymentResults
                    .Where(item => item.Id == result.Id && item.DeploymentRequest.Id == result.RequestId &&
                        item.Status == DeploymentResultStatus.WaitingConfirmation.ToString())
                    .ExecuteUpdate(setters => setters
                        .SetProperty(item => item.Status, DeploymentResultStatus.Cancelled.ToString())
                        .SetProperty(item => item.CompletedTime, declinedAt));
                if (resultUpdated == 0)
                    return false;

                context.DeploymentResults
                    .Where(item => item.DeploymentRequest.Id == result.RequestId &&
                        (item.Status == DeploymentResultStatus.Pending.ToString() ||
                         item.Status == DeploymentResultStatus.WaitingConfirmation.ToString() ||
                         item.Status == DeploymentResultStatus.Confirmed.ToString()))
                    .ExecuteUpdate(setters => setters
                        .SetProperty(item => item.Status, DeploymentResultStatus.Cancelled.ToString())
                        .SetProperty(item => item.CompletedTime, declinedAt));
                transaction.Commit();
                result.Status = DeploymentResultStatus.Cancelled.ToString();
                result.CompletedTime = declinedAt;
                return true;
            });
        }

        public void UpdateRequestStatus(int requestId, DeploymentRequestStatus status, string user, DateTimeOffset CancelledTime)
        {
            using (var context = _contextFactory.GetContext())
            {
                var runningStatus = DeploymentRequestStatus.Running.ToString();
                var requestingStatus = DeploymentRequestStatus.Requesting.ToString();
                var cancellingStatus = DeploymentRequestStatus.Cancelling.ToString();
                var completedStatus = DeploymentRequestStatus.Completed.ToString();
                var failedStatus = DeploymentRequestStatus.Failed.ToString();
                var erroredStatus = DeploymentRequestStatus.Errored.ToString();
                var cancelledStatus = DeploymentRequestStatus.Cancelled.ToString();
                var abandonedStatus = DeploymentRequestStatus.Abandoned.ToString();
                var targetStatus = status.ToString();
                var isCancelledTarget = status == DeploymentRequestStatus.Cancelled;
                context.DeploymentRequests
                    .Where(r => r.Id == requestId
                        && r.Status != completedStatus
                        && r.Status != failedStatus
                        && r.Status != erroredStatus
                        && r.Status != cancelledStatus
                        && r.Status != abandonedStatus)
                    .ExecuteUpdate(setters => setters
                        .SetProperty(
                            b => b.Status,
                            b => isCancelledTarget && (b.Status == runningStatus || b.Status == requestingStatus || b.Status == cancellingStatus)
                                ? cancellingStatus
                                : targetStatus)
                        .SetProperty(b => b.CancelledBy, user)
                        .SetProperty(b => b.CancelledTime, CancelledTime));
            }
        }
        public void UpdateRequestStatus(int requestId, DeploymentRequestStatus status, string user)
        {
            using (var context = _contextFactory.GetContext())
            {
                var affected = context.DeploymentRequests
                    .Where(r => r.Id == requestId && r.TerraformBackendRetiredByChangeId == null)
                    .ExecuteUpdate(setters => setters
                        .SetProperty(b => b.Status, status.ToString())
                        .SetProperty(b => b.UserName, user));
                if (affected == 0 && context.DeploymentRequests.Any(r =>
                        r.Id == requestId && r.TerraformBackendRetiredByChangeId != null))
                    throw new TerraformBackendRetiredException();
            }
        }

        public int SwitchDeploymentRequestStatuses(IList<DeploymentRequestApiModel> deploymentRequests, DeploymentRequestStatus fromStatus, DeploymentRequestStatus toStatus)
        {
            var ids = deploymentRequests.Select(r => r.Id).ToList();
            using (var context = _contextFactory.GetContext())
            {
                int rowsAffected = context.DeploymentRequests
                    .Where(r => ids.Contains(r.Id)
                        && r.Status == fromStatus.ToString())
                    .ExecuteUpdate(setters => setters
                        .SetProperty(r => r.Status, toStatus.ToString()));

                if (rowsAffected > 0)
                {
                    foreach (var dr in deploymentRequests)
                    {
                        dr.Status = toStatus.ToString();
                    }
                }

                return rowsAffected;
            }
        }

        public int SwitchDeploymentRequestStatuses(IList<DeploymentRequestApiModel> deploymentRequests, DeploymentRequestStatus fromStatus, DeploymentRequestStatus toStatus, DateTimeOffset requestedTime)
        {
            var ids = deploymentRequests.Select(r => r.Id).ToList();
            using (var context = _contextFactory.GetContext())
            {
                int rowsAffected = context.DeploymentRequests
                    .Where(r => ids.Contains(r.Id)
                        && r.Status == fromStatus.ToString())
                    .ExecuteUpdate(setters => setters
                        .SetProperty(r => r.Status, toStatus.ToString())
                        .SetProperty(rq => rq.RequestedTime, requestedTime));

                if (rowsAffected > 0)
                {
                    foreach (var dr in deploymentRequests) 
                    { 
                        dr.Status = toStatus.ToString(); 
                        dr.RequestedTime = requestedTime; 
                    }
                }

                return rowsAffected;
            }
        }

        public int ResumeInterruptedRunningRequest(int requestId, DateTimeOffset expectedStartedTime)
        {
            using (var context = _contextFactory.GetContext())
            {
                return context.DeploymentRequests
                    .Where(r => r.Id == requestId
                        && r.Status == DeploymentRequestStatus.Running.ToString()
                        && r.StartedTime == expectedStartedTime)
                    .ExecuteUpdate(setters => setters
                        .SetProperty(r => r.Status, DeploymentRequestStatus.Pending.ToString()));
            }
        }

        public int SwitchDeploymentResultsStatuses(IList<DeploymentRequestApiModel> deploymentRequests, DeploymentResultStatus fromStatus, DeploymentResultStatus toStatus)
        {
            var ids = deploymentRequests.Select(r => r.Id).ToList();
            using (var context = _contextFactory.GetContext())
            {
                var rowsAffected = context.DeploymentResults
                    .Where(r => ids.Contains(r.DeploymentRequest.Id)
                        && r.Status == fromStatus.ToString())
                    .ExecuteUpdate(setters => setters
                        .SetProperty(r => r.Status, toStatus.ToString())
                        .SetProperty(r => r.StartedTime, dr => toStatus == DeploymentResultStatus.Running ? DateTimeOffset.Now : dr.StartedTime)
                        .SetProperty(r => r.CompletedTime, dr => 
                            toStatus == DeploymentResultStatus.Complete ||
                                toStatus == DeploymentResultStatus.Failed ||
                                toStatus == DeploymentResultStatus.Cancelled
                            ? DateTimeOffset.Now : dr.CompletedTime));

                return rowsAffected;
            }
        }

        public bool SetRequestStartStatus(DeploymentRequestApiModel deploymentRequest, DeploymentRequestStatus status, DateTimeOffset startedTime)
        {
            using (var context = _contextFactory.GetContext())
            {
                int affectedRows = context.DeploymentRequests
                    .Where(r => r.Id == deploymentRequest.Id && r.Status == deploymentRequest.Status)
                    .ExecuteUpdate(setters => setters
                        .SetProperty(b => b.Status, status.ToString())
                        .SetProperty(b => b.StartedTime, startedTime));

                if (affectedRows == 0)
                {
                    return false;
                }

                deploymentRequest.Status = status.ToString();
                deploymentRequest.StartedTime = startedTime;
                return true;
            }
        }

        public void SetRequestCompletionStatus(int requestId,
            DeploymentRequestStatus status,
            DateTimeOffset completionTime,
            string? requestLogs = null)
        {
            using (var context = _contextFactory.GetContext())
            {
                context.DeploymentRequests
                    .Where(r => r.Id == requestId &&
                        r.Status != DeploymentRequestStatus.Cancelling.ToString() &&
                        r.Status != DeploymentRequestStatus.Cancelled.ToString() &&
                        r.Status != DeploymentRequestStatus.Abandoned.ToString())
                    .ExecuteUpdate(setters => setters
                        .SetProperty(b => b.Status, status.ToString())
                        .SetProperty(b => b.CompletedTime, completionTime)
                        .SetProperty(b => b.Log, requestLogs));
            }
        }

        public void UpdateRequestStatus(int requestId, DeploymentRequestStatus status, DateTimeOffset requestedTime, string log)
        {
            using (var context = _contextFactory.GetContext())
            {
                context.DeploymentRequests
                    .Where(r => r.Id == requestId)
                    .ExecuteUpdate(setters => setters
                        .SetProperty(b => b.Status, status.ToString())
                        .SetProperty(b => b.RequestedTime, requestedTime)
                        .SetProperty(b => b.Log, log));
            }
        }

        public bool UpdateResultStatus(DeploymentResultApiModel deploymentResultModel, DeploymentResultStatus status,
            DeploymentResultStatus expectedCurrentStatus)
        {
            using (var context = _contextFactory.GetContext())
            {
                var now = DateTimeOffset.Now;
                var isRunning = status == DeploymentResultStatus.Running;
                var isCompleted = status == DeploymentResultStatus.Complete ||
                                  status == DeploymentResultStatus.Warning ||
                                  status == DeploymentResultStatus.Failed ||
                                  status == DeploymentResultStatus.Cancelled;

                var expected = expectedCurrentStatus.ToString();

                int updatedResultCount = context.DeploymentResults
                    .Where(result => result.Id == deploymentResultModel.Id && result.Status == expected &&
                        (!isRunning || result.DeploymentRequest.Status == DeploymentRequestStatus.Running.ToString()))
                    .ExecuteUpdate(setters => setters
                                            .SetProperty(b => b.Status, status.ToString())
                                            .SetProperty(r => r.StartedTime, dr => isRunning ? now : dr.StartedTime)
                                            .SetProperty(r => r.CompletedTime, dr => isCompleted ? now : dr.CompletedTime));

                if (updatedResultCount == 0)
                {
                    return false;
                }

                deploymentResultModel.Status = status.ToString();

                if (isRunning)
                {
                    deploymentResultModel.StartedTime = now;
                }
                else if (isCompleted)
                {
                    deploymentResultModel.CompletedTime = now;
                }

                return true;
            }
        }

        public bool UpdateResultStatus(DeploymentResultApiModel deploymentResultModel, DeploymentResultStatus status)
        {
            using (var context = _contextFactory.GetContext())
            {
                var now = DateTimeOffset.Now;
                var isRunning = status == DeploymentResultStatus.Running;
                var isCompleted = status == DeploymentResultStatus.Complete ||
                                  status == DeploymentResultStatus.Warning ||
                                  status == DeploymentResultStatus.Failed ||
                                  status == DeploymentResultStatus.Cancelled;

                int updatedResultCount = context.DeploymentResults
                    .Where(result => result.Id == deploymentResultModel.Id)
                    .ExecuteUpdate(setters => setters
                                            .SetProperty(b => b.Status, status.ToString())
                                            .SetProperty(r => r.StartedTime, dr => isRunning ? now : dr.StartedTime)
                                            .SetProperty(r => r.CompletedTime, dr => isCompleted ? now : dr.CompletedTime));

                if (updatedResultCount == 0)
                {
                    return false;
                }

                deploymentResultModel.Status = status.ToString();

                if (isRunning)
                {
                    deploymentResultModel.StartedTime = now;
                }
                else if (isCompleted)
                {
                    deploymentResultModel.CompletedTime = now;
                }

                return true;
            }
        }

        public bool UpdateResultLog(DeploymentResultApiModel deploymentResultModel, string log)
        {
            using (var context = _contextFactory.GetContext())
            {
                int updatedResultCount = 0;

                updatedResultCount = context.DeploymentResults
                    .Where(result => result.Id == deploymentResultModel.Id)
                    .ExecuteUpdate(setters => setters
                                            .SetProperty(b => b.Log, log));

                if (updatedResultCount == 0)
                {
                    return false;
                }

                deploymentResultModel.Log = log;

                return true;
            }
        }        

        public int SubmitRequest(DeploymentRequest deploymentRequest)
        {
            using var strategyContext = _contextFactory.GetContext();
            EnsureEphemeralEnvironmentAcceptsSubmission(strategyContext, deploymentRequest);
            return strategyContext.Database.CreateExecutionStrategy().Execute(() =>
            {
                using var context = _contextFactory.GetContext();
                using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);
                deploymentRequest.Id = 0;
                var definitions = CaptureDefinitions(context, deploymentRequest);
                var snapshots = IsDestroyRequestXml(deploymentRequest.RequestDetails)
                    ? CaptureDestroyCatalogInputs(context, deploymentRequest, definitions)
                    : CaptureCatalogInputs(context, deploymentRequest);
                var envIsProd = from obj in context.Environments.Where(r => r.Name == deploymentRequest.Environment)
                    select obj.IsProd;
                foreach (var val in envIsProd)
                    if (val)
                        deploymentRequest.IsProd = true;

                var request = context.DeploymentRequests.Add(deploymentRequest);
                context.SaveChanges();
                foreach (var definition in definitions)
                {
                    definition.DeploymentRequestId = request.Entity.Id;
                    context.DeploymentRequestDefinitions.Add(definition);
                }
                foreach (var snapshot in snapshots)
                {
                    snapshot.DeploymentRequestId = request.Entity.Id;
                    context.CatalogRequestInputs.Add(snapshot);
                }
                context.SaveChanges();
                transaction.Commit();
                return request.Entity.Id;
            });
        }

        public void UpdateRequestDetails(int requestId, string requestDetails)
        {
            using (var context = _contextFactory.GetContext())
            {
                context.DeploymentRequests
                    .Where(r => r.Id == requestId)
                    .ExecuteUpdate(setters => setters
                        .SetProperty(b => b.RequestDetails, requestDetails));
            }
        }

        public IReadOnlyCollection<int> GetCompletedDestroyRequestIdsByCorrelation(string environmentName, string correlationId)
        {
            if (string.IsNullOrWhiteSpace(environmentName) || string.IsNullOrWhiteSpace(correlationId))
            {
                return Array.Empty<int>();
            }

            var trimmedCorrelationId = correlationId.Trim();
            using var context = _contextFactory.GetContext();
            var completedStatus = DeploymentRequestStatus.Completed.ToString();
            var candidates = context.DeploymentRequests
                .AsNoTracking()
                .Where(r => r.Environment == environmentName
                    && !r.IsProd
                    && r.Status == completedStatus
                    && r.RequestDetails != null
                    && r.RequestDetails.Contains(trimmedCorrelationId)
                    && r.RequestDetails.Contains(TerraformDestroyOperationConstants.DestroyBatchCorrelationPropertyName))
                .Select(r => new { r.Id, r.RequestDetails })
                .ToList();

            return candidates
                .Where(r => IsDestroyRequestXml(r.RequestDetails)
                    && HasExactPropertyValue(
                        r.RequestDetails,
                        TerraformDestroyOperationConstants.DestroyBatchCorrelationPropertyName,
                        trimmedCorrelationId))
                .Select(r => r.Id)
                .ToList();
        }

        public void UpdateEnvironmentOwnerEmail(int requestId, string email)
        {
            using (var context = _contextFactory.GetContext())
            {
                context.DeploymentRequests
                    .Where(r => r.Id == requestId)
                    .ExecuteUpdate(setters => setters
                        .SetProperty(b => b.EnvironmentOwnerEmail, email));
            }
        }

        public void ArchiveCurrentAttempt(int requestId)
        {
            using (var context = _contextFactory.GetContext())
            {
                var request = context.DeploymentRequests.FirstOrDefault(r => r.Id == requestId);
                if (request == null)
                    return;

                var componentResults = context.DeploymentResults
                    .Include(r => r.Component)
                    .Where(r => r.DeploymentRequest.Id == requestId)
                    .ToList();

                if (componentResults.Count == 0)
                    return;

                var currentResultIds = componentResults.Select(r => r.Id).ToList();
                var alreadyArchived = context.DeploymentResultAttempts
                    .Any(ra => ra.DeploymentResultId.HasValue
                        && currentResultIds.Contains(ra.DeploymentResultId.Value));

                if (alreadyArchived)
                    return;

                var archivedStatus = request.Status switch
                {
                    "Running" or "Requesting" or "Restarting" => "Cancelled",
                    "Cancelling" => "Cancelled",
                    "Pending" or "Paused" => "Cancelled",
                    _ => request.Status
                };

                var maxAttempt = context.DeploymentRequestAttempts
                    .Where(a => EF.Property<int>(a, "DeploymentRequestId") == requestId)
                    .Select(a => (int?)a.AttemptNumber)
                    .Max();
                var attemptNumber = (maxAttempt ?? 0) + 1;

                var attempt = new DeploymentRequestAttempt
                {
                    DeploymentRequest = request,
                    AttemptNumber = attemptNumber,
                    StartedTime = request.StartedTime,
                    CompletedTime = request.CompletedTime ?? DateTimeOffset.UtcNow,
                    Status = archivedStatus,
                    Log = request.Log,
                    UserName = request.UserName
                };

                context.DeploymentRequestAttempts.Add(attempt);
                context.SaveChanges();

                var pinnedNames = context.DeploymentRequestDefinitions.AsNoTracking()
                    .Where(d => d.DeploymentRequestId == requestId)
                    .ToDictionary(d => d.ComponentId, d => d.ComponentName);

                foreach (var result in componentResults)
                {
                    var pinnedName = pinnedNames.GetValueOrDefault(result.Component.Id);
                    var resultAttempt = new DeploymentResultAttempt
                    {
                        DeploymentRequestAttempt = attempt,
                        ComponentId = result.Component.Id,
                        ComponentName = !string.IsNullOrEmpty(pinnedName) ? pinnedName : result.Component.Name,
                        StartedTime = result.StartedTime,
                        CompletedTime = result.CompletedTime,
                        Status = result.Status ?? "Unknown",
                        DeploymentResultId = result.Id
                    };
                    context.DeploymentResultAttempts.Add(resultAttempt);
                }

                context.SaveChanges();
            }
        }

        public IEnumerable<DeploymentRequestAttemptApiModel> GetAttemptsForRequest(int requestId)
        {
            using (var context = _contextFactory.GetContext())
            {
                var attempts = context.DeploymentRequestAttempts
                    .AsNoTracking()
                    .Include(a => a.DeploymentResultAttempts)
                    .Where(a => EF.Property<int>(a, "DeploymentRequestId") == requestId)
                    .OrderBy(a => a.AttemptNumber)
                    .Select(a => new DeploymentRequestAttemptApiModel
                    {
                        Id = a.Id,
                        DeploymentRequestId = requestId,
                        AttemptNumber = a.AttemptNumber,
                        StartedTime = a.StartedTime,
                        CompletedTime = a.CompletedTime,
                        Status = a.Status,
                        Log = a.Log,
                        UserName = a.UserName,
                        ComponentResults = a.DeploymentResultAttempts.Select(r => new DeploymentResultAttemptApiModel
                        {
                            Id = r.Id,
                            DeploymentRequestAttemptId = a.Id,
                            ComponentId = r.ComponentId,
                            ComponentName = r.ComponentName,
                            StartedTime = r.StartedTime,
                            CompletedTime = r.CompletedTime,
                            Status = r.Status,
                            DeploymentResultId = r.DeploymentResultId,
                            HasTerraformPlan = context.TerraformDeploymentReceipts.Any(receipt =>
                                receipt.DeploymentResultId == r.DeploymentResultId) ||
                                context.TerraformPlanApprovals.Any(approval =>
                                    approval.DeploymentResultId == r.DeploymentResultId) ||
                                r.Status == "WaitingConfirmation" || r.Status == "Confirmed"
                        }).ToList()
                    })
                    .ToList();
                var componentResults = attempts.SelectMany(a => a.ComponentResults).ToList();
                var evidenceByKey = DeploymentSourceEvidence.ReadMany(context, componentResults.Select(r =>
                    new DeploymentSourceEvidence.Key(requestId, r.ComponentId, r.DeploymentResultId)));
                foreach (var result in componentResults)
                {
                    var evidence = evidenceByKey.GetValueOrDefault(
                        new DeploymentSourceEvidence.Key(requestId, result.ComponentId, result.DeploymentResultId));
                    if (!string.IsNullOrEmpty(evidence?.ComponentName))
                        result.ComponentName = evidence.ComponentName;
                    result.ProjectId = evidence?.ProjectId;
                    result.IsTerraform = evidence?.IsTerraform ?? (result.HasTerraformPlan ? true : (bool?)null);
                    result.DefinitionRevision = evidence?.Revision;
                    result.SourceRevisionLabel = evidence?.Label;
                }
                return attempts;
            }
        }

        public int GetNextAttemptNumber(int requestId)
        {
            using (var context = _contextFactory.GetContext())
            {
                var maxAttempt = context.DeploymentRequestAttempts
                    .Where(a => EF.Property<int>(a, "DeploymentRequestId") == requestId)
                    .Select(a => (int?)a.AttemptNumber)
                    .Max();

                return (maxAttempt ?? 0) + 1;
            }
        }

        private static DeploymentResultApiModel MapToDeploymentResultModel(DeploymentResult deploymentResult, IDeploymentContext context)
        {
            return MapToDeploymentResultModels(new[] { deploymentResult }, context).Single();
        }

        private static IEnumerable<DeploymentResultApiModel> MapToDeploymentResultModels(
            IReadOnlyCollection<DeploymentResult> deploymentResults, IDeploymentContext context)
        {
            var evidenceByKey = DeploymentSourceEvidence.ReadMany(context, deploymentResults.Select(EvidenceKey));
            return deploymentResults.Select(r => MapToDeploymentResultModel(r, evidenceByKey.GetValueOrDefault(EvidenceKey(r))));
        }

        private static DeploymentSourceEvidence.Key EvidenceKey(DeploymentResult deploymentResult) =>
            new(deploymentResult.DeploymentRequest.Id, deploymentResult.Component.Id, deploymentResult.Id);

        private static DeploymentResultApiModel MapToDeploymentResultModel(DeploymentResult deploymentResult, DeploymentSourceEvidence? evidence)
        {
            DeploymentResultStatus status;
            if (deploymentResult.Status is null)
            {
                status = DeploymentResultStatus.StatusNotSet;
            }
            else
            {
                status = deploymentResult.Status.ParseToDeploymentResultStatus();
            }

            return new DeploymentResultApiModel
            {
                Id = deploymentResult.Id,
                ProjectId = evidence?.ProjectId,
                DefinitionRevision = evidence?.Revision,
                SourceRevisionLabel = evidence?.Label,
                Status = status.ToString(),
                ComponentName = !string.IsNullOrEmpty(evidence?.ComponentName)
                    ? evidence.ComponentName
                    : deploymentResult.Component.Name,
                ComponentId = deploymentResult.Component.Id,
                IsTerraform = evidence?.IsTerraform ?? deploymentResult.Component.ComponentType == ComponentType.Terraform,
                RequestId = deploymentResult.DeploymentRequest.Id,
                Log = deploymentResult.Log,
                StartedTime = deploymentResult.StartedTime,
                CompletedTime = deploymentResult.CompletedTime
            };
        }

        public static DeploymentRequestApiModel MapToDeploymentRequestApiModel(DeploymentRequest req)
        {
            if (req == null)
                return null;

            var status = (DeploymentRequestStatus)Enum.Parse(typeof(DeploymentRequestStatus), req.Status, true);

            return new DeploymentRequestApiModel
            {
                BuildNumber = req.BuildNumber,
                BuildUri = GetSafeProperty(() => req.BuildUri),
                CompletedTime = req.CompletedTime,
                Components = req.Components,
                DropLocation = GetSafeProperty(() => req.DropLocation),
                EnvironmentName = req.Environment,
                Id = req.Id,
                IsProd = req.IsProd,
                Project = req.Project,
                Log = req.Log,
                RequestDetails = req.RequestDetails,
                RequestedTime = req.RequestedTime,
                StartedTime = req.StartedTime,
                Status = status.ToString(),
                UserName = req.UserName,
                UncLogPath = req.UncLogPath,
                CancelledBy = req.CancelledBy,
                CancelledTime = req.CancelledTime,
                EnvironmentOwnerEmail = req.EnvironmentOwnerEmail
            };
        }

        private static string GetSafeProperty(Func<string> getter)
        {
            try
            {
                return getter();
            }
            catch (Exception)
            {
                // If property access fails (e.g., XML parsing error), return null
                return null;
            }
        }

        private static RequestStatusDto MapToRequestStatusDto(DeploymentRequest req)
        {
            return new RequestStatusDto
            {
                Id = req.Id,
                Status = req.Status
            };
        }
    }
}
