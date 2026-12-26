using Dorc.ApiModel;
using Dorc.PersistentData.Model;

namespace Dorc.PersistentData.Sources.Interfaces;

public interface IConfigValuesPersistentSource
{
    string GetConfigValue(string key, string defaultValue = null);

    /// <summary>
    /// Returns the value of a config key whose stored key matches <paramref name="key"/>
    /// ordinally (ignoring case, rejecting SQL trailing-space padding matches), or null when
    /// no exact key exists. Throws <see cref="InvalidOperationException"/> if duplicate rows
    /// match the key.
    /// </summary>
    string? GetExactKeyConfigValue(string key);

    /// <summary>
    /// Returns the value of a non-secure config key, or null when the key does not exist
    /// or is marked Secure. Use this for any caller that exposes config values outside the
    /// server (e.g. HTTP endpoints) so that secret values are never disclosed.
    /// </summary>
    string? GetNonSecureConfigValue(string key);

    /// <summary>
    /// Returns the decrypted value of a config key that must be marked Secure, or null when
    /// the key does not exist. Throws <see cref="InvalidOperationException"/> if duplicate rows
    /// match the key or if the matching row is not marked Secure.
    /// </summary>
    string? GetSecureConfigValue(string key);

    IEnumerable<ConfigValueApiModel> GetAllConfigValues(bool decryptSecure);
    bool RemoveConfigValue(int configValueId);
    ConfigValueApiModel UpdateConfigValue(ConfigValueApiModel newValue);
    ConfigValueApiModel UpdateConfigValueScriptVisibility(int configValueId, bool visibleToScripts);
    ConfigValueApiModel? Add(ConfigValueApiModel model);
}