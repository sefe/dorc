using Microsoft.EntityFrameworkCore;
using System.Linq.Expressions;
using System.Security.Principal;
using System.Globalization;
using Dorc.ApiModel;
using Dorc.PersistentData.Contexts;
using Dorc.PersistentData.Extensions;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;

namespace Dorc.PersistentData.Sources
{
    public class RequestsStatusPersistentSource : IRequestsStatusPersistentSource
    {
        private readonly IDeploymentContextFactory _contextFactory;
        private readonly ILogger _log;
        private readonly IClaimsPrincipalReader _claimsPrincipalReader;

        public RequestsStatusPersistentSource(
            IDeploymentContextFactory contextFactory,
            ILogger<RequestsStatusPersistentSource> log,
            IClaimsPrincipalReader claimsPrincipalReader
            )
        {
            _contextFactory = contextFactory;
            _log = log;
            _claimsPrincipalReader = claimsPrincipalReader;
        }

        public GetRequestStatusesListResponseDto GetRequestStatusesByPage(int limit, int page, PagedDataOperators operators, IPrincipal user)
        {
            string username = _claimsPrincipalReader.GetUserLogin(user);
            var userSids = _claimsPrincipalReader.GetSidsForUser(user);

            PagedModel<DeploymentRequestApiModel> output = null;
            using (var context = _contextFactory.GetContext())
            {
                var reqStatusesQueryable = GetDeploymentRequestApiModels(context, username, userSids);

                if (operators.Filters != null && operators.Filters.Any())
                {
                    var detailFilters = operators.Filters
                        .Where(f => f != null && (f.Path == "Project" || f.Path == "EnvironmentName" || f.Path == "BuildNumber"))
                        .ToList();

                    var hasDistinctDetailValues = detailFilters
                        .Select(f => f.FilterValue)
                        .Where(v => !string.IsNullOrEmpty(v))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Count() > 1;

                    var filterLambdas =
                        new List<Expression<Func<DeploymentRequestApiModel, bool>>>();
                    foreach (var pagedDataFilter in operators.Filters)
                    {
                        if (pagedDataFilter == null)
                            continue;

                        // For env specific monitor: equality predicate on Environment, SARGable
                        // against IX_DeploymentRequest_Environment. The sole consumer
                        // (env-monitor.ts) always pushes a fully-qualified environment name,
                        // so equality is row-set-equivalent to the previous substring match for
                        // production input while removing the LIKE '%...%' table-scan cost.
                        if (pagedDataFilter.Path == "EnvironmentNameExact")
                        {
                            var environmentName = pagedDataFilter.FilterValue;
                            if (!string.IsNullOrEmpty(environmentName))
                                reqStatusesQueryable = reqStatusesQueryable.Where(req => req.EnvironmentName == environmentName);
                            continue;
                        }

                        if (pagedDataFilter.Path == "StatusIn")
                        {
                            var statuses = pagedDataFilter.FilterValue?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                            if (statuses is { Length: > 0 })
                                reqStatusesQueryable = reqStatusesQueryable.Where(req => statuses.Contains(req.Status));
                            continue;
                        }

                        if (pagedDataFilter.Path == "StartedTimeFrom" ||
                            pagedDataFilter.Path == "StartedTimeBefore")
                        {
                            reqStatusesQueryable = ApplyStartedTimeFilter(
                                reqStatusesQueryable,
                                pagedDataFilter.Path,
                                pagedDataFilter.FilterValue);
                            continue;
                        }

                        if (pagedDataFilter.Path == "Project" || pagedDataFilter.Path == "EnvironmentName" ||
                            pagedDataFilter.Path == "BuildNumber")
                        {
                            if (string.IsNullOrEmpty(pagedDataFilter.FilterValue))
                                continue;

                            // Project + EnvironmentName use prefix (StartsWith) -- SARGable, seeks
                            // IX_DeploymentRequest_Project / IX_DeploymentRequest_Environment.
                            // BuildNumber retains substring (Contains); when combined with a
                            // SARGable Project/Environment predicate the residual scan is bounded
                            // (HLPS SC2). BuildNumber-only filtering is explicitly out of perf scope.
                            var predicate = pagedDataFilter.Path == "BuildNumber"
                                ? reqStatusesQueryable.ContainsExpression(pagedDataFilter.Path, pagedDataFilter.FilterValue)
                                : reqStatusesQueryable.StartsWithExpression(pagedDataFilter.Path, pagedDataFilter.FilterValue);
                            if (predicate != null)
                            {
                                if (hasDistinctDetailValues)
                                    reqStatusesQueryable = reqStatusesQueryable.Where(predicate);
                                else
                                    filterLambdas.Add(predicate);
                            }
                            continue;
                        }
                        if (!string.IsNullOrEmpty(pagedDataFilter.Path) && !string.IsNullOrEmpty(pagedDataFilter.FilterValue))
                        {
                            var containsExpression = reqStatusesQueryable.ContainsExpression(pagedDataFilter.Path,
                                pagedDataFilter.FilterValue);

                            if (containsExpression != null)
                                reqStatusesQueryable =
                                    reqStatusesQueryable.Where(containsExpression);
                        }
                    }

                    if (filterLambdas.Count > 0)
                        reqStatusesQueryable = WhereAny(reqStatusesQueryable, filterLambdas.ToArray());
                }

                if (operators.SortOrders != null && operators.SortOrders.Any())
                {
                    IOrderedQueryable<DeploymentRequestApiModel> orderedQuery = null;

                    for (var i = 0; i < operators.SortOrders.Count; i++)
                    {
                        if (operators.SortOrders[i] == null)
                            continue;
                        if (string.IsNullOrEmpty(operators.SortOrders[i].Path) ||
                            string.IsNullOrEmpty(operators.SortOrders[i].Direction))
                            continue;

                        var param = Expression.Parameter(typeof(DeploymentRequestApiModel), "DeploymentRequest");
                        var prop = Expression.PropertyOrField(param, operators.SortOrders[i].Path);

                        switch (prop.Type)
                        {
                            case Type boolType when boolType == typeof(bool):
                                {
                                    var expr = GetExpressionForOrdering<bool>(prop, param);
                                    orderedQuery = OrderScripts(operators, i, orderedQuery, reqStatusesQueryable, expr);
                                    break;
                                }
                            case Type stringType when stringType == typeof(string):
                                {
                                    var expr = GetExpressionForOrdering<string>(prop, param);
                                    orderedQuery = OrderScripts(operators, i, orderedQuery, reqStatusesQueryable, expr);
                                    break;
                                }
                            case Type intType when intType == typeof(int):
                                {
                                    var expr = GetExpressionForOrdering<int>(prop, param);
                                    orderedQuery = OrderScripts(operators, i, orderedQuery, reqStatusesQueryable, expr);
                                    break;
                                }
                        }
                    }

                    if (orderedQuery != null)
                        output = orderedQuery.AsNoTracking()
                            .Paginate(page, limit);
                }

                if (output == null)
                    output = reqStatusesQueryable.AsNoTracking()
                        .OrderBy(s => s.Id)
                        .Paginate(page, limit);

                return new GetRequestStatusesListResponseDto
                {
                    CurrentPage = output.CurrentPage,
                    TotalPages = output.TotalPages,
                    TotalItems = output.TotalItems,
                    Items = output.Items.ToList()
                };
            }
        }

        public void AppendLogToJob(int deploymentResultId, string log)
        {
            _log.LogDebug($"Initialising Context");
            using var context = _contextFactory.GetContext();
            _log.LogDebug($"Initialising Context...Done");
            _log.LogDebug($"Execute SQL");
            context.DeploymentResults
            .Where(dr => dr.Id==deploymentResultId)
            .ExecuteUpdate(setters =>
                setters.SetProperty(u => u.Log, u => u.Log + System.Environment.NewLine + log));
            _log.LogDebug($"Execute SQL...Done");
        }

        public static IQueryable<DeploymentRequestApiModel> GetDeploymentRequestApiModels(IDeploymentContext context, string userName, List<string> userSids)
        {
            var reqStatusesQueryable = from req in context.DeploymentRequests
                                       join envJoin in context.Environments on req.Environment equals
                                           envJoin.Name into envGroup
                                       from environment in envGroup.DefaultIfEmpty()
                                       let permissions =
                                           (from env in context.Environments
                                            join ac in context.AccessControls on env.ObjectId equals ac.ObjectId
                                            where environment != null && env.Name == environment.Name && (EF.Constant(userSids).Contains(ac.Sid) || ac.Pid != null && EF.Constant(userSids).Contains(ac.Pid))
                                            select new { ac.Allow, ac.Deny }).ToList()
                                       let hasDeny = permissions.Any(p => p.Deny != 0)
                                       let isPermissioned =
                                           !hasDeny && permissions.Any(p => (p.Allow & (int)(AccessLevel.Write | AccessLevel.Owner)) != 0)
                                       let isOwner =
                                           !hasDeny && permissions.Any(p => (p.Allow & (int)(AccessLevel.Owner)) != 0)
                                       select new DeploymentRequestApiModel
                                       {
                                           Id = req.Id,
                                           Components = req.Components,
                                           RequestedTime = req.RequestedTime,
                                           StartedTime = req.StartedTime,
                                           CompletedTime = req.CompletedTime,
                                           Status = req.Status,
                                           Log = req.Log,
                                           IsProd = req.IsProd,
                                           Project = req.Project,
                                           EnvironmentName = req.Environment,
                                           BuildNumber = req.BuildNumber,
                                           BuildUri = req.BuildUri,
                                           UserName = req.UserName,
                                           RequestDetails = req.RequestDetails,
                                           UncLogPath = req.UncLogPath,
                                           CancelledBy = req.CancelledBy,
                                           CancelledTime = req.CancelledTime,
                                           UserEditable = isOwner  || isPermissioned
                                       };

            //var sql = reqStatusesQueryable.ToString();
            //var items = reqStatusesQueryable.ToList();
            return reqStatusesQueryable;
        }

        private static IOrderedQueryable<DeploymentRequestApiModel> OrderScripts<T>(PagedDataOperators operators, int i, IOrderedQueryable<DeploymentRequestApiModel> orderedQuery,
            IQueryable<DeploymentRequestApiModel> scriptsQuery, Expression<Func<DeploymentRequestApiModel, T>> expr)
        {
            if (i == 0)
                switch (operators.SortOrders[i].Direction)
                {
                    case "asc":
                        orderedQuery = scriptsQuery.OrderBy(expr);
                        break;

                    case "desc":
                        orderedQuery = scriptsQuery.OrderByDescending(expr);
                        break;
                }
            else
                switch (operators.SortOrders[i].Direction)
                {
                    case "asc":
                        orderedQuery = orderedQuery?.ThenBy(expr);
                        break;

                    case "desc":
                        orderedQuery = orderedQuery?.ThenByDescending(expr);
                        break;
                }

            return orderedQuery;
        }

        internal static IQueryable<DeploymentRequestApiModel> ApplyStartedTimeFilter(
            IQueryable<DeploymentRequestApiModel> query,
            string filterPath,
            string? filterValue)
        {
            if (string.IsNullOrWhiteSpace(filterValue))
            {
                return query;
            }

            if (!DateTimeOffset.TryParse(
                    filterValue,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var startedTime))
            {
                return query.Where(_ => false);
            }

            Expression<Func<DeploymentRequestApiModel, bool>> startedTimePredicate =
                filterPath == "StartedTimeFrom"
                    ? req => req.StartedTime.HasValue && req.StartedTime.Value >= startedTime
                    : req => req.StartedTime.HasValue && req.StartedTime.Value < startedTime;

            return query.Where(startedTimePredicate);
        }

        private static Expression<Func<DeploymentRequestApiModel, R>> GetExpressionForOrdering<R>(MemberExpression prop, ParameterExpression param)
        {
            return Expression.Lambda<Func<DeploymentRequestApiModel, R>>(prop, param);
        }

        private static IQueryable<T> WhereAny<T>(
            IQueryable<T> source,
            params Expression<Func<T, bool>>[] predicates)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (predicates == null) throw new ArgumentNullException(nameof(predicates));
            if (predicates.Length == 0) return source.Where(x => false); // no matches!

            var predicate = predicates[0];
            for (var i = 1; i < predicates.Length; i++)
            {
                predicate = predicate.Or(predicates[i]);
            }
            return source.Where(predicate);
        }

        public void SetUncLogPathforRequest(int requestId, string uncLogPath)
        {
            using (var context = _contextFactory.GetContext())
            {
                context.DeploymentRequests.FirstOrDefault(dr => dr.Id == requestId).UncLogPath = uncLogPath;

                context.SaveChanges();
            }
        }
    }
}
