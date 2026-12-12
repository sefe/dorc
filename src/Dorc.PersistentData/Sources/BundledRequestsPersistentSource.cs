using Dorc.ApiModel;
using Dorc.PersistentData.Contexts;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;

namespace Dorc.PersistentData.Sources
{

    public class BundledRequestsPersistentSource : IBundledRequestsPersistentSource
    {
        private readonly IDeploymentContextFactory contextFactory;
        private readonly ILogger logger;

        public BundledRequestsPersistentSource(
            IDeploymentContextFactory contextFactory,
            ILogger<BundledRequestsPersistentSource> logger)
        {
            this.contextFactory = contextFactory;
            this.logger = logger;
        }

        public IEnumerable<BundledRequestsApiModel> GetRequestsForBundle(string bundleName)
        {
            using var context = contextFactory.GetContext();
            return context.BundledRequests.Where(br =>
                EF.Functions.Collate(bundleName, DeploymentContext.CaseInsensitiveCollation) ==
                EF.Functions.Collate(br.BundleName, DeploymentContext.CaseInsensitiveCollation)
                ).Select(
                requests => MapToBundledRequestApiModel(requests)).ToList();
        }

        public IEnumerable<BundledRequestsApiModel> GetBundles(string projectName)
        {
            using var context = contextFactory.GetContext();

            var project = context.Projects.FirstOrDefault(p =>
                EF.Functions.Collate(projectName, DeploymentContext.CaseInsensitiveCollation) ==
                EF.Functions.Collate(p.Name, DeploymentContext.CaseInsensitiveCollation));

            if (project != null)
                return context.BundledRequests.Where(br => br.ProjectId == project.Id).AsNoTracking().Select(requests =>
                    MapToBundledRequestApiModel(requests)).ToList();

            logger.LogWarning("Project with name {ProjectName} not found", SanitizeForLog(projectName));
            return new List<BundledRequestsApiModel>();
        }

        public BundledRequestsApiModel? GetBundleById(int id)
        {
            using var context = contextFactory.GetContext();
            var bundledRequest = context.BundledRequests.AsNoTracking().FirstOrDefault(br => br.Id == id);

            if (bundledRequest != null)
                return MapToBundledRequestApiModel(bundledRequest);

            logger.LogWarning("Bundled request with ID {Id} not found.", id);
            return null;
        }

        public void AddRequestToBundle(BundledRequestsApiModel model)
        {
            using var context = contextFactory.GetContext();

            bool exists = context.BundledRequests.Any(br =>
                br.ProjectId == (int?)model.ProjectId &&
                EF.Functions.Collate(br.BundleName, DeploymentContext.CaseInsensitiveCollation) ==
                EF.Functions.Collate(model.BundleName, DeploymentContext.CaseInsensitiveCollation) &&
                EF.Functions.Collate(br.RequestName, DeploymentContext.CaseInsensitiveCollation) ==
                EF.Functions.Collate(model.RequestName, DeploymentContext.CaseInsensitiveCollation));

            if (exists)
            {
                logger.LogWarning(
                    "A bundled request with ProjectId {ProjectId}, BundleName '{BundleName}', and RequestName '{RequestName}' already exists.",
                    model.ProjectId,
                    SanitizeForLog(model.BundleName),
                    SanitizeForLog(model.RequestName));
                return; // Do not add the duplicate entry
            }

            var bundledRequest = new BundledRequests
            {
                BundleName = model.BundleName,
                ProjectId = (int?)model.ProjectId,
                Type = model.Type,
                RequestName = model.RequestName,
                Sequence = model.Sequence,
                Request = model.Request
            };
            context.BundledRequests.Add(bundledRequest);
            context.SaveChanges();
        }

        public void UpdateRequestInBundle(BundledRequestsApiModel model)
        {
            using var context = contextFactory.GetContext();
            var existingBundle = context.BundledRequests.FirstOrDefault(br =>br.Id == model.Id);

            if (existingBundle != null)
            {
                existingBundle.ProjectId = (int?)model.ProjectId;
                existingBundle.BundleName = model.BundleName;
                existingBundle.Type = model.Type;
                existingBundle.RequestName = model.RequestName;
                existingBundle.Sequence = model.Sequence;
                existingBundle.Request = model.Request;
                context.SaveChanges();
            }
            else
            {
                logger.LogWarning("Bundle with name {BundleName} not found for update", SanitizeForLog(model.BundleName));
            }
        }

        public void DeleteRequestFromBundle(int id)
        {
            using var context = contextFactory.GetContext();

            // Find the bundled request by its ID
            var bundledRequest = context.BundledRequests.FirstOrDefault(br => br.Id == id);

            if (bundledRequest != null)
            {
                // Remove the bundled request from the database
                context.BundledRequests.Remove(bundledRequest);
                context.SaveChanges();
            }
            else
            {
                // Log a warning if the bundled request was not found
                logger.LogWarning("Bundled request with ID {Id} not found for deletion.", id);
            }
        }

        private static string? SanitizeForLog(string? value)
        {
            if (value is null) return null;
            const int maxLength = 512;
            var length = value.Length > maxLength ? maxLength : value.Length;
            if (length > 0 && length < value.Length && char.IsHighSurrogate(value[length - 1]))
            {
                length--;
            }

            Span<char> buffer = length <= 256 ? stackalloc char[length] : new char[length];
            for (var i = 0; i < length; i++)
            {
                var c = value[i];
                buffer[i] = char.IsControl(c) || c == '\u2028' || c == '\u2029'
                    || System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format
                    ? '_'
                    : c;
            }

            return new string(buffer).Replace("\r", "_").Replace("\n", "_");
        }


        static BundledRequestsApiModel MapToBundledRequestApiModel(BundledRequests bundledRequests)
        {
            return new BundledRequestsApiModel
            {
                Id = bundledRequests.Id,
                BundleName = bundledRequests.BundleName,
                ProjectId = bundledRequests.ProjectId,
                Type = bundledRequests.Type,
                RequestName = bundledRequests.RequestName,
                Sequence = bundledRequests.Sequence,
                Request = bundledRequests.Request
            };
        }
    }
}
