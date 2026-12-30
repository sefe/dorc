using System.Text.Json;
using Dorc.Api.Interfaces;
using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using Dorc.PersistentData;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;

namespace Dorc.Api.Controllers
{
    [Authorize]
    [ApiController]
    [Route("[controller]")]
    public class RefDataEnvironmentsDetailsController : ControllerBase
    {
        private readonly IApiServices apiServices;
        private readonly IServersPersistentSource serversPersistentSource;
        private readonly IDatabasesPersistentSource databasesPersistentSource;
        private readonly IEnvironmentsPersistentSource environmentsPersistentSource;
        private readonly ISecurityPrivilegesChecker securityService;
        private readonly IServersAuditPersistentSource _serversAuditPersistentSource;
        private readonly IDatabasesAuditPersistentSource _databasesAuditPersistentSource;
        private readonly IClaimsPrincipalReader _claimsPrincipalReader;
        private readonly IRolePrivilegesChecker _rolePrivilegesChecker;

        public RefDataEnvironmentsDetailsController(
            IApiServices apiServices,
            IServersPersistentSource serversPersistentSource,
            IDatabasesPersistentSource databasesPersistentSource,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            ISecurityPrivilegesChecker securityService,
            IServersAuditPersistentSource serversAuditPersistentSource,
            IDatabasesAuditPersistentSource databasesAuditPersistentSource,
            IClaimsPrincipalReader claimsPrincipalReader,
            IRolePrivilegesChecker rolePrivilegesChecker)
        {
            this.securityService = securityService;
            this.environmentsPersistentSource = environmentsPersistentSource;
            this.databasesPersistentSource = databasesPersistentSource;
            this.serversPersistentSource = serversPersistentSource;
            this.apiServices = apiServices;
            _serversAuditPersistentSource = serversAuditPersistentSource;
            _databasesAuditPersistentSource = databasesAuditPersistentSource;
            _claimsPrincipalReader = claimsPrincipalReader;
            _rolePrivilegesChecker = rolePrivilegesChecker;
        }

        /// <summary>
        ///     Return detailed information about environment items: db's, apps and etc
        /// </summary>
        /// <param name="id">Environment ID</param>
        /// <returns>Json string with EnvironmentContentApiModel object</returns>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(EnvironmentContentApiModel))]
        [HttpGet("{id:int}")]
        public IActionResult Get(int id)
        {
            var environmentsDetails = apiServices.GetEnvironmentsDetails(id, User);
            return StatusCode(StatusCodes.Status200OK, environmentsDetails);
        }

        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(IEnumerable<EnvironmentApiModel>))]
        [HttpGet("GetEnvironmentsForDatabase")]
        public IActionResult GetEnvironmentsForDatabase(string serverName, string databaseName)
        {
            var environmentsDetails = environmentsPersistentSource.GetEnvironmentsForDatabase(databaseName, serverName, User);
            return StatusCode(StatusCodes.Status200OK, environmentsDetails);
        }

        /// <summary>
        ///     Return detailed information about component statues for the environment
        /// </summary>
        /// <returns>Json string with EnvironmentContentApiModel object</returns>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(IEnumerable<EnvironmentContentBuildsApiModel>))]
        [HttpGet("GetComponentStatues")]
        public IActionResult GetComponentStatues([FromQuery] string envName, [FromQuery] string cutoffDateTime)
        {
            var env = environmentsPersistentSource.GetEnvironment(envName, User);
            if (env == null)
                return StatusCode(StatusCodes.Status400BadRequest, "No access to specified environment");

            var environmentContentBuildsApiModels = environmentsPersistentSource
                .GetEnvironmentComponentStatuses(envName, DateTime.Parse(cutoffDateTime));
            return StatusCode(StatusCodes.Status200OK, environmentContentBuildsApiModels);
        }

        /// <summary>
        /// Returns Environment components
        /// </summary>
        /// <param name="id">environment ID</param>
        /// <param name="type">component: [database=0|server=1]</param>
        /// <returns></returns>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(EnvironmentComponentsDto<DatabaseApiModel>))]
        [HttpGet]
        public object Get([FromQuery] int id, [FromQuery] int type)
        {
            if (id > 0)
            {
                switch (type)
                {
                    case 0:
                        return new EnvironmentComponentsDto<DatabaseApiModel>
                        { Result = databasesPersistentSource.GetDatabasesForEnvId(id).ToList() };
                    case 1:
                        return new EnvironmentComponentsDto<ServerApiModel>
                        { Result = serversPersistentSource.GetServersForEnvId(id).ToList() };
                }
            }

            return new object();
        }

        /// <summary>
        /// Returns all Environments which could became children of the Environment
        /// </summary>
        /// <param name="id">environment ID</param>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(ICollection<EnvironmentApiModel>))]
        [HttpGet("GetPossibleEnvironmentChildren")]
        public object GetPossibleEnvironmentChildren([FromQuery] int id)
        {
            if (id > 0)
            {
                return environmentsPersistentSource.GetPossibleEnvironmentChildren(id, User);
            }

            return new List<EnvironmentApiModel>();
        }

        /// <summary>
        ///     Add or remove environment components 
        /// </summary>
        /// <param name="envId">Environment ID</param>
        /// <param name="componentId">Component ID</param>
        /// <param name="action">Action can be "attach" or "detach"</param>
        /// <param name="component">Component type: server, database</param>
        /// <returns>Returns EnvironmentAPIModel if action succeeded or empty model if error occurred.</returns>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(ApiBoolResult))]
        [HttpPut]
        public ApiBoolResult Put([FromQuery] int envId, [FromQuery] int componentId, [FromQuery] string action,
            [FromQuery] string component)
        {
            var environment = environmentsPersistentSource.GetEnvironment(envId, User);
            if (environment == null || !securityService.IsEnvironmentOwnerOrAdmin(User, environment.EnvironmentName))
                return new ApiBoolResult
                { Result = false, Message = "Only an Environment Owner or Admin can attach or detach servers and databases!" };

            try
            {
                var env = apiServices.ChangeEnvComponent<EnvironmentApiModel>(envId, componentId, action, component, User);
                if (env.EnvironmentId > 0)
                {
                    WriteComponentAudit(envId, componentId, action, component, environment.EnvironmentName);
                    return new ApiBoolResult { Result = true };
                }

                return new ApiBoolResult { Result = false };
            }
            catch (Exception ex)
            {
                switch (ex)
                {
                    case ArgumentOutOfRangeException:
                    case ArgumentException:
                        return new ApiBoolResult
                        { Result = false, Message = ex.Message };
                    default:
                        return new ApiBoolResult { Result = false };
                }
            }
        }

        /// <summary>
        /// Set or unset the parent for an environment.
        /// </summary>
        /// <param name="parentEnvId">Parent Environment ID or null to detach.</param>
        /// <param name="childEnvId">Child Environment ID.</param>
        /// <returns>Returns ApiBoolResult indicating success or failure.</returns>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(ApiBoolResult))]
        [HttpPut("SetParentForEnvironment")]
        public ApiBoolResult SetParentForEnvironment([FromQuery] int? parentEnvId, [FromQuery] int childEnvId)
        {
            var childEnvironment = environmentsPersistentSource.GetEnvironment(childEnvId, User);

            if (childEnvironment == null)
                return new ApiBoolResult { Result = false, Message = "Environment not found." };

            if (!securityService.IsEnvironmentOwnerOrAdmin(User, childEnvironment.EnvironmentName))
            {
                return new ApiBoolResult
                { Result = false, Message = $"Only an Owner of '{childEnvironment.EnvironmentName}' or an Admin can change its parent environment!" };
            }

            if (childEnvironment.EnvironmentIsProd && !_rolePrivilegesChecker.IsAdmin(User))
            {
                return new ApiBoolResult
                { Result = false, Message = "Only Admins can attach or detach Production environments in a hierarchy!" };
            }

            if (childEnvironment.ParentId.HasValue && childEnvironment.ParentId != parentEnvId)
            {
                var existingParent = environmentsPersistentSource.GetEnvironment(childEnvironment.ParentId.Value, User);
                if (existingParent != null)
                {
                    if (!securityService.IsEnvironmentOwnerOrAdmin(User, existingParent.EnvironmentName))
                    {
                        return new ApiBoolResult
                        { Result = false, Message = $"Only an Owner of parent environment '{existingParent.EnvironmentName}' or an Admin can detach a child environment from it!" };
                    }

                    if (existingParent.EnvironmentIsProd && !_rolePrivilegesChecker.IsAdmin(User))
                    {
                        return new ApiBoolResult
                        { Result = false, Message = "Only Admins can attach or detach Production environments in a hierarchy!" };
                    }
                }
            }

            if (parentEnvId.HasValue)
            {
                var parentEnvironment = environmentsPersistentSource.GetEnvironment(parentEnvId.Value, User);
                if (parentEnvironment == null || parentEnvironment.IsEphemeral)
                {
                    return new ApiBoolResult { Result = false, Message = "Parent environment not found or cannot be an ephemeral environment." };
                }

                if (childEnvironment.IsEphemeral && parentEnvironment.EnvironmentIsProd)
                {
                    return new ApiBoolResult { Result = false, Message = "Ephemeral environments cannot use a Production environment as their parent." };
                }

                if (!securityService.IsEnvironmentOwnerOrAdmin(User, parentEnvironment.EnvironmentName))
                {
                    return new ApiBoolResult
                    { Result = false, Message = $"Only an Owner of parent environment '{parentEnvironment.EnvironmentName}' or an Admin can attach a child environment to it!" };
                }

                if (parentEnvironment.EnvironmentIsProd && !_rolePrivilegesChecker.IsAdmin(User))
                {
                    return new ApiBoolResult
                    { Result = false, Message = "Only Admins can attach or detach Production environments in a hierarchy!" };
                }

                if ((parentEnvironment.EnvironmentIsProd || parentEnvironment.EnvironmentSecure) &&
                    !securityService.CanReadSecrets(User, parentEnvironment.EnvironmentName))
                {
                    return new ApiBoolResult
                    { Result = false, Message = $"Attaching a child environment to parent '{parentEnvironment.EnvironmentName}' requires Read Secrets permission on the parent environment!" };
                }
            }

            try
            {
                environmentsPersistentSource.SetParentForEnvironment(parentEnvId, childEnvId, User);

                return new ApiBoolResult { Result = true };
            }
            catch (Exception ex)
            {
                return new ApiBoolResult { Result = false, Message = ex.Message };
            }
        }

        private void WriteComponentAudit(int envId, int componentId, string action, string component, string environmentName)
        {
            var username = _claimsPrincipalReader.GetUserFullDomainName(User);
            var actionType = string.Equals(action, "attach", StringComparison.OrdinalIgnoreCase)
                ? ActionType.Attach
                : ActionType.Detach;

            var payload = JsonSerializer.Serialize(
                new { EnvironmentId = envId, EnvironmentName = environmentName, ComponentId = componentId },
                new JsonSerializerOptions { WriteIndented = true });

            var fromValue = actionType == ActionType.Detach ? payload : null;
            var toValue = actionType == ActionType.Attach ? payload : null;

            switch (component.ToLowerInvariant())
            {
                case "server":
                    _serversAuditPersistentSource.InsertServerAudit(username, actionType, componentId, fromValue, toValue);
                    break;
                case "database":
                    _databasesAuditPersistentSource.InsertDatabaseAudit(username, actionType, componentId, fromValue, toValue);
                    break;
            }
        }
    }
}