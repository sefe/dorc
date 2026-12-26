using Dorc.Core.VariableResolution;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;

namespace Dorc.Api.Properties
{
    /// <summary>
    /// Invalidates the server-side variable preview snapshot cache after successful mutations
    /// on environment, hierarchy, access-control, config, or resource/tag controllers.
    /// </summary>
    public sealed class PreviewSnapshotInvalidationFilter : IActionFilter
    {
        private static readonly HashSet<string> MutationMethods = new(StringComparer.OrdinalIgnoreCase)
        {
            HttpMethods.Post,
            HttpMethods.Put,
            HttpMethods.Patch,
            HttpMethods.Delete
        };

        private static readonly HashSet<string> PreviewAffectingControllers = new(StringComparer.OrdinalIgnoreCase)
        {
            "RefDataEnvironments",
            "RefDataEnvironmentsDetails",
            "RefDataEnvironmentsUsers",
            "AccessControl",
            "RefDataConfig",
            "RefDataDatabases",
            "RefDataServers",
            "RefDataContainers",
            "RefDataCloudResources",
            "RefDataApiRegistrations",
            "ServerDaemons",
            "RefDataDaemons",
            "RefDataUserPermissions",
            "RefDataPermission"
        };

        private readonly IPreviewSnapshotCache _previewSnapshotCache;

        public PreviewSnapshotInvalidationFilter(IPreviewSnapshotCache previewSnapshotCache)
        {
            _previewSnapshotCache = previewSnapshotCache;
        }

        public void OnActionExecuting(ActionExecutingContext context)
        {
        }

        public void OnActionExecuted(ActionExecutedContext context)
        {
            if (context.Exception != null && !context.ExceptionHandled)
            {
                return;
            }

            if (!MutationMethods.Contains(context.HttpContext.Request.Method))
            {
                return;
            }

            if (context.ActionDescriptor is not ControllerActionDescriptor descriptor)
            {
                return;
            }

            if (!PreviewAffectingControllers.Contains(descriptor.ControllerName) ||
                IsPagingReadAction(descriptor, context.HttpContext.Request.Path.Value))
            {
                return;
            }

            if (IsSuccessResult(context.Result))
            {
                _previewSnapshotCache.InvalidateAll();
            }
        }

        private static bool IsPagingReadAction(ControllerActionDescriptor descriptor, string? requestPath)
        {
            return descriptor.ActionName.Contains("ByPage", StringComparison.OrdinalIgnoreCase) ||
                   (descriptor.AttributeRouteInfo?.Template?.Contains("ByPage", StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (requestPath?.Contains("/ByPage", StringComparison.OrdinalIgnoreCase) ?? false);
        }

        private static bool IsSuccessResult(IActionResult? result)
        {
            return result switch
            {
                IStatusCodeActionResult statusCodeResult when statusCodeResult.StatusCode.HasValue =>
                    statusCodeResult.StatusCode.Value is >= 200 and < 300,
                ObjectResult objectResult =>
                    !objectResult.StatusCode.HasValue || objectResult.StatusCode.Value is >= 200 and < 300,
                EmptyResult => true,
                _ => false
            };
        }
    }
}
