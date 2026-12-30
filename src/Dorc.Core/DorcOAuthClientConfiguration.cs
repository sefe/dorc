using Microsoft.Extensions.Configuration;
using System;

namespace Dorc.Core.Configuration
{
    public class DorcOAuthClientConfiguration : IOAuthClientConfiguration
    {
        private IConfiguration _config;

        public DorcOAuthClientConfiguration(IConfiguration config)
        {
            _config = config;

            ValidateConfiguration(config);
        }

        private void ValidateConfiguration(IConfiguration config)
        {
            if (string.IsNullOrWhiteSpace(config["DorcApi:BaseUrl"]))
            {
                throw new InvalidOperationException("Dorc BaseUrl is not configured (DorcApi:BaseUrl).");
            }

            if (string.IsNullOrWhiteSpace(config["DorcApi:ClientId"]))
            {
                throw new InvalidOperationException("Dorc ClientId is not configured (DorcApi:ClientId).");
            }

            if (string.IsNullOrWhiteSpace(config["DorcApi:ClientSecret"]))
            {
                throw new InvalidOperationException("Dorc ClientSecret is not configured (DorcApi:ClientSecret).");
            }

            if (string.IsNullOrWhiteSpace(config["DorcApi:Scope"]))
            {
                throw new InvalidOperationException("Dorc API application scope is not configured (DorcApi:Scope).");
            }

            if (string.IsNullOrWhiteSpace(config["DorcApi:Authority"]))
            {
                throw new InvalidOperationException("Dorc OAuth authority is not configured (DorcApi:Authority).");
            }
        }

        public string BaseUrl 
        { 
            get
            {
                return _config["DorcApi:BaseUrl"];
            }
        }

        public string ClientId 
        {
            get
            {
                return _config["DorcApi:ClientId"];
            }
        }

        public string ClientSecret 
        {
            get
            {
                return _config["DorcApi:ClientSecret"];
            }
        }

        public string Scope 
        {
            get
            {
                return _config["DorcApi:Scope"]
                    ?? throw new InvalidOperationException("Dorc API application scope is not configured (DorcApi:Scope).");
            }

        }

        public string Authority => _config["DorcApi:Authority"]
            ?? throw new InvalidOperationException("Dorc OAuth authority is not configured (DorcApi:Authority).");
    }
}
