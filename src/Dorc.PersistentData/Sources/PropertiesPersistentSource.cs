using Dorc.ApiModel;
using Dorc.PersistentData.Contexts;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Dorc.PersistentData.Sources
{
    public class PropertiesPersistentSource : IPropertiesPersistentSource
    {
        private readonly ILogger _log;
        private readonly IDeploymentContextFactory _contextFactory;

        public PropertiesPersistentSource(IDeploymentContextFactory contextFactory, ILogger<PropertiesPersistentSource> logger)
        {
            _contextFactory = contextFactory;
            _log = logger;
        }

        public PropertyApiModel CreateProperty(string propertyName, bool secure, string updatedBy)
        {
            using (var context = _contextFactory.GetContext())
            {
                if (!context.Properties.Any(x => x.Name == propertyName))
                {
                    var property = new Property { Name = propertyName, Secure = secure };

                    _log.LogInformation("Adding Property " + propertyName);
                    context.Properties.Add(property);

                    _log.LogInformation("Saving into the Database");
                    context.SaveChanges();

                    var prop = context.Properties.First(p => p.Name.Equals(propertyName));

                    context.AuditProperties.Add(new AuditProperty
                    {
                        FromValue = "",
                        PropertyId = prop.Id,
                        PropertyName =
                            prop.Name,
                        ToValue = prop.Name,
                        Type = "Insert",
                        UpdatedDate = DateTime.Now,
                        UpdatedBy = updatedBy
                    });
                    context.SaveChanges();

                    return MapToPropertyApiModel(prop);
                }

                _log.LogWarning("Property " + propertyName + " Already Exists");
                return MapToPropertyApiModel(context.Properties.First(p => p.Name.Equals(propertyName)));
            }
        }

        public IEnumerable<PropertyApiModel> GetAllProperties()
        {
            using (var context = _contextFactory.GetContext())
            {
                return context.Properties
                    .Select(MapToPropertyApiModel).ToList();
            }
        }

        public IQueryable<PropertyApiModel> GetAllPropertiesAsQueryable()
        {
            using (var context = _contextFactory.GetContext())
            {
                return context.Properties.Select(MapToPropertyApiModel).AsQueryable();
            }
        }


        public bool DeleteProperty(string propertyName, string updatedBy)
        {
            using (var context = _contextFactory.GetContext())
            {
                var property = context.Properties.FirstOrDefault(p => p.Name.Equals(propertyName));
                if (property == null)
                    return false;
                context.Properties.Remove(property);
                context.AuditProperties.Add(new AuditProperty
                {
                    FromValue = "",
                    PropertyId = property.Id,
                    PropertyName =
                        property.Name,
                    ToValue = string.Empty,
                    Type = "Delete",
                    UpdatedDate = DateTime.Now,
                    UpdatedBy = updatedBy
                });
                context.SaveChanges();
                return true;
            }
        }

        public PropertyApiModel CreateProperty(PropertyApiModel property, string updatedBy)
        {
            using (var context = _contextFactory.GetContext())
            {
                var foundProperty = context.Properties.FirstOrDefault(p => p.Name.Equals(property.Name));
                if (foundProperty != null)
                    return MapToPropertyApiModel(foundProperty);

                context.Properties.Add(MapToProperty(property));
                try
                {
                    context.SaveChanges();
                }
                catch (DbUpdateException ex) when (IsUniqueKeyViolation(ex))
                {
                    var racedProperty = context.Properties.AsNoTracking().FirstOrDefault(p => p.Name.Equals(property.Name));
                    if (racedProperty != null)
                        return MapToPropertyApiModel(racedProperty);
                    throw;
                }

                var prop = context.Properties.FirstOrDefault(p => p.Name.Equals(property.Name));

                if (prop == null)
                    return null;

                context.AuditProperties.Add(new AuditProperty
                {
                    FromValue = "",
                    PropertyId = prop.Id,
                    PropertyName =
                        prop.Name,
                    ToValue = prop.Name,
                    Type = "Insert",
                    UpdatedDate = DateTime.Now,
                    UpdatedBy = updatedBy
                });
                context.SaveChanges();

                return MapToPropertyApiModel(prop);

            }
        }

        public bool UpdateProperty(PropertyApiModel prop)
        {
            return UpdateProperty(prop.Name, prop);
        }

        public bool UpdateProperty(string currentPropertyName, PropertyApiModel prop)
        {
            using (var context = _contextFactory.GetContext())
            {
                var lookupName = string.IsNullOrWhiteSpace(currentPropertyName) ? prop.Name : currentPropertyName;
                var property = (prop.Id > 0
                        ? context.Properties.FirstOrDefault(p => p.Id == prop.Id)
                        : null)
                    ?? context.Properties.FirstOrDefault(p => p.Name.Equals(lookupName));
                if (property == null)
                    return false;

                if (property.IsArray != prop.IsArray && context.PropertyValues.Any(pv => pv.Property != null && pv.Property.Id == property.Id))
                {
                    throw new InvalidOperationException($"Cannot change IsArray flag on property '{property.Name}' while property values exist.");
                }

                MapToProperty(prop, property);
                context.SaveChanges();
                return true;

            }
        }

        public PropertyApiModel GetProperty(string propertyName)
        {
            using (var context = _contextFactory.GetContext())
            {
                return MapToPropertyApiModel(context.Properties.FirstOrDefault(p => p.Name.Equals(propertyName)));
            }
        }

        public PropertyApiModel GetProperty(int propertyId)
        {
            using (var context = _contextFactory.GetContext())
            {
                return MapToPropertyApiModel(context.Properties.FirstOrDefault(p => p.Id == propertyId));
            }
        }

        public IEnumerable<PropertyApiModel> GetPropertiesContaining(string containingText)
        {
            using (var context = _contextFactory.GetContext())
            {
                return context.Properties.Where(p => TestForPropertyNameContaining(p, containingText)
                ).ToList().Select(MapToPropertyApiModel).ToList();
            }
        }

        private bool TestForPropertyNameContaining(Property p, string containingText)
        {
            return string.IsNullOrEmpty(containingText) || p.Name.Equals(containingText);
        }

        public bool IsPropertySecure(string propertyName)
        {
            using (var context = _contextFactory.GetContext())
            {
                try
                {
                    var property = context.Properties.FirstOrDefault(p =>
                        EF.Functions.Collate(p.Name, DeploymentContext.CaseInsensitiveCollation)
                            == EF.Functions.Collate(propertyName, DeploymentContext.CaseInsensitiveCollation));
                    return property != null && property.Secure;
                }
                catch
                {
                    return false;
                }
            }
        }

        public string GetConfigurationFilePath(EnvironmentApiModel environment)
        {
            using (var context = _contextFactory.GetContext())
            {
                var env = context.Environments
                    .Include(d => d.Databases).ThenInclude(db => db.TagLinks)
                    .FirstOrDefault(e => e.Id == environment.EnvironmentId);
                if (env != null)
                {
                    // Matched with the shared tag comparer rather than '==': this runs
                    // over the materialised graph, so '==' would be Ordinal here while
                    // every server-side lookup is case-insensitive. Three different
                    // answers to "does this database carry the Endur tag?" is one too
                    // many for something that picks a config file.
                    var matchingDatabases = env.Databases
                        .Where(d => d.TagLinks.Any(t => TagString.Comparer.Equals(t.Tag, "Endur")))
                        .ToList();
                    if (matchingDatabases.Count == 0) return null;
                    if (matchingDatabases.Count > 1)
                    {
                        var conflicting = string.Join(", ", matchingDatabases.Select(FormatDatabaseIdentifier));
                        throw new InvalidOperationException(
                            $"Environment '{environment.EnvironmentName}' has multiple databases tagged 'Endur' ({conflicting}), so 'EndurConfigurationFile' cannot be resolved. Ensure at most one database on the environment carries the 'Endur' tag.");
                    }

                    var database = matchingDatabases[0];

                    var shortName = GetEnvironmentShortNameFromDatabaseName(database.Name);
                    var cfgFilename = $"ENDUR_{shortName}.cfg";

                    return Path.Combine(environment.Details.FileShare, "Resources", cfgFilename);
                }
            }

            return string.Empty;
        }

        private static bool IsUniqueKeyViolation(DbUpdateException ex)
        {
            for (Exception? current = ex.InnerException; current != null; current = current.InnerException)
            {
                if (current is SqlException sqlEx && (sqlEx.Number == 2601 || sqlEx.Number == 2627))
                {
                    return true;
                }
            }

            return false;
        }

        private static string FormatDatabaseIdentifier(Database database)
        {
            return string.IsNullOrWhiteSpace(database.ServerName)
                ? $"'{database.Name}'"
                : $"'{database.Name}' on '{database.ServerName}'";
        }

        private static string GetEnvironmentShortNameFromDatabaseName(string databaseName)
        {
            return databaseName.Replace("_DB", "");
        }

        PropertyApiModel MapToPropertyApiModel(Property prop)
        {
            if (prop == null) return null;

            return new PropertyApiModel
            {
                Id = prop.Id,
                Name = prop.Name,
                Secure = prop.Secure,
                IsArray = prop.IsArray
            };
        }

        Property MapToProperty(PropertyApiModel prop)
        {
            return new Property
            {
                Id = prop.Id,
                Name = prop.Name,
                Secure = prop.Secure,
                IsArray = prop.IsArray
            };
        }

        Property MapToProperty(PropertyApiModel prop, Property p)
        {
            if (prop.Id > 0)
            {
                p.Id = prop.Id;
            }
            if (!string.IsNullOrWhiteSpace(prop.Name))
            {
                p.Name = prop.Name;
            }
            p.Secure = prop.Secure;
            p.IsArray = prop.IsArray;
            return p;
        }
    }
}
