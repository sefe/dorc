using System.Linq.Expressions;
using System.Security.Principal;
using Dorc.ApiModel;
using Dorc.PersistentData.Contexts;
using Dorc.PersistentData.Extensions;
using Dorc.PersistentData.Model;
using Microsoft.EntityFrameworkCore;

namespace Dorc.PersistentData.Sources
{
    public abstract class PagingPersistentSourceBase
    {
        protected abstract IClaimsPrincipalReader ClaimsPrincipalReader { get; }

        protected Dictionary<string, EnvironmentPrivInfo> GetEnvironmentPrivInfos(
            IPrincipal user,
            IDeploymentContext context,
            IEnumerable<string> environments
            )
        {
            string username = ClaimsPrincipalReader.GetUserLogin(user);
            var userSids = ClaimsPrincipalReader.GetIdentifiersForUser(user);

            var envGroups = (from ed in context.Environments
                join environment in context.Environments on ed.Name equals environment.Name
                join ac in context.AccessControls on environment.ObjectId equals ac.ObjectId
                    into accessControlEnvironments
                from allAccessControlEnvironments in accessControlEnvironments.DefaultIfEmpty()
                where environments.Contains(ed.Name)
                let permissions = (from envDetail in context.Environments
                    join env in context.Environments on envDetail.Name equals env.Name
                    join ac in context.AccessControls on env.ObjectId equals ac.ObjectId
                    where env.Name == environment.Name && (EF.Constant(userSids).Contains(ac.Sid) || ac.Pid != null && EF.Constant(userSids).Contains(ac.Pid))
                    select new { ac.Allow, ac.Deny }).ToList()
                let hasDeny = permissions.Any(p => p.Deny != 0)
                let hasPermission = !hasDeny && permissions.Any(p => (p.Allow & (int)(AccessLevel.Write | AccessLevel.Owner)) != 0)
                select new EnvironmentPrivInfo
                {
                    Environment = ed,
                    IsOwner = !hasDeny && permissions.Any(p => (p.Allow & (int)AccessLevel.Owner) != 0),
                    HasPermission = hasPermission
                }).GroupBy(info => info.Environment.Name);


            // Need to collapse environments down to singular objects
            var envPrivilegeInfos = new Dictionary<string, EnvironmentPrivInfo>();
            foreach (var envGroup in envGroups)
            {
                var epi = envGroup.First();
                envPrivilegeInfos.Add(envGroup.Key, new EnvironmentPrivInfo
                {
                    Environment = epi.Environment,
                    IsOwner = epi.IsOwner,
                    HasPermission = envGroup.Any(i => i.HasPermission)
                });
            }

            return envPrivilegeInfos;
        }

        protected Dictionary<string, EnvironmentPrivInfo> GetEnvironmentPrivInfos(
            IPrincipal user,
            IDeploymentContext context
            )
        {
            string username = ClaimsPrincipalReader.GetUserLogin(user);
            var userSids = ClaimsPrincipalReader.GetIdentifiersForUser(user);

            var envGroups = (from ed in context.Environments
                join environment in context.Environments on ed.Name equals environment.Name
                join ac in context.AccessControls on environment.ObjectId equals ac.ObjectId
                    into accessControlEnvironments
                from allAccessControlEnvironments in accessControlEnvironments.DefaultIfEmpty()
                let permissions = (from envDetail in context.Environments
                                join env in context.Environments on envDetail.Name equals env.Name
                                join ac in context.AccessControls on env.ObjectId equals ac.ObjectId
                                where env.Name == environment.Name && (EF.Constant(userSids).Contains(ac.Sid) || ac.Pid != null && EF.Constant(userSids).Contains(ac.Pid))
                                select new { ac.Allow, ac.Deny }).ToList()
                let hasDeny = permissions.Any(p => p.Deny != 0)
                let hasPermission = !hasDeny && permissions.Any(p => (p.Allow & (int)(AccessLevel.Write | AccessLevel.Owner)) != 0)
                select new EnvironmentPrivInfo
                {
                    Environment = ed,
                    IsOwner = !hasDeny && permissions.Any(p => (p.Allow & (int)AccessLevel.Owner) != 0),
                    HasPermission = hasPermission
                }).GroupBy(info => info.Environment.Name);


            // Need to collapse environments down to singular objects
            var envPrivilegeInfos = new Dictionary<string, EnvironmentPrivInfo>();
            foreach (var envGroup in envGroups)
            {
                var epi = envGroup.First();
                envPrivilegeInfos.Add(envGroup.Key, new EnvironmentPrivInfo
                {
                    Environment = epi.Environment,
                    IsOwner = epi.IsOwner,
                    HasPermission = envGroup.Any(i => i.HasPermission)
                });
            }

            return envPrivilegeInfos;
        }

        protected static Expression<Func<T, R>> GetExpressionForOrdering<T,R>(MemberExpression prop, ParameterExpression param)
        {
            return Expression.Lambda<Func<T, R>>(prop, param);
        }

        protected IQueryable<T> WhereAll<T>(
            IQueryable<T> source,
            params Expression<Func<T, bool>>[] predicates)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (predicates == null) throw new ArgumentNullException(nameof(predicates));
            if (predicates.Length == 0) return source.Where(x => false); // no matches!
            if (predicates.Length == 1) return source.Where(predicates[0]); // simple

            Expression<Func<T, bool>> pred = null;
            for (var i = 0; i < predicates.Length; i++)
            {
                pred = pred == null
                    ? predicates[i]
                    : pred.And(predicates[i]);
            }
            return source.Where(pred);
        }

        protected static IOrderedQueryable<T> OrderScripts<T, R>(PagedDataOperators operators, int i, IOrderedQueryable<T> orderedQuery,
            IQueryable<T> scriptsQuery, Expression<Func<T, R>> expr)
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
    }
}
