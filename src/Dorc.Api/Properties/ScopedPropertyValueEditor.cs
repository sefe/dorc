using Dorc.Api.Services;
using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using Dorc.Core.VariableResolution;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.VisualStudio.Services.Common;
using System.Security.Claims;

namespace Dorc.Api.Properties
{
    public class ScopedPropertyValueEditor : IScopedPropertyValueEditor
    {
        private readonly ISecurityPrivilegesChecker _securityPrivilegesChecker;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IPropertiesPersistentSource _propertiesPersistentSource;
        private readonly IPropertyEncryptor _propertyEncryptor;
        private readonly IPropertyValuesPersistentSource _propertyValuesPersistentSource;
        private readonly IPropertyValuesAuditPersistentSource _propertyValuesAuditPersistentSource;
        private readonly IRolePrivilegesChecker _rolePrivilegesChecker;
        private readonly ILogger _log; 
        private readonly IClaimsPrincipalReader _claimsPrincipalReader;
        private readonly IPreviewSnapshotCache? _previewSnapshotCache;

        public ScopedPropertyValueEditor(ISecurityPrivilegesChecker securityPrivilegesChecker, IPropertyEncryptor propertyEncryptor,
            IPropertiesPersistentSource propertiesPersistentSource,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IPropertyValuesPersistentSource propertyValuesPersistentSource,
            IPropertyValuesAuditPersistentSource propertyValuesAuditPersistentSource,
            IRolePrivilegesChecker rolePrivilegesChecker,
            ILogger<ScopedPropertyValueEditor> log,
            IClaimsPrincipalReader claimsPrincipalReader,
            IPreviewSnapshotCache? previewSnapshotCache = null
            )
        {
            _rolePrivilegesChecker = rolePrivilegesChecker;
            _propertyValuesAuditPersistentSource = propertyValuesAuditPersistentSource;
            _propertyValuesPersistentSource = propertyValuesPersistentSource;
            _environmentsPersistentSource = environmentsPersistentSource;
            _propertiesPersistentSource = propertiesPersistentSource;
            _propertyEncryptor = propertyEncryptor;
            _securityPrivilegesChecker = securityPrivilegesChecker;
            _log = log;
            _claimsPrincipalReader = claimsPrincipalReader;
            _previewSnapshotCache = previewSnapshotCache;
        }

        public IEnumerable<PropertyValueDto> GetPropertyValues(string propertyName, string environmentName,
            ClaimsPrincipal user)
        {
            string username = _claimsPrincipalReader.GetUserLogin(user);
            var userSids = _claimsPrincipalReader.GetSidsForUser(user);

            var allSids = string.Join(";", userSids);

            var result = new List<PropertyValueDto>();

            var propValues = _propertyValuesPersistentSource.GetPropertyValuesForUser(environmentName, propertyName, username, allSids).ToList();
            result.AddRange(propValues);
            var canReadSecrets = _securityPrivilegesChecker.CanReadSecrets(user, environmentName);

            if (!canReadSecrets && !String.IsNullOrEmpty(environmentName))
            {
                if (!String.IsNullOrEmpty(propertyName) && result.Any() && result.All(propertyValueDto => propertyValueDto.Property.Secure))
                    throw new NonEnoughRightsException($"User {username} doesn't have \"ReadSecrets\" permission to read secured properties");
            }

            var canReadTargetSecrets = string.IsNullOrEmpty(environmentName) || canReadSecrets;
            foreach (var propertyValueDto in result.Where(propertyValueDto => propertyValueDto.Property.Secure))
            {
                var canReadSourceSecrets = string.IsNullOrEmpty(propertyValueDto.PropertyValueFilter) ||
                                           string.Equals(propertyValueDto.PropertyValueFilter, environmentName, StringComparison.OrdinalIgnoreCase)
                    ? canReadSecrets
                    : _securityPrivilegesChecker.CanReadSecrets(user, propertyValueDto.PropertyValueFilter);

                if (canReadTargetSecrets && canReadSourceSecrets)
                {
                    propertyValueDto.Value = propertyValueDto.Property.IsArray
                        ? Dorc.PersistentData.Sources.PropertyValuesPersistentSource.DecryptArrayValue(propertyValueDto.Value, _propertyEncryptor)
                        : _propertyEncryptor.DecryptValue(propertyValueDto.Value);
                }
                else
                {
                    propertyValueDto.Value = String.Empty;
                }
            }

            if (_rolePrivilegesChecker.IsAdmin(user))
            {
                result.ForEach(value => value.UserEditable = true);
            }
            else if (_rolePrivilegesChecker.IsPowerUser(user))
            {
                result.Where(value => string.IsNullOrEmpty(value.PropertyValueFilter))
                    .ForEach(value => value.UserEditable = true);
            }

            return result;
        }

        public IEnumerable<Response> DeletePropertyValues(
            IEnumerable<PropertyValueDto> propertyValuesToDelete, ClaimsPrincipal user)
        {
            var result = new List<Response>();
            foreach (var propertyValueDto in propertyValuesToDelete)
                try
                {
                    if (!_securityPrivilegesChecker.CanModifyPropertyValue(user, propertyValueDto.PropertyValueFilter))
                    {
                        result.Add(new Response
                        {
                            Item = propertyValueDto,
                            Status = "error: you don't have permissions to edit variable value(s) for this environment"
                        });
                        continue;
                    }

                    var propertyValuesByName = _propertyValuesPersistentSource
                        .GetPropertyValuesByName(propertyValueDto.Property.Name);
                    var filteredPropertyValues = string.IsNullOrEmpty(propertyValueDto.PropertyValueFilter)
                        ? propertyValuesByName.FirstOrDefault(pv => pv.PropertyValueFilter == null)
                        : propertyValuesByName.FirstOrDefault(pv =>
                            pv.PropertyValueFilter != null &&
                            pv.PropertyValueFilter.Equals(propertyValueDto.PropertyValueFilter,
                                StringComparison.CurrentCultureIgnoreCase));

                    if (filteredPropertyValues == null || filteredPropertyValues.Id == 0)
                    {
                        result.Add(new Response
                        {
                            Item = propertyValueDto,
                            Status = "error: variable value does not exist"
                        });
                        continue;
                    }

                    if (propertyValueDto.PropertyValueFilter != null)
                    {
                        if (!_propertyValuesPersistentSource.RemoveByFilterId(filteredPropertyValues.PropertyValueFilterId) &&
                            !_propertyValuesPersistentSource.Remove(
                                filteredPropertyValues.Id))
                        {
                            result.Add(new Response
                            {
                                Item = propertyValueDto,
                                Status = "error: deletion from the database failed"
                            });
                            continue;
                        }
                    }
                    else
                    {
                        if (!_propertyValuesPersistentSource.Remove(filteredPropertyValues.Id))
                        {
                            result.Add(new Response
                            {
                                Item = propertyValueDto,
                                Status = "error: deletion from the database failed"
                            });
                            continue;
                        }
                    }

                    var propertyApiModel = _propertiesPersistentSource.GetProperty(filteredPropertyValues.Property.Name);
                    string username = _claimsPrincipalReader.GetUserFullDomainName(user);
                    _propertyValuesAuditPersistentSource.AddRecord(propertyApiModel.Id,
                        filteredPropertyValues.Id, filteredPropertyValues.Property.Name,
                        filteredPropertyValues.PropertyValueFilter, filteredPropertyValues.Value, string.Empty,
                        username, "Delete");

                    _previewSnapshotCache?.InvalidateEnvironment(filteredPropertyValues.PropertyValueFilter);

                    result.Add(new Response { Item = propertyValueDto, Status = "success" });
                }
                catch (Exception e)
                {
                    _log.LogError(e, $"{System.Reflection.MethodBase.GetCurrentMethod().Name} with argument: {propertyValueDto.Property.Name} failed: {e.Message}");
                    result.Add(new Response { Item = propertyValueDto, Status = e.Message });
                }

            return result;
        }

        public IEnumerable<Response> PostPropertyValues(
            IEnumerable<PropertyValueDto> propertyValuesToCreate, ClaimsPrincipal user)
        {
            var result = new List<Response>();

            foreach (var propertyValueDto in propertyValuesToCreate)
                try
                {
                    if (!string.IsNullOrWhiteSpace(propertyValueDto.PropertyValueFilter) &&
                        _environmentsPersistentSource.GetEnvironment(propertyValueDto.PropertyValueFilter, user) == null)
                    {
                        result.Add(new Response
                        {
                            Item = propertyValueDto,
                            Status = $"error: environment '{propertyValueDto.PropertyValueFilter}' does not exist"
                        });
                        continue;
                    }

                    if (!_securityPrivilegesChecker.CanModifyPropertyValue(user, propertyValueDto.PropertyValueFilter))
                    {
                        result.Add(new Response
                        {
                            Item = propertyValueDto,
                            Status = $"error: you don't have permissions to edit variable value(s) for environment '{propertyValueDto.PropertyValueFilter}'"
                        });
                        continue;
                    }

                    PropertyValueDto oldVariableValue;
                    if (!string.IsNullOrEmpty(propertyValueDto.PropertyValueFilter))
                        //checking if environment value
                        oldVariableValue = _propertyValuesPersistentSource
                            .GetPropertyValuesByName(propertyValueDto.Property.Name)
                            .FirstOrDefault(pv => pv.PropertyValueFilter != null &&
                                                  pv.PropertyValueFilter.Equals(propertyValueDto.PropertyValueFilter,
                                                      StringComparison.CurrentCultureIgnoreCase));
                    else
                        //checking if default value
                        oldVariableValue = _propertyValuesPersistentSource
                            .GetPropertyValuesByName(propertyValueDto.Property.Name)
                            .FirstOrDefault(pv => pv.PropertyValueFilterId == null);

                    if (oldVariableValue != null)
                    {
                        result.Add(new Response
                        {
                            Item = propertyValueDto,
                            Status = "error: variable value for this environment already exists"
                        });
                        continue;
                    }

                    var newVariableValue = _propertyValuesPersistentSource.AddPropertyValue(propertyValueDto);

                    var propertyApiModel = _propertiesPersistentSource.GetProperty(newVariableValue.Property.Name);
                    string username = _claimsPrincipalReader.GetUserFullDomainName(user);
                    _propertyValuesAuditPersistentSource.AddRecord(propertyApiModel.Id,
                        newVariableValue.Id, newVariableValue.Property.Name,
                        newVariableValue.PropertyValueFilter, string.Empty, newVariableValue.Value,
                        username, "Insert");

                    if (propertyApiModel.Secure && !_securityPrivilegesChecker.CanReadSecrets(user, propertyValueDto.PropertyValueFilter))
                    {
                        propertyValueDto.Value = string.Empty;
                    }

                    _previewSnapshotCache?.InvalidateEnvironment(propertyValueDto.PropertyValueFilter);

                    result.Add(new Response { Item = propertyValueDto, Status = "success" });
                }
                catch (Exception e)
                {
                    _log.LogError(e, $"{System.Reflection.MethodBase.GetCurrentMethod().Name} with argument: {propertyValueDto.Property.Name} failed: {e.Message}");
                    result.Add(new Response { Item = propertyValueDto, Status = e.Message });
                }

            return result;
        }

        public IEnumerable<Response> PutPropertyValues(
            IEnumerable<PropertyValueDto> propertyValuesToUpdate, ClaimsPrincipal user)
        {
            var result = new List<Response>();

            foreach (var propertyValueDto in propertyValuesToUpdate)
                try
                {
                    if (!_securityPrivilegesChecker.CanModifyPropertyValue(user, propertyValueDto.PropertyValueFilter))
                    {
                        result.Add(new Response
                        {
                            Item = propertyValueDto,
                            Status = $"error: you don't have permissions to edit variable value(s) for environment '{propertyValueDto.PropertyValueFilter}'"
                        });
                        continue;
                    }


                    PropertyValueDto dbPropertyValueModel;
                    if (propertyValueDto.PropertyValueFilter == null)
                        dbPropertyValueModel = _propertyValuesPersistentSource
                            .GetPropertyValuesByName(propertyValueDto.Property.Name)
                            .FirstOrDefault(pv => pv.PropertyValueFilterId == null);
                    else
                        dbPropertyValueModel = _propertyValuesPersistentSource
                            .GetPropertyValuesByName(propertyValueDto.Property.Name)
                            .FirstOrDefault(pv =>
                                pv.PropertyValueFilter != null &&
                                pv.PropertyValueFilter.Equals(propertyValueDto.PropertyValueFilter,
                                    StringComparison.CurrentCultureIgnoreCase));

                    if (dbPropertyValueModel == null)
                    {
                        result.Add(new Response
                        {
                            Item = propertyValueDto,
                            Status = "Error: variable value does not exist - please use Post to create it"
                        });
                        continue;
                    }

                    if (propertyValueDto.Property.Secure != dbPropertyValueModel.Property.Secure)
                    {
                        result.Add(new Response
                        {
                            Item = propertyValueDto,
                            Status = "Error: property metadata - secure values don't match, and cannot be edited via this API"
                        });
                        continue;
                    }

                    var rawIncomingValue = propertyValueDto.Value ?? (dbPropertyValueModel.Property.IsArray ? "[]" : string.Empty);
                    var incomingPlaintext = dbPropertyValueModel.Property.IsArray
                        ? Dorc.PersistentData.Sources.PropertyValuesPersistentSource.NormalizeArrayValue(rawIncomingValue)
                        : rawIncomingValue;

                    if (dbPropertyValueModel.Property.Secure &&
                        IsClearingSecureValue(dbPropertyValueModel.Property.IsArray, propertyValueDto.Value, incomingPlaintext) &&
                        !propertyValueDto.ClearSecureValue)
                    {
                        result.Add(new Response
                        {
                            Item = propertyValueDto,
                            Status = "Error: secure variable value cannot be cleared without explicit confirmation"
                        });
                        continue;
                    }

                    bool isValueChanged;
                    if (dbPropertyValueModel.Property.Secure)
                    {
                        var currentPlaintext = dbPropertyValueModel.Property.IsArray
                            ? Dorc.PersistentData.Sources.PropertyValuesPersistentSource.DecryptArrayValue(dbPropertyValueModel.Value, _propertyEncryptor)
                            : _propertyEncryptor.DecryptValue(dbPropertyValueModel.Value);
                        isValueChanged = currentPlaintext != incomingPlaintext;
                    }
                    else
                    {
                        isValueChanged = dbPropertyValueModel.Value != incomingPlaintext;
                    }

                    if (isValueChanged)
                    {
                        var propertyValueToUpdate = dbPropertyValueModel.Property.Secure
                            ? (dbPropertyValueModel.Property.IsArray
                                ? Dorc.PersistentData.Sources.PropertyValuesPersistentSource.EncryptArrayValue(incomingPlaintext, _propertyEncryptor)
                                : _propertyEncryptor.EncryptValue(incomingPlaintext))
                            : incomingPlaintext;

                        if (!dbPropertyValueModel.Property.Secure)
                        {
                            propertyValueDto.Value = propertyValueToUpdate;
                        }

                        _propertyValuesPersistentSource.UpdatePropertyValue(dbPropertyValueModel.Id,
                            propertyValueToUpdate);

                        var propertyApiModel = _propertiesPersistentSource.GetProperty(dbPropertyValueModel.Property.Name);
                        string username = _claimsPrincipalReader.GetUserFullDomainName(user);
                        _propertyValuesAuditPersistentSource.AddRecord(propertyApiModel.Id,
                            dbPropertyValueModel.Id, dbPropertyValueModel.Property.Name,
                            dbPropertyValueModel.PropertyValueFilter, dbPropertyValueModel.Value, propertyValueToUpdate,
                            username, "Update");

                        _previewSnapshotCache?.InvalidateEnvironment(dbPropertyValueModel.PropertyValueFilter);
                    }

                    if (dbPropertyValueModel.Property.Secure && !_securityPrivilegesChecker.CanReadSecrets(user, propertyValueDto.PropertyValueFilter))
                    {
                        propertyValueDto.Value = string.Empty;
                    }

                    result.Add(new Response { Item = propertyValueDto, Status = "success" });
                }
                catch (Exception e)
                {
                    _log.LogError(e, $"{System.Reflection.MethodBase.GetCurrentMethod().Name} with argument: {propertyValueDto.Property.Name} failed: {e.Message}");
                    result.Add(new Response { Item = propertyValueDto, Status = e.Message });
                }

            return result;
        }

        internal static bool IsClearingSecureValue(
            bool isArray,
            string? rawSubmittedValue,
            string? normalizedPlaintext)
        {
            if (!isArray)
            {
                return string.IsNullOrEmpty(normalizedPlaintext);
            }

            if (string.IsNullOrWhiteSpace(rawSubmittedValue) ||
                string.IsNullOrEmpty(normalizedPlaintext) ||
                normalizedPlaintext == "[]")
            {
                return true;
            }

            try
            {
                var items = System.Text.Json.JsonSerializer.Deserialize<string[]>(normalizedPlaintext);
                return items == null || items.Length == 0 || items.All(string.IsNullOrEmpty);
            }
            catch (System.Text.Json.JsonException)
            {
                return false;
            }
        }
    }
}