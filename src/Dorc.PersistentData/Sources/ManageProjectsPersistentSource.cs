using Dorc.ApiModel;
using Dorc.PersistentData.Contexts;
using Dorc.PersistentData.Extensions;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Security;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.EntityFrameworkCore;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Component = Dorc.PersistentData.Model.Component;

namespace Dorc.PersistentData.Sources
{
    public enum HttpRequestType
    {
        Post,
        Put
    }

    public partial class ManageProjectsPersistentSource : IManageProjectsPersistentSource
    {
        private readonly IDeploymentContextFactory _contextFactory;
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly IScriptsAuditPersistentSource _scriptsAuditPersistentSource;
        private readonly ISourceHostAllowList _sourceHostAllowList;

        public ManageProjectsPersistentSource(IDeploymentContextFactory contextFactory, IRequestsPersistentSource requestsPersistentSource, IScriptsAuditPersistentSource scriptsAuditPersistentSource, ISourceHostAllowList sourceHostAllowList)
        {
            _requestsPersistentSource = requestsPersistentSource;
            _contextFactory = contextFactory;
            _scriptsAuditPersistentSource = scriptsAuditPersistentSource;
            _sourceHostAllowList = sourceHostAllowList;
        }

        public void InsertRefDataAudit(string username, HttpRequestType requestType, RefDataApiModel refDataApiModel)
        {
            using (var context = _contextFactory.GetContext())
            {
                var refDataAudit = new RefDataAudit
                {
                    Date = DateTime.Now,
                    Username = username,
                    Project = context.Projects.First(x => x.Id == refDataApiModel.Project.ProjectId),
                    Json = JsonSerializer.Serialize(refDataApiModel, new JsonSerializerOptions { WriteIndented = true })
                };

                switch (requestType)
                {
                    case HttpRequestType.Post:
                        refDataAudit.Action = context.RefDataAuditActions.First(x =>
                            x.Action == ActionType.Create);
                        break;

                    case HttpRequestType.Put:
                        refDataAudit.Action = context.RefDataAuditActions.First(x =>
                            x.Action == ActionType.Update);
                        break;
                }

                context.RefDataAudits.Add(refDataAudit);
                context.SaveChanges();
            }
        }

        public GetRefDataAuditListResponseDto GetRefDataAuditByProjectId(int projectId, int limit, int page, PagedDataOperators operators)
        {
            using (var context = _contextFactory.GetContext())
            {
                var queryable = context.RefDataAudits
                    .Include(refDataAudit => refDataAudit.Action)
                    .Include(refDataAudit => refDataAudit.Project)
                    .Where(a => a.ProjectId == projectId);

                return RunPagedAuditQuery(context, queryable, limit, page, operators);
            }
        }

        public GetRefDataAuditListResponseDto GetRefDataAudit(int limit, int page, PagedDataOperators operators)
        {
            using (var context = _contextFactory.GetContext())
            {
                var queryable = context.RefDataAudits
                    .Include(refDataAudit => refDataAudit.Action)
                    .Include(refDataAudit => refDataAudit.Project)
                    .AsQueryable();

                return RunPagedAuditQuery(context, queryable, limit, page, operators);
            }
        }

        // Shared filter/sort/page/project pipeline for the per-project and cross-project audit
        // queries. RefDataAudit.ProjectId is non-nullable in the EF model but the database column
        // permits NULL (FK has ON DELETE SET NULL), so a row whose project was deleted may surface
        // with Project == null at runtime guard the projection accordingly.
        // The IDeploymentContext is required for the prior-Json lookup that powers the projects
        // audit page diff view: a correlated subquery is the cheapest way to fetch each row's
        // chronologically-prior same-project audit Json without N+1 round-trips or pulling the
        // full audit history into memory.
        private static GetRefDataAuditListResponseDto RunPagedAuditQuery(
            IDeploymentContext context,
            IQueryable<RefDataAudit> queryable,
            int limit, int page, PagedDataOperators operators)
        {
            PagedModel<RefDataAudit> output = null;

            var filterLambdas = new List<Expression<Func<RefDataAudit, bool>>>();
            if (operators.Filters != null && operators.Filters.Any())
            {
                var validFilters = operators.Filters
                    .Where(f => f != null
                        && !string.IsNullOrEmpty(f.Path)
                        && !string.IsNullOrEmpty(f.FilterValue));

                foreach (var pagedDataFilter in validFilters)
                {
                    var expr = queryable.ContainsExpression(pagedDataFilter.Path,
                            pagedDataFilter.FilterValue);
                    if (expr != null)
                    {
                        filterLambdas.Add(expr);
                    }
                }
            }

            if (filterLambdas.Count > 0)
            {
                queryable = WhereAll(queryable, filterLambdas.ToArray());
            }

            if (operators.SortOrders != null && operators.SortOrders.Any())
            {
                IOrderedQueryable<RefDataAudit> orderedQuery = null;

                for (var i = 0; i < operators.SortOrders.Count; i++)
                {
                    if (operators.SortOrders[i] == null)
                        continue;
                    if (string.IsNullOrEmpty(operators.SortOrders[i].Path) ||
                        string.IsNullOrEmpty(operators.SortOrders[i].Direction))
                        continue;

                    var param = Expression.Parameter(typeof(RefDataAudit), "RefDataAudit");
                    var prop = Expression.PropertyOrField(param, operators.SortOrders[i].Path);

                    switch (prop.Type)
                    {
                        case Type boolType when boolType == typeof(bool):
                            {
                                var expr = GetExpressionForOrdering<bool>(prop, param);
                                orderedQuery = OrderScripts(operators, i, orderedQuery, queryable, expr);
                                break;
                            }
                        case Type stringType when stringType == typeof(string):
                            {
                                var expr = GetExpressionForOrdering<string>(prop, param);
                                orderedQuery = OrderScripts(operators, i, orderedQuery, queryable, expr);
                                break;
                            }
                        case Type intType when intType == typeof(int):
                            {
                                var expr = GetExpressionForOrdering<int>(prop, param);
                                orderedQuery = OrderScripts(operators, i, orderedQuery, queryable, expr);
                                break;
                            }
                        case Type datetimeType when datetimeType == typeof(DateTime):
                            {
                                var expr = GetExpressionForOrdering<DateTime>(prop, param);
                                orderedQuery = OrderScripts(operators, i, orderedQuery, queryable, expr);
                                break;
                            }
                    }
                }

                if (orderedQuery != null)
                    output = orderedQuery.AsNoTracking()
                        .Paginate(page, limit);
            }

            if (output == null)
                output = queryable.AsNoTracking()
                    .OrderByDescending(s => s.Date)
                    .Paginate(page, limit);

            // For each row in the page, look up the chronologically-prior audit row's Json for
            // the same project. Implemented as a single EF query whose projection contains a
            // correlated subquery translates to one SQL statement with an OUTER APPLY (one
            // round-trip total, regardless of page size). Skips rows with NULL ProjectId
            // (orphaned/project-deleted) since prior-lookup is meaningless for them.
            var pagedAuditIds = output.Items.Select(a => a.RefDataAuditId).ToList();
            var priorJsonByAuditId = pagedAuditIds.Count == 0
                ? new Dictionary<int, string>()
                : context.RefDataAudits
                    .AsNoTracking()
                    .Where(a => pagedAuditIds.Contains(a.RefDataAuditId))
                    .Select(a => new
                    {
                        a.RefDataAuditId,
                        PriorJson = a.ProjectId == null
                            ? null
                            : context.RefDataAudits
                                .Where(p => p.ProjectId == a.ProjectId && p.Date < a.Date)
                                .OrderByDescending(p => p.Date)
                                .Select(p => p.Json)
                                .FirstOrDefault()
                    })
                    .ToDictionary(x => x.RefDataAuditId, x => x.PriorJson);

            return new GetRefDataAuditListResponseDto
            {
                CurrentPage = output.CurrentPage,
                TotalPages = output.TotalPages,
                TotalItems = output.TotalItems,
                Items = output.Items.Select(refDataAudit => new RefDataAuditApiModel
                {
                    RefDataAuditId = refDataAudit.RefDataAuditId,
                    ProjectId = refDataAudit.ProjectId,
                    PriorJson = priorJsonByAuditId.TryGetValue(refDataAudit.RefDataAuditId, out var pj) ? pj : null,
                    Project = refDataAudit.Project == null
                        ? null
                        : new ProjectApiModel
                        {
                            ProjectId = refDataAudit.Project.Id,
                            ArtefactsBuildRegex = refDataAudit.Project.ArtefactsBuildRegex,
                            ArtefactsSubPaths = refDataAudit.Project.ArtefactsSubPaths,
                            ArtefactsUrl = refDataAudit.Project.ArtefactsUrl,
                            ProjectDescription = refDataAudit.Project.Description,
                            ProjectName = refDataAudit.Project.Name
                        },
                    RefDataAuditActionId = refDataAudit.RefDataAuditActionId,
                    Action = refDataAudit.Action.Action.ToString(),
                    Username = refDataAudit.Username,
                    Date = refDataAudit.Date,
                    Json = refDataAudit.Json
                }).ToList()
            };
        }

        public IList<ComponentApiModel> GetOrderedComponents(int projectId)
        {
            using (var context = _contextFactory.GetContext())
            {
                var topLevelParentComponents = new List<Component>();
                var allComponents = new List<ComponentApiModel>();
                var components = context.Projects
                    .Include(p => p.Components)
                    .ThenInclude(p => p.Script)
                    .FirstOrDefault(p => p.Id == projectId)?.Components;

                foreach (var component in components)
                    topLevelParentComponents.Add(GetTopLevelParentComponent(component));

                topLevelParentComponents = topLevelParentComponents.Distinct().OrderBy(c => c.Name)
                    .Where(x => x.Projects.Any(p => p.Id == projectId)).ToList();

                GetChildComponentsInOrder(topLevelParentComponents, allComponents, projectId);

                return allComponents;
            }
        }

        public IList<ComponentApiModel> GetOrderedComponents(IEnumerable<string> components)
        {
            using (var context = _contextFactory.GetContext())
            {
                Dictionary<int, Component> topLevelParentComponents = new Dictionary<int, Component>();
                var allChildComponents = new List<Component>();

                var comps = context.Components
                    .Include(component => component.Children)
                    .Include(component => component.Parent)
                    .Include(component => component.Script)
                    .Where(c => components.Contains(c.Name));

                foreach (var component in comps)
                {
                    Component topLevelEnabledParentComponent = GetTopLevelEnabledParentComponent(component);

                    if (!topLevelParentComponents.ContainsKey(topLevelEnabledParentComponent.Id))
                    {
                        topLevelParentComponents.Add(topLevelEnabledParentComponent.Id, topLevelEnabledParentComponent);
                    }
                }

                GetChildComponentsInOrder(topLevelParentComponents.Values.OrderBy(c => c.Name), allChildComponents);

                return allChildComponents.Where(x => comps.Contains(x)).Select(MapToComponentApiModel).ToList();
            }
        }

        public void TraverseComponents(IEnumerable<ComponentApiModel> components, int? parentId, int projectId,
            Action<ComponentApiModel, int, int?, string> action, string username)
        {
            if (components == null) return;
            foreach (var component in components)
            {
                action(component, projectId, parentId, username);
                TraverseComponents(component.Children, component.ComponentId, projectId, action, username);
            }
        }
        public void TraverseComponents(IEnumerable<ComponentApiModel> components, int projectId,
            Action<ComponentApiModel, int> action)
        {
            if (components == null) return;
            foreach (var component in components)
            {
                action(component, projectId);
                TraverseComponents(component.Children, projectId, action);
            }
        }

        public void FlattenApiComponents(IEnumerable<ComponentApiModel> components,
            IList<ComponentApiModel> flattenedComponents)
        {
            if (components == null) return;
            foreach (var component in components)
            {
                flattenedComponents.Add(component);
                if (component.Children != null) FlattenApiComponents(component.Children, flattenedComponents);
            }
        }

        public void ValidateComponents(IList<ComponentApiModel> components, int projectId,
            HttpRequestType httpRequestType)
        {
            var flattenedComponents = new List<ComponentApiModel>();
            FlattenApiComponents(components, flattenedComponents);
            foreach (var component in flattenedComponents)
            {
                ValidateAllComponentIdsAreZero(component, httpRequestType);
                ValidateComponentNameAndIdAreNotEmpty(component);
                ValidateComponentNameCharacters(component);
                ValidateComponentIdsDoNotBelongToOtherProject(component, projectId);
                ValidateComponentNameDoesNotBelongToDifferentProject(component, projectId);
                ValidateNameLengthRestrictions(component);
                ValidateScriptPathIsConfined(component);
                ValidateTerraformSourceHost(component);
            }

            ValidateNoDuplicateComponentIdsOrNames(flattenedComponents);
        }

        public void CreateComponent(ComponentApiModel apiComponent, int projectId, int? parentId, string username)
        {
            if (apiComponent.ComponentId == 0)
            {
                ValidateTerraformSourceHost(apiComponent);

                using (var context = _contextFactory.GetContext())
                {
                    var duplicateComponent =
                        context.Components.FirstOrDefault(x =>
                            EF.Functions.Collate(x.Name, DeploymentContext.CaseInsensitiveCollation) ==
                            EF.Functions.Collate(apiComponent.ComponentName, DeploymentContext.CaseInsensitiveCollation));
                    if (duplicateComponent != null)
                    {
                        throw new ArgumentException("A component with this name already exists. Reuse it or choose another name.");
                    }

                    var component = new Component
                    {
                        Name = apiComponent.ComponentName,
                        Parent = context.Components.FirstOrDefault(x => x.Id == parentId),
                        ObjectId = Guid.NewGuid(),
                        Description = "Created via API",
                        IsEnabled = apiComponent.IsEnabled,
                        ComponentType = apiComponent.ComponentType,
                        TerraformSourceType = apiComponent.TerraformSourceType,
                        TerraformGitBranch = apiComponent.TerraformGitBranch,
                        TerraformSubPath = apiComponent.TerraformSubPath,
                        TerraformTemplateName = apiComponent.TerraformTemplateName,
                        TerraformTemplateVersion = apiComponent.TerraformTemplateVersion,
                    };

                    // Only create Script entity for PowerShell components and Terraform with SharedFolder type
                    // Terraform components may have ScriptPath (for SharedFolder type) but don't use Script entities
                    if ((apiComponent.ComponentType == ComponentType.PowerShell || (apiComponent.ComponentType == ComponentType.Terraform && apiComponent.TerraformSourceType == TerraformSourceType.SharedFolder))
                        && apiComponent.ScriptPath != null)
                    {
                        var script = new Script
                        {
                            Name = apiComponent.ComponentName,
                            Path = apiComponent.ScriptPath,
                            NonProdOnly = apiComponent.NonProdOnly,
                            IsPathJSON = IsScriptPathJson(apiComponent.ScriptPath),
                            PowerShellVersionNumber = apiComponent.PSVersion.ToSafePsVersionString()
                        };

                        component.Script = script;
                    }

                    component.Projects = new List<Project> { context.Projects.First(x => x.Id == projectId) };
                    context.Components.Add(component);
                    context.SaveChanges();
                    apiComponent.ComponentId = component.Id;

                    if (component.Script != null)
                    {
                        var projectName = context.Projects.First(x => x.Id == projectId).Name;
                        var toValue = $"Name={component.Script.Name}; Path={component.Script.Path}; NonProdOnly={component.Script.NonProdOnly}; IsEnabled={component.IsEnabled}; PSVersion={component.Script.PowerShellVersionNumber}";
                        _scriptsAuditPersistentSource.AddRecord(
                            component.Script.Id, component.Script.Name, string.Empty, toValue,
                            username, "Insert", projectName);
                    }
                }
            }
        }

        public void UpdateComponent(ComponentApiModel apiComponent, int projectId, int? parentId, string username)
        {
            if (apiComponent.ComponentId == 0)
                return;

            ValidateTerraformSourceHost(apiComponent);

            using (var context = _contextFactory.GetContext())
            {
                var component = context.Components
                    .Include(c => c.Projects)
                    .Include(s => s.Script)
                    .ThenInclude(s => s.Components)
                    .Include(c => c.Parent)
                    .First(x => x.Id == apiComponent.ComponentId);

                var wasOrphaned = component.Projects.Count == 0;
                if (component.TerraformSourceType == TerraformSourceType.Catalog &&
                    (component.Name != apiComponent.ComponentName ||
                     apiComponent.ComponentType != ComponentType.Terraform ||
                     apiComponent.TerraformSourceType != TerraformSourceType.Catalog ||
                     component.TerraformTemplateName != apiComponent.TerraformTemplateName ||
                     component.TerraformTemplateVersion != apiComponent.TerraformTemplateVersion))
                    throw new ArgumentException("Catalog identity and version cannot be changed through reference-data edits. Use the explicit module upgrade flow; renaming or source migration requires an operator-reviewed state procedure.");

                if (wasOrphaned)
                    component.Projects.Add(
                        context.Projects.FirstOrDefault(x => x.Id == projectId)); // will new parent id get set?

                DuplicateComponent(apiComponent, component, context); // if name is changed to existing name, rename existing one

                var oldScriptName = component.Script?.Name;
                var oldScriptPath = component.Script?.Path;
                var oldNonProdOnly = component.Script?.NonProdOnly;
                var oldIsEnabled = component.IsEnabled;
                var oldPsVersion = component.Script?.PowerShellVersionNumber;
                var hadScript = component.Script != null;

                component.Name = apiComponent.ComponentName;
                component.IsEnabled = apiComponent.IsEnabled;
                component.StopOnFailure = apiComponent.StopOnFailure;
                component.ComponentType = apiComponent.ComponentType;
                component.TerraformSourceType = apiComponent.TerraformSourceType;
                component.TerraformGitBranch = apiComponent.TerraformGitBranch;
                component.TerraformSubPath = apiComponent.TerraformSubPath;
                component.TerraformTemplateName = apiComponent.TerraformTemplateName;
                component.TerraformTemplateVersion = apiComponent.TerraformTemplateVersion;

                if (component.Parent == null && parentId != null)
                    component.Parent = context.Components.First(x => x.Id == parentId);
                else if (component.Parent != null && parentId == null)
                    component.Parent = null;
                else if (component.Parent != null && parentId != null)
                    if (component.Parent.Id != parentId)
                        component.Parent = context.Components.First(x => x.Id == parentId);

                // Handle script updates for PowerShell components and Terraform components with SharedFolder type
                // Terraform components use ScriptPath as shared folder path
                if (apiComponent.ComponentType == ComponentType.PowerShell || (apiComponent.ComponentType == ComponentType.Terraform && apiComponent.TerraformSourceType == TerraformSourceType.SharedFolder))
                {
                    var oldScript = component.Script;
                    var isScriptShared = oldScript != null && oldScript.Components.Count > 1;

                    // if new script path is not null - update script properties
                    if (apiComponent.ScriptPath != null)
                    {
                        // Component has a script path
                        if (oldScript != null)
                        {
                            // Check if script content is changing
                            var isScriptContentChanged = oldScript.Path != apiComponent.ScriptPath
                                || oldScript.NonProdOnly != apiComponent.NonProdOnly
                                || oldScript.Name != apiComponent.ComponentName
                                || oldScript.PowerShellVersionNumber != apiComponent.PSVersion.ToSafePsVersionString();

                            if (isScriptContentChanged)
                            {
                                var retainedContentHash = ScriptContentHash.RetainForPath(
                                    oldScript.ContentHash, oldScript.Path, apiComponent.ScriptPath);

                                if (isScriptShared)
                                {
                                    // Script is shared with other components, create a new script
                                    var newScript = new Script
                                    {
                                        Name = apiComponent.ComponentName,
                                        Path = apiComponent.ScriptPath,
                                        NonProdOnly = apiComponent.NonProdOnly,
                                        IsPathJSON = IsScriptPathJson(apiComponent.ScriptPath),
                                        PowerShellVersionNumber = apiComponent.PSVersion.ToSafePsVersionString(),
                                        ContentHash = retainedContentHash
                                    };
                                    component.Script = newScript;
                                }
                                else
                                {
                                    // Script is not shared, update it
                                    var pathChanged = !string.Equals(oldScript.Path, apiComponent.ScriptPath, StringComparison.Ordinal);
                                    oldScript.Name = apiComponent.ComponentName;
                                    oldScript.Path = apiComponent.ScriptPath;
                                    oldScript.NonProdOnly = apiComponent.NonProdOnly;
                                    oldScript.IsPathJSON = IsScriptPathJson(apiComponent.ScriptPath);
                                    oldScript.PowerShellVersionNumber = apiComponent.PSVersion.ToSafePsVersionString();
                                    oldScript.ContentHash = retainedContentHash;
                                    if (pathChanged)
                                    {
                                        var scriptEntry = context.Entry(oldScript);
                                        if (scriptEntry is not null)
                                        {
                                            scriptEntry.Property(s => s.ContentHash).IsModified = true;
                                        }
                                    }
                                }
                            }
                            else
                            {
                                // Script content unchanged, only update name if needed
                                if (oldScript.Name != apiComponent.ComponentName)
                                {
                                    if (isScriptShared)
                                    {
                                        // Script is shared, create new script with updated name
                                        var newScript = new Script
                                        {
                                            Name = apiComponent.ComponentName,
                                            Path = apiComponent.ScriptPath,
                                            NonProdOnly = apiComponent.NonProdOnly,
                                            IsPathJSON = IsScriptPathJson(apiComponent.ScriptPath),
                                            PowerShellVersionNumber = apiComponent.PSVersion.ToSafePsVersionString(),
                                            ContentHash = ScriptContentHash.RetainForPath(
                                                oldScript.ContentHash, oldScript.Path, apiComponent.ScriptPath)
                                        };
                                        component.Script = newScript;
                                    }
                                    else
                                    {
                                        oldScript.Name = apiComponent.ComponentName;
                                    }
                                }
                            }
                        }
                        else
                        {
                            // Component didn't have a script, create new one
                            var script = new Script
                            {
                                Name = apiComponent.ComponentName,
                                Path = apiComponent.ScriptPath,
                                NonProdOnly = apiComponent.NonProdOnly,
                                IsPathJSON = IsScriptPathJson(apiComponent.ScriptPath),
                                PowerShellVersionNumber = apiComponent.PSVersion.ToSafePsVersionString()
                            };
                            component.Script = script;
                        }
                    }
                    else if (oldScript != null) // new script path is null, removing script record
                    {
                        removeScriptFromComponent(context, component, oldScript);
                    }
                }
                else if (apiComponent.ComponentType == ComponentType.Terraform)
                {
                    // For Terraform components, ScriptPath is used for SharedFolder source type
                    // but we don't create Script entities for Terraform components, just ensure no script is associated if one exists
                    if (component.Script != null)
                    {
                        removeScriptFromComponent(context, component, component.Script);
                    }
                }

                context.SaveChanges();

                var projectNames = string.Join(", ", component.Projects.Select(p => p.Name).Distinct());
                if (wasOrphaned && component.Script != null)
                {
                    var toValue = $"Name={component.Script.Name}; Path={component.Script.Path}; NonProdOnly={component.Script.NonProdOnly}; IsEnabled={component.IsEnabled}; PSVersion={component.Script.PowerShellVersionNumber}";
                    _scriptsAuditPersistentSource.AddRecord(
                        component.Script.Id, component.Script.Name, string.Empty, toValue,
                        username, "Insert", projectNames);
                }
                else if (hadScript && component.Script != null)
                {
                    var fromValue = $"Name={oldScriptName}; Path={oldScriptPath}; NonProdOnly={oldNonProdOnly}; IsEnabled={oldIsEnabled}; PSVersion={oldPsVersion}";
                    var toValue = $"Name={component.Script.Name}; Path={component.Script.Path}; NonProdOnly={component.Script.NonProdOnly}; IsEnabled={component.IsEnabled}; PSVersion={component.Script.PowerShellVersionNumber}";
                    _scriptsAuditPersistentSource.AddRecord(
                        component.Script.Id, component.Script.Name, fromValue, toValue,
                        username, "Update", projectNames);
                }
                else if (!hadScript && component.Script != null)
                {
                    var toValue = $"Name={component.Script.Name}; Path={component.Script.Path}; NonProdOnly={component.Script.NonProdOnly}; IsEnabled={component.IsEnabled}; PSVersion={component.Script.PowerShellVersionNumber}";
                    _scriptsAuditPersistentSource.AddRecord(
                        component.Script.Id, component.Script.Name, string.Empty, toValue,
                        username, "Insert", projectNames);
                }
                else if (hadScript && component.Script == null)
                {
                    var fromValue = $"Name={oldScriptName}; Path={oldScriptPath}; NonProdOnly={oldNonProdOnly}; IsEnabled={oldIsEnabled}; PSVersion={oldPsVersion}";
                    _scriptsAuditPersistentSource.AddRecord(
                        0, oldScriptName ?? string.Empty, fromValue, string.Empty,
                        username, "Delete", projectNames);
                }
            }
        }

        private static void removeScriptFromComponent(IDeploymentContext context, Component component, Script oldScript)
        {
            var isScriptShared = oldScript != null && oldScript.Components.Count > 1;

            if (isScriptShared)
            {
                // Script is shared, just remove reference
                component.Script = null;
                component.ScriptId = null;
            }
            else
            {
                // Script is not shared, delete it
                component.Script = null;
                component.ScriptId = null;
                context.Scripts.Remove(oldScript);
            }
        }

        private static void DuplicateComponent(ComponentApiModel apiComponent, Component component, IDeploymentContext context)
        {
            if (component.Name.Equals(apiComponent.ComponentName, StringComparison.OrdinalIgnoreCase))
                return;

            var duplicateComponent =
                context.Components.FirstOrDefault(x =>
                    EF.Functions.Collate(x.Name, DeploymentContext.CaseInsensitiveCollation) ==
                    EF.Functions.Collate(apiComponent.ComponentName, DeploymentContext.CaseInsensitiveCollation));
            if (duplicateComponent != null)
            {
                throw new ArgumentException("A component with this name already exists. Choose another name.");
            }
        }

        public void DeleteComponents(IList<ComponentApiModel> apiComponents, int projectId, string username)
        {
            using (var context = _contextFactory.GetContext())
            {
                var components = context.Components
                    .Include(c => c.Projects)
                    .Include(c => c.Script)
                    .Where(x => x.Projects.Any(p => p.Id == projectId)).ToList();
                var componentsToDelete = components.Where(x => apiComponents.All(y => y.ComponentId != x.Id));
                foreach (var component in componentsToDelete)
                {
                    var projectNames = string.Join(", ", component.Projects.Select(p => p.Name).Distinct());

                    if (component.Script != null)
                    {
                        var fromValue = $"Name={component.Script.Name}; Path={component.Script.Path}; NonProdOnly={component.Script.NonProdOnly}; IsEnabled={component.IsEnabled}; PSVersion={component.Script.PowerShellVersionNumber}";
                        _scriptsAuditPersistentSource.AddRecord(
                            component.Script.Id, component.Script.Name, fromValue, string.Empty,
                            username, "Delete", projectNames);
                    }

                    component.Description = "ProjectId:" + projectId;
                    component.Projects.Remove(component.Projects.Single(p => p.Id == projectId));
                }

                context.SaveChanges();
            }
        }

        public ReleaseInformationApiModel GetRequestDetails(int requestId)
        {
            var deploymentRequest = _requestsPersistentSource.GetRequest(requestId);
            var releaseInfo = new ReleaseInformationApiModel
            {
                Build = deploymentRequest.BuildNumber,
                Components = deploymentRequest.Components.Split('|'),
                Project = deploymentRequest.Project
            };
            return releaseInfo;
        }

        public bool GetStatusOfRequest(int requestId)
        {
            return _requestsPersistentSource.GetRequest(requestId).Status.Equals("Complete");
        }

        private void GetChildComponentsInOrder(IEnumerable<Component> components,
            ICollection<Component> allChildComponents)
        {
            if (components == null) return;

            foreach (var component in components)
            {
                IList<Component> loadedChildren = new List<Component>();
                using (var context = _contextFactory.GetContext())
                {
                    loadedChildren = context.Components
                        .Where(c => c.Parent.Id == component.Id)
                        .ToList();

                    component.Children = loadedChildren;
                }

                allChildComponents.Add(component);
                GetChildComponentsInOrder(component.Children.OrderBy(c => c.Name), allChildComponents);
            }
        }

        private Component GetTopLevelEnabledParentComponent(Component component)
        {
            return component.Parent == null
                || !component.Parent.IsEnabled
                ? component
                : GetTopLevelEnabledParentComponent(component.Parent);
        }

        private static Component GetTopLevelParentComponent(Component component)
        {
            return component.Parent == null ? component : GetTopLevelParentComponent(component.Parent);
        }

        private static void GetChildComponentsInOrder(IList<Component> efComponents, IList<ComponentApiModel> apiComponents,
            int projectId)
        {
            if (efComponents == null) return;

            for (var i = 0; i < efComponents.Count; ++i)
            {
                apiComponents.Add(MapToComponentApiModel(efComponents[i]));
                apiComponents[i].Children = new List<ComponentApiModel>();
                GetChildComponentsInOrder(
                    efComponents[i].Children.OrderBy(c => c.Name).Where(x => x.Projects.Any(p => p.Id == projectId))
                        .ToList(), apiComponents[i].Children, projectId);
            }
        }

        private static ComponentApiModel MapToComponentApiModel(Component comp)
        {
            var script = comp.Script;
            if (script != null)
                return new ComponentApiModel
                {
                    ComponentId = comp.Id,
                    ComponentName = comp.Name,
                    ScriptPath = script.Path,
                    NonProdOnly = script.NonProdOnly,
                    StopOnFailure = comp.StopOnFailure,
                    IsEnabled = comp.IsEnabled,
                    ParentId = comp.Parent != null ? comp.Parent.Id : 0,
                    ComponentType = comp.ComponentType,
                    TerraformSourceType = comp.TerraformSourceType,
                    TerraformGitBranch = comp.TerraformGitBranch,
                    TerraformSubPath = comp.TerraformSubPath,
                    TerraformTemplateName = comp.TerraformTemplateName,
                    TerraformTemplateVersion = comp.TerraformTemplateVersion,
                    PSVersion = script.PowerShellVersionNumber
                };

            return new ComponentApiModel
            {
                ComponentId = comp.Id,
                ComponentName = comp.Name,
                ScriptPath = string.Empty,
                NonProdOnly = true,
                StopOnFailure = comp.StopOnFailure,
                IsEnabled = comp.IsEnabled,
                ParentId = comp.Parent != null ? comp.Parent.Id : 0,
                ComponentType = comp.ComponentType,
                TerraformSourceType = comp.TerraformSourceType,
                TerraformGitBranch = comp.TerraformGitBranch,
                TerraformSubPath = comp.TerraformSubPath,
                TerraformTemplateName = comp.TerraformTemplateName,
                TerraformTemplateVersion = comp.TerraformTemplateVersion,
            };
        }



        private static void ValidateAllComponentIdsAreZero(ComponentApiModel component, HttpRequestType httpRequestType)
        {
            if (httpRequestType != HttpRequestType.Post)
                return;

            if (component.ComponentId != 0)
                throw new ArgumentOutOfRangeException(nameof(component), "In a Post Call, all component ids should be 0");
        }

        private static readonly Regex AllowedComponentNameRegex = new(
            @"^[a-zA-Z0-9 ,./?|:;'""<>()\[\]{}_*&$#@!\-=+]+$",
            RegexOptions.Compiled);

        private static void ValidateComponentNameCharacters(ComponentApiModel component)
        {
            if (!AllowedComponentNameRegex.IsMatch(component.ComponentName))
                throw new ArgumentOutOfRangeException(nameof(component),
                    "Component '" + component.ComponentName +
                    "' contains invalid characters. Only alphanumeric characters, spaces, and the following symbols are allowed: ,./?|:;'\"<>()[]{}_*&$#@!-=+");
        }

        /// <summary>
        /// Rejects a script path that could resolve outside the script root once joined to it.
        ///
        /// Applies to PowerShell components only. A Terraform component's ScriptPath is not a
        /// script relative to the root — for the SharedFolder source type it *is* the location,
        /// and is legitimately an absolute UNC path. Confining it needs a host allow-list rather
        /// than a relativity rule, which is a different control; see W-5a.
        ///
        /// This constrains what is written from here on. It deliberately does not inspect
        /// stored data: existing components keep working, and remediating them is its own step
        /// so that enforcement never becomes a flag day.
        /// </summary>
        private static void ValidateScriptPathIsConfined(ComponentApiModel component)
        {
            if (component.ComponentType != ComponentType.PowerShell)
            {
                return;
            }

            var confinement = ScriptPathConfinement.Check(component.ScriptPath);
            if (!confinement.Allowed)
            {
                throw new ArgumentOutOfRangeException(nameof(component),
                    "Component '" + component.ComponentName + "' has a script path that cannot be"
                    + " accepted, because " + confinement.Reason);
            }
        }

        /// <summary>
        /// Rejects a Terraform component naming a source location the deployment is not
        /// permitted to provision code from.
        ///
        /// This is the other half of the script path question. For a PowerShell component the
        /// path is relative to the script root and confined by that relativity; for a Terraform
        /// component on the SharedFolder source type it IS the location, legitimately absolute,
        /// and so needs a host allow-list instead. Same field, same rights to set it, same
        /// outcome if it is unconstrained - code provisioned from somewhere of the setter's
        /// choosing and executed as the deployment account.
        /// </summary>
        private void ValidateTerraformSourceHost(ComponentApiModel component)
        {
            if (component.ComponentType != ComponentType.Terraform
                || _sourceHostAllowList.IsUnconfigured)
            {
                return;
            }

            var source = _sourceHostAllowList.CheckTerraformSource(component.ScriptPath);
            if (!source.Allowed)
            {
                throw new ArgumentOutOfRangeException(nameof(component),
                    "Component '" + component.ComponentName + "' has a Terraform source location that"
                    + " cannot be accepted, because " + source.Reason);
            }
        }

        private static void ValidateNameLengthRestrictions(ComponentApiModel component)
        {
            if (component.ComponentName.Length > 64)
                throw new ArgumentOutOfRangeException(nameof(component), "Component '" + component.ComponentName + "' must be no longer than 64 characters");
        }

        private static void ValidateComponentNameAndIdAreNotEmpty(ComponentApiModel component)
        {
            if (component.ComponentName == null) throw new ArgumentOutOfRangeException(nameof(component), "Component Name can not be null");
            if (component.ComponentId == null) throw new ArgumentOutOfRangeException(nameof(component), "Component Id can not be null");
        }

        private void ValidateComponentNameDoesNotBelongToDifferentProject(ComponentApiModel apiComponent, int projectId)
        {
            using (var context = _contextFactory.GetContext())
            {
                var component = context.Components
                    .Include(c => c.Projects)
                    .FirstOrDefault(x =>
                        EF.Functions.Collate(x.Name, DeploymentContext.CaseInsensitiveCollation) ==
                        EF.Functions.Collate(apiComponent.ComponentName, DeploymentContext.CaseInsensitiveCollation));

                if (component == null)
                    return;
                if (component.Id == apiComponent.ComponentId && component.Projects.Any(p => p.Id == projectId))
                    return;

                if (component.Projects.Count == 0)
                {
                    if (component.Description != null && !component.Description.Equals("ProjectId:" + projectId,
                            StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentOutOfRangeException(nameof(apiComponent), "component id: " + apiComponent.ComponentName +
                                            " Belongs to other Project");
                }
                else
                {
                    foreach (var project in component.Projects)
                        if (project.Id != projectId)
                            throw new ArgumentOutOfRangeException(nameof(apiComponent), "component Name: " + apiComponent.ComponentName +
                                                " Belongs to Project: " + project.Name);
                }
            }
        }

        private void ValidateNoDuplicateComponentIdsOrNames(IEnumerable<ComponentApiModel> components)
        {
            foreach (var component in components)
            {
                if (components.Count(x =>
                        x.ComponentName.Equals(component.ComponentName, StringComparison.OrdinalIgnoreCase)) >
                    1)
                    throw new ArgumentOutOfRangeException(nameof(components), "component Name: '" + component.ComponentName + "' is listed multiple times");
                if (component.ComponentId != 0)
                    if (components.Count(x => x.ComponentId.Equals(component.ComponentId)) > 1)
                        throw new ArgumentOutOfRangeException(nameof(components), "component Id: " + component.ComponentId + " is listed multiple times");
            }
        }

        private void ValidateComponentIdsDoNotBelongToOtherProject(ComponentApiModel apiComponent, int projectId)
        {
            if (apiComponent.ComponentId == 0)
                return;

            using (var context = _contextFactory.GetContext())
            {
                var component = context.Components
                    .Include(c => c.Projects)
                    .FirstOrDefault(x => x.Id.Equals((int)apiComponent.ComponentId));
                if (component != null && component.Projects.Any(p => p.Id == projectId))
                    return;

                if (component != null)
                    if (component.Projects.Count == 0 && component.Description != null)
                    {
                        if (!component.Description.Equals("ProjectId:" + projectId,
                                StringComparison.OrdinalIgnoreCase))
                            throw new ArgumentOutOfRangeException(nameof(apiComponent), "component id: " + apiComponent.ComponentId +
                                                " Belongs to other Project");
                    }
                    else
                    {
                        foreach (var project in component.Projects)
                            if (project.Id != projectId)
                                throw new ArgumentOutOfRangeException(nameof(component), "component Name: " + apiComponent.ComponentName + //here
                                                    " Belongs to other Project: " + project.Name);
                    }
                else
                    throw new ArgumentOutOfRangeException(nameof(component), "component Id: " + apiComponent.ComponentId +
                                        " can not be located in database");
            }
        }

        private static bool IsScriptPathJson(string scriptPath)
        {
            if (string.IsNullOrWhiteSpace(scriptPath))
                return false;
            try
            {
                JsonNode.Parse(scriptPath);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static IOrderedQueryable<RefDataAudit> OrderScripts<T>(PagedDataOperators operators, int i, IOrderedQueryable<RefDataAudit> orderedQuery,
            IQueryable<RefDataAudit> scriptsQuery, Expression<Func<RefDataAudit, T>> expr)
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

        private static Expression<Func<RefDataAudit, R>> GetExpressionForOrdering<R>(MemberExpression prop, ParameterExpression param)
        {
            return Expression.Lambda<Func<RefDataAudit, R>>(prop, param);
        }

        private static IQueryable<T> WhereAll<T>(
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
    }
}