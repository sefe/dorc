BeforeAll {
    $modulePath = Join-Path $PSScriptRoot "DOrc.Cmdlet.psm1"
    Remove-Module DOrc.Cmdlet, ManageProperty, PropertiesHelper, DorcApiClient, Models, EndurUsers -ErrorAction SilentlyContinue
    Import-Module $modulePath -Force
}

Describe "Open-ApiConnection" {
    It "Throws when API endpoint cannot be reached" {
        { Open-ApiConnection "http://localhost:59999/invalid" } | Should -Throw "*Cannot establish connection with*"
    }

    It "Populates global ApiConnection when endpoint discovery returns HTTP 200" {
        Mock Invoke-WebRequest -ModuleName DorcApiClient {
            [PSCustomObject]@{
                StatusCode = 200
                Content    = '{"Property":"https://dorc.local/api/Properties","PropertyValues":"https://dorc.local/api/PropertyValues"}'
            }
        }

        Open-ApiConnection -ApiUrl "https://dorc.local/api/Root"
        $global:ApiConnection.Property | Should -Be "https://dorc.local/api/Properties"
        $global:ApiConnection.PropertyValues | Should -Be "https://dorc.local/api/PropertyValues"
        $global:ApiConnection.Root | Should -Be "https://dorc.local/api/Root"
    }

    It "Rejects HTTP ApiUrl when an OAuth access token is set" {
        InModuleScope DOrc.Cmdlet {
            [DorcApiClient]::SetAccessToken("test-jwt-token")
            try {
                { Open-ApiConnection -ApiUrl "http://dorc.local/api/Root" } |
                    Should -Throw "*ApiUrl must be a valid HTTPS URL when sending an OAuth access token*"
            }
            finally {
                [DorcApiClient]::ClearAccessToken()
            }
        }
    }
}

Describe "ManageProperty single-property lookup route" {
    It "Uses path segment /id=<escapedName> so PropertyExists distinguishes 404 from 200" {
        $global:CapturedUris = [System.Collections.Generic.List[string]]::new()
        Mock Invoke-WebRequest -ModuleName DorcApiClient {
            param($Method, $Uri)
            $global:CapturedUris.Add($Uri)
            if ($Method -eq "GET" -and $Uri -eq "https://dorc.local/api/Root") {
                return [PSCustomObject]@{
                    StatusCode = 200
                    Content    = '{"Property":"https://dorc.local/api/Properties","PropertyValues":"https://dorc.local/api/PropertyValues"}'
                }
            }
            if ($Uri -like "*Existing*Prop*") {
                return [PSCustomObject]@{
                    StatusCode = 200
                    Content    = '{"Id":1,"Name":"Existing Prop","Secure":false}'
                }
            }

            $resp = New-Object PSObject -Property @{
                StatusCode        = [pscustomobject]@{ value__ = 404 }
                StatusDescription = "Not Found"
            }
            $ex = New-Object System.Exception("404")
            $ex | Add-Member -NotePropertyName Response -NotePropertyValue $resp -Force
            throw $ex
        }

        Open-ApiConnection -ApiUrl "https://dorc.local/api/Root"
        InModuleScope DOrc.Cmdlet {
            $helper = [PropertiesHelper]::new()
            $helper.repository.PropertyExists("Existing Prop") | Should -Be $true
            $helper.repository.PropertyExists("MissingProp") | Should -Be $false
        }

        $global:CapturedUris | Should -Contain "https://dorc.local/api/Properties/id=Existing Prop"
        $global:CapturedUris | Should -Contain "https://dorc.local/api/Properties/id=MissingProp"
        Remove-Variable -Name CapturedUris -Scope Global -ErrorAction SilentlyContinue
    }
}

Describe "Import-DOrcProperties" {
    BeforeEach {
        InModuleScope DOrc.Cmdlet {
            [DorcApiClient]::SetAccessToken("test-jwt-token")
            [DorcApiClient]::SetImpersonateUser("tester@sefe.eu")
        }
    }

    It "Fails with empty ApiUrl" {
        { Import-DOrcProperties "" "dummy.csv" } | Should -Throw "*Cannot bind argument to parameter 'ApiUrl'*"
    }

    It "Fails with empty CsvFile" {
        { Import-DOrcProperties "https://dorc.local/api" "" } | Should -Throw "*Cannot bind argument to parameter 'CsvFile'*"
    }

    It "Handles connection failure gracefully" {
        Mock Open-ApiConnection { throw "Cannot establish connection with test string" } -ModuleName DOrc.Cmdlet
        Mock Write-Host -ModuleName DOrc.Cmdlet

        Import-DOrcProperties "test string" "test csv string"

        Should -Invoke Write-Host -ModuleName DOrc.Cmdlet -Times 1 -Exactly -ParameterFilter {
            $Object -like "*Cannot establish connection with test string*"
        }
    }

    It "Imports CSV properties and creates missing properties and values via PropertiesHelper" {
        $tempCsv = Join-Path ([System.IO.Path]::GetTempPath()) ("dorc-cmdlet-" + [guid]::NewGuid().ToString("N") + ".csv")
        try {
            @(
                [PSCustomObject]@{
                    PropertyName = "NewProp"
                    Environment  = "DV 01"
                    Value        = "Val1"
                    IsSecured    = "false"
                }
            ) | Export-Csv -Path $tempCsv -NoTypeInformation

            Mock Invoke-WebRequest -ModuleName DorcApiClient {
                param($Method, $Uri, $Body)
                if ($Method -eq "GET" -and $Uri -eq "https://dorc.local/api/Root") {
                    return [PSCustomObject]@{
                        StatusCode = 200
                        Content    = '{"Property":"https://dorc.local/api/Properties","PropertyValues":"https://dorc.local/api/PropertyValues"}'
                    }
                }
                if ($Method -eq "GET" -and $Uri -like "*/Properties/id=*") {
                    $resp = New-Object PSObject -Property @{
                        StatusCode        = [pscustomobject]@{ value__ = 404 }
                        StatusDescription = "Not Found"
                    }
                    $ex = New-Object System.Exception("404")
                    $ex | Add-Member -NotePropertyName Response -NotePropertyValue $resp -Force
                    throw $ex
                }
                if ($Method -eq "GET" -and $Uri -like "*/PropertyValues?environmentName=*") {
                    $resp = New-Object PSObject -Property @{
                        StatusCode        = [pscustomobject]@{ value__ = 404 }
                        StatusDescription = "Not Found"
                    }
                    $ex = New-Object System.Exception("404")
                    $ex | Add-Member -NotePropertyName Response -NotePropertyValue $resp -Force
                    throw $ex
                }
                if ($Method -eq "POST") {
                    return [PSCustomObject]@{
                        StatusCode = 200
                        Content    = '[{"Status":"Success","Item":{"Property":{"Name":"NewProp"}}}]'
                    }
                }
            }

            { Import-DOrcProperties -ApiUrl "https://dorc.local/api/Root" -CsvFile $tempCsv } | Should -Not -Throw
        }
        finally {
            if (Test-Path $tempCsv) { Remove-Item $tempCsv -Force }
        }
    }
}

Describe "Export-DOrcProperties" {
    BeforeEach {
        InModuleScope DOrc.Cmdlet {
            [DorcApiClient]::SetAccessToken("test-jwt-token")
        }
    }

    It "Fails with empty ApiUrl" {
        { Export-DOrcProperties "" "DV 01" "out.csv" } | Should -Throw "*Cannot bind argument to parameter 'ApiUrl'*"
    }

    It "Fails with empty Environment" {
        { Export-DOrcProperties "https://dorc.local/api" "" "out.csv" } | Should -Throw "*Cannot bind argument to parameter 'Environment'*"
    }

    It "Fails with empty CsvFile" {
        { Export-DOrcProperties "https://dorc.local/api" "DV 01" "" } | Should -Throw "*Cannot bind argument to parameter 'CsvFile'*"
    }

    It "Handles connection failure without throwing" {
        Mock Open-ApiConnection { throw "Cannot establish connection with test string" } -ModuleName DOrc.Cmdlet
        Mock Write-Host -ModuleName DOrc.Cmdlet

        { Export-DOrcProperties "test string" "DV 01" "out.csv" } | Should -Not -Throw
        Should -Invoke Write-Host -ModuleName DOrc.Cmdlet -Times 1 -Exactly -ParameterFilter {
            $Object -like "*Cannot establish connection with*"
        }
    }
}

Describe "Convert-CsvToCsvProperties validation" {
    It "Accepts valid property data" {
        $validData = [PSCustomObject]@{
            PropertyName = "ValidProperty"
            Environment  = "Development"
            Value        = "ValidValue"
            IsSecured    = "false"
        }

        $result = $validData | Convert-CsvToCsvProperties
        $result.PropertyName | Should -Be "ValidProperty"
        $result.Value | Should -Be "ValidValue"
        $result.Environment | Should -Be "Development"
        $result.IsSecured | Should -Be $false
        $result.IsArray | Should -Be $false
    }

    It "Preserves IsArray flag across CSV conversion filters" {
        $arrayRow = [PSCustomObject]@{
            PropertyName = "ArrayProperty"
            Environment  = "Development"
            Value        = '["a","b"]'
            IsSecured    = "true"
            IsArray      = "true"
        }

        $csvProp = $arrayRow | Convert-CsvToCsvProperties
        $csvProp.IsArray | Should -Be $true

        $listProp = $csvProp | Convert-CsvPropertiesToListProperties
        $listProp.IsArray | Should -Be $true

        $valObj = $csvProp | Convert-CsvPropertiesToValuesList
        $valObj.Property.IsArray | Should -Be $true

        $exported = $valObj | Convert-PropertyValueToCsvProperty
        $exported.IsArray | Should -Be $true
    }

    It "Rejects blank PropertyName" {
        $invalidData = [PSCustomObject]@{
            PropertyName = ""
            Environment  = "Development"
            Value        = "SomeValue"
            IsSecured    = "false"
        }

        { $invalidData | Convert-CsvToCsvProperties } | Should -Throw "*PropertyName cannot be blank or empty*"
    }

    It "Rejects whitespace-only PropertyName" {
        $invalidData = [PSCustomObject]@{
            PropertyName = "   "
            Environment  = "Development"
            Value        = "SomeValue"
            IsSecured    = "false"
        }

        { $invalidData | Convert-CsvToCsvProperties } | Should -Throw "*PropertyName cannot be blank or empty*"
    }

    It "Rejects blank Value" {
        $invalidData = [PSCustomObject]@{
            PropertyName = "ValidProperty"
            Environment  = "Development"
            Value        = ""
            IsSecured    = "false"
        }

        { $invalidData | Convert-CsvToCsvProperties } | Should -Throw "*Property value cannot be blank or empty. Found blank value for property 'ValidProperty'*"
    }

    It "Rejects whitespace-only Value" {
        $invalidData = [PSCustomObject]@{
            PropertyName = "ValidProperty"
            Environment  = "Development"
            Value        = "   "
            IsSecured    = "false"
        }

        { $invalidData | Convert-CsvToCsvProperties } | Should -Throw "*Property value cannot be blank or empty. Found blank value for property 'ValidProperty'*"
    }
}

Describe "OAuth Authority Discovery, JWT Claim Extraction, and Impersonation" {
    It "Resolves OAuthAuthority and scope from /ApiConfig without using the UI client ID" {
        InModuleScope DOrc.Cmdlet {
            Mock Invoke-WebRequest {
                [PSCustomObject]@{
                    StatusCode = 200
                    Content    = '{"OAuthAuthority":"https://idp.sefe.eu/","OAuthUiClientId":"dorc-ui","OAuthUiRequestedScopes":"openid profile dorc-api"}'
                }
            }

            $cfg = Resolve-DOrcIdentityAuthorityFromApiConfig -ApiUrl "https://dorc.local/api/"
            $cfg.AuthorityUrl | Should -Be "https://idp.sefe.eu"
            $cfg.Scope | Should -Be "openid profile dorc-api"
        }
    }

    It "Rejects HTTP ApiUrl before requesting OAuth configuration" {
        InModuleScope DOrc.Cmdlet {
            Mock Invoke-WebRequest { throw "Unexpected ApiConfig request." }
            { Resolve-DOrcIdentityAuthorityFromApiConfig -ApiUrl "http://dorc.local/api" } |
                Should -Throw "*ApiUrl must be a valid HTTPS URL*"
        }
    }

    It "Uses discovered OpenID Connect authorization and token endpoints for sign-in" {
        InModuleScope DOrc.Cmdlet {
            [DorcApiClient]::ClearAccessToken()
            [DorcApiClient]::ClearImpersonateUser()
            $script:DOrcIdentityServerClientId = "dorc-native-client"
            $global:CapturedIdentityAuthUrl = $null
            $global:CapturedIdentityTokenUrl = $null
            $global:IdentityCallbackJob = $null

            Mock Invoke-WebRequest {
                param($Uri, $MaximumRedirection)
                if ($Uri -like "*/ApiConfig") {
                    return [PSCustomObject]@{
                        StatusCode = 200
                        Content = '{"OAuthAuthority":"https://login.example.test/tenant/v2.0","OAuthUiClientId":"dorc-ui","OAuthUiRequestedScopes":"openid profile dorc-api"}'
                    }
                }

                $Uri | Should -Be "https://login.example.test/tenant/v2.0/.well-known/openid-configuration"
                $PSBoundParameters.ContainsKey('MaximumRedirection') | Should -BeTrue
                $MaximumRedirection | Should -Be 0
                return [PSCustomObject]@{
                    StatusCode = 200
                    Content = '{"authorization_endpoint":"https://login.example.test/tenant/oauth2/authorize","token_endpoint":"https://login.example.test/tenant/oauth2/token"}'
                }
            }

            Mock Start-Process {
                param($FilePath)
                $global:CapturedIdentityAuthUrl = $FilePath
                $authUri = [Uri]$FilePath
                $authQuery = [System.Web.HttpUtility]::ParseQueryString($authUri.Query)
                $global:IdentityCallbackJob = Start-Job -ArgumentList $authQuery["redirect_uri"], $authQuery["state"] -ScriptBlock {
                    param($redirectUri, $callbackState)
                    Start-Sleep -Milliseconds 250
                    Invoke-WebRequest -Uri "${redirectUri}?code=test-code&state=$callbackState" -UseBasicParsing | Out-Null
                }
            }

            Mock Invoke-RestMethod {
                param($Uri, $Body, $MaximumRedirection)
                $global:CapturedIdentityTokenUrl = $Uri
                $PSBoundParameters.ContainsKey('MaximumRedirection') | Should -BeTrue
                $MaximumRedirection | Should -Be 0
                $Body.code | Should -Be "test-code"
                $Body.code_verifier | Should -Not -BeNullOrEmpty
                return [PSCustomObject]@{ access_token = "test-access-token" }
            }
            Mock Resolve-DOrcUsernameFromToken { "test-user" }

            try {
                Connect-DOrcIdentityServer -ApiUrl "https://dorc.local/api" -TimeoutSeconds 10 | Should -Be $true

                $authUri = [Uri]$global:CapturedIdentityAuthUrl
                $authUri.AbsolutePath | Should -Be "/tenant/oauth2/authorize"
                $authQuery = [System.Web.HttpUtility]::ParseQueryString($authUri.Query)
                $authQuery["client_id"] | Should -Be "dorc-native-client"
                ([Uri]$authQuery["redirect_uri"]).AbsolutePath | Should -Be "/signin-callback.html"
                ([Uri]$authQuery["redirect_uri"]).Port | Should -BeGreaterThan 0
                $authQuery["state"] | Should -Not -BeNullOrEmpty
                $authQuery["scope"] | Should -Be "openid profile dorc-api"
                $authQuery["response_type"] | Should -Be "code"
                $global:CapturedIdentityTokenUrl | Should -Be "https://login.example.test/tenant/oauth2/token"
                [DorcApiClient]::AccessToken | Should -Be "test-access-token"
            }
            finally {
                if ($global:IdentityCallbackJob) {
                    Wait-Job $global:IdentityCallbackJob -Timeout 5 | Out-Null
                    Remove-Job $global:IdentityCallbackJob -Force
                    $global:IdentityCallbackJob = $null
                }
                [DorcApiClient]::ClearAccessToken()
                [DorcApiClient]::ClearImpersonateUser()
                $script:DOrcIdentityServerClientId = $null
            }
        }
    }

    It "Uses OpenID Connect discovery for a locally configured authority" {
        InModuleScope DOrc.Cmdlet {
            [DorcApiClient]::ClearAccessToken()
            [DorcApiClient]::ClearImpersonateUser()
            $script:DOrcIdentityServerAuthorityUrl = "https://login.example.test/tenant/v2.0"
            $script:DOrcIdentityServerClientId = "native-public-client"
            $script:DOrcIdentityServerScope = "openid profile api://dorc/.default"
            $global:LocalIdentityAuthUrl = $null
            $global:LocalIdentityCallbackJob = $null

            Mock Invoke-WebRequest {
                param($Uri, $MaximumRedirection)
                $Uri | Should -Be "https://login.example.test/tenant/v2.0/.well-known/openid-configuration"
                $MaximumRedirection | Should -Be 0
                [PSCustomObject]@{
                    Content = '{"authorization_endpoint":"https://login.example.test/tenant/oauth2/authorize","token_endpoint":"https://login.example.test/tenant/oauth2/token"}'
                }
            }
            Mock Start-Process {
                param($FilePath)
                $global:LocalIdentityAuthUrl = $FilePath
                $uri = [Uri]$FilePath
                $query = [System.Web.HttpUtility]::ParseQueryString($uri.Query)
                $global:LocalIdentityCallbackJob = Start-Job -ArgumentList $query["redirect_uri"], $query["state"] -ScriptBlock {
                    param($redirectUri, $callbackState)
                    Start-Sleep -Milliseconds 250
                    Invoke-WebRequest -Uri "${redirectUri}?code=local-code&state=$callbackState" -UseBasicParsing | Out-Null
                }
            }
            Mock Invoke-RestMethod {
                param($Uri, $Body, $MaximumRedirection)
                $Uri | Should -Be "https://login.example.test/tenant/oauth2/token"
                $MaximumRedirection | Should -Be 0
                $Body.client_id | Should -Be "native-public-client"
                [PSCustomObject]@{ access_token = "local-access-token" }
            }
            Mock Resolve-DOrcUsernameFromToken { "local-user" }

            try {
                Connect-DOrcIdentityServer -TimeoutSeconds 10 | Should -Be $true
                $authUri = [Uri]$global:LocalIdentityAuthUrl
                $authQuery = [System.Web.HttpUtility]::ParseQueryString($authUri.Query)
                $authQuery["client_id"] | Should -Be "native-public-client"
                $authQuery["scope"] | Should -Be "openid profile api://dorc/.default"
                [DorcApiClient]::AccessToken | Should -Be "local-access-token"
                Should -Invoke Invoke-WebRequest -Times 1 -Exactly -ParameterFilter {
                    $Uri -eq "https://login.example.test/tenant/v2.0/.well-known/openid-configuration"
                }
            }
            finally {
                if ($global:LocalIdentityCallbackJob) {
                    Wait-Job $global:LocalIdentityCallbackJob -Timeout 5 | Out-Null
                    Remove-Job $global:LocalIdentityCallbackJob -Force
                }
                [DorcApiClient]::ClearAccessToken()
                [DorcApiClient]::ClearImpersonateUser()
                $script:DOrcIdentityServerAuthorityUrl = $null
                $script:DOrcIdentityServerClientId = $null
                $script:DOrcIdentityServerScope = $null
            }
        }
    }

    It "Rejects unsafe discovered endpoints before opening a browser" {
        InModuleScope DOrc.Cmdlet {
            $script:DOrcIdentityServerClientId = "native-client"
            Mock Resolve-DOrcIdentityAuthorityFromApiConfig {
                [PSCustomObject]@{ AuthorityUrl = "https://login.example.test/tenant/v2.0"; Scope = "openid" }
            }
            Mock Invoke-WebRequest {
                [PSCustomObject]@{
                    Content = (@{
                        authorization_endpoint = $global:TestAuthorizationEndpoint
                        token_endpoint = $global:TestTokenEndpoint
                    } | ConvertTo-Json)
                }
            }
            Mock Start-Process {}
            $global:TestAuthorizationEndpoint = "https://login.example.test/tenant/oauth2/authorize"
            foreach ($endpoint in @(
                "https://evil.example.test/tenant/oauth2/token",
                "https://login.example.test:444/tenant/oauth2/token",
                "https://login.example.test/other/oauth2/token",
                "http://login.example.test/tenant/oauth2/token",
                "https://login.example.test/tenant%2fother/oauth2/token"
            )) {
                $global:TestTokenEndpoint = $endpoint
                { Connect-DOrcIdentityServer -ApiUrl "https://dorc.local/api" } | Should -Throw "*endpoints must use HTTPS*"
            }
            $global:TestTokenEndpoint = "https://login.example.test/tenant/oauth2/token"
            $global:TestAuthorizationEndpoint = "https://evil.example.test/tenant/oauth2/authorize"
            { Connect-DOrcIdentityServer -ApiUrl "https://dorc.local/api" } | Should -Throw "*endpoints must use HTTPS*"
            Should -Invoke Start-Process -Times 0 -Exactly
            $script:DOrcIdentityServerClientId = $null
        }
    }

    It "Rejects insecure or locally mismatched authorities before requesting metadata" {
        InModuleScope DOrc.Cmdlet {
            Mock Resolve-DOrcIdentityAuthorityFromApiConfig {
                [PSCustomObject]@{ AuthorityUrl = $global:TestAuthority; Scope = "openid" }
            }
            Mock Invoke-WebRequest {}
            $previousAuthority = $script:DOrcIdentityServerAuthorityUrl
            try {
                $script:DOrcIdentityServerAuthorityUrl = $null
                $global:TestAuthority = "http://login.example.test/tenant/v2.0"
                { Connect-DOrcIdentityServer -ApiUrl "https://dorc.local/api" } | Should -Throw "*valid HTTPS URL*"
                $script:DOrcIdentityServerAuthorityUrl = "https://login.example.test/trusted/v2.0"
                $global:TestAuthority = "https://login.example.test/other/v2.0"
                { Connect-DOrcIdentityServer -ApiUrl "https://dorc.local/api" } | Should -Throw "*does not match the locally configured authority*"
                Should -Invoke Invoke-WebRequest -Times 0 -Exactly
            }
            finally {
                $script:DOrcIdentityServerAuthorityUrl = $previousAuthority
            }
        }
    }

    It "Extracts preferred_username from base64url-encoded JWT payload and sets X-Impersonate-User header" {
        $payloadJson = '{"preferred_username":"dmitry.repin@sefe.eu","sub":"123"}'
        $payloadBase64 = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($payloadJson)).TrimEnd('=').Replace('+', '-').Replace('/', '_')
        $fakeJwt = "eyJhbGciOiJSUzI1NiJ9.$payloadBase64.signature"

        $resolved = Resolve-DOrcUsernameFromToken -Token $fakeJwt
        $resolved | Should -Be "dmitry.repin@sefe.eu"

        Set-DOrcImpersonateUser -Username $resolved
        Get-DOrcImpersonateUser | Should -Be "dmitry.repin@sefe.eu"

        Clear-DOrcImpersonateUser
        Get-DOrcImpersonateUser | Should -Be $null
    }
}


