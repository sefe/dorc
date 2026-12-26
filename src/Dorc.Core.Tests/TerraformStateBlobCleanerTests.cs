using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core.Terraform;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class TerraformStateBlobCleanerTests
    {
        private string _root = null!;

        [TestInitialize]
        public void Initialize()
        {
            _root = Path.Join(Directory.GetCurrentDirectory(), "blob-cleaner-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }

        private sealed class DelegateHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

            public DelegateHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            {
                _handler = handler;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => _handler(request, cancellationToken);
        }

        private static ScriptGroup CreateConfiguredGroup(string storageAccount = "stvalid01") => new()
        {
            TerraformStateStorageAccount = storageAccount,
            TerraformStateContainerName = "tfstate",
            TerraformStateKey = "proj/comp/env.tfstate",
            CommonProperties = new Dictionary<string, VariableValue>()
        };

        [TestMethod]
        public async Task DeleteStateBlobAsync_RejectsInvalidStorageAccountNamesBeforeHttpCalls()
        {
            Assert.IsTrue(TerraformStateBlobCleaner.IsValidStorageAccountName("abc"));
            Assert.IsTrue(TerraformStateBlobCleaner.IsValidStorageAccountName("st1234567890123456789012"));

            var invalidNames = new[]
            {
                null,
                "",
                "   ",
                "ab",
                "st12345678901234567890123",
                "ST01",
                "st-01",
                "st_01",
                "evil.com#",
                "st01.evil.com",
                "st01/path"
            };

            var httpCalled = false;
            var cleaner = new TerraformStateBlobCleaner(
                NullLogger.Instance,
                null,
                new HttpClient(new DelegateHttpMessageHandler((_, _) =>
                {
                    httpCalled = true;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                })),
                key => key == "ARM_ACCESS_TOKEN" ? "tok" : null);

            foreach (var invalid in invalidNames)
            {
                Assert.IsFalse(TerraformStateBlobCleaner.IsValidStorageAccountName(invalid), $"Expected '{invalid}' to be invalid.");
                if (!string.IsNullOrWhiteSpace(invalid))
                {
                    var group = CreateConfiguredGroup(invalid);
                    var result = await cleaner.DeleteStateBlobAsync(
                        group.TerraformStateStorageAccount,
                        group.TerraformStateContainerName,
                        group.TerraformStateKey,
                        group.CommonProperties);
                    Assert.AreEqual(TerraformStateBlobCleanupOutcome.Failed, result.Outcome);
                    Assert.IsFalse(result.Succeeded);
                    Assert.IsFalse(result.BlobRemoved);
                }
            }

            Assert.IsFalse(httpCalled);
        }

        [TestMethod]
        public async Task DeleteStateBlobAsync_FailsClosedWhenETagIsMissing()
        {
            var putOrDeleteCalled = false;
            var cleaner = new TerraformStateBlobCleaner(
                NullLogger.Instance,
                null,
                new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                {
                    if (req.Method == HttpMethod.Get)
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("{\"version\":4,\"resources\":[]}", Encoding.UTF8, "application/json")
                        });
                    }

                    putOrDeleteCalled = true;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                })),
                key => key == "ARM_ACCESS_TOKEN" ? "tok" : null);

            Assert.IsFalse(await cleaner.DeleteStateBlobIfConfiguredAsync(CreateConfiguredGroup()));
            Assert.IsFalse(putOrDeleteCalled);
        }

        [TestMethod]
        public async Task DeleteStateBlobAsync_ReleasesLeaseInFinallyWhenDeleteThrowsOrCancels()
        {
            var originalRetryDelay = TerraformStateBlobCleaner.RetryBaseDelay;
            TerraformStateBlobCleaner.RetryBaseDelay = TimeSpan.FromMilliseconds(1);
            try
            {
                var releaseAttempts = 0;
                var deleteAttempts = 0;
                var throwingDeleteCleaner = new TerraformStateBlobCleaner(
                    NullLogger.Instance,
                    null,
                    new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                    {
                        if (req.Method == HttpMethod.Get)
                        {
                            var resp = new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent("{\"version\":4,\"resources\":[]}", Encoding.UTF8, "application/json")
                            };
                            resp.Headers.ETag = new EntityTagHeaderValue($"\"0x{deleteAttempts + 1}\"");
                            return Task.FromResult(resp);
                        }
                        if (req.Method == HttpMethod.Put)
                        {
                            if (req.Headers.TryGetValues("x-ms-lease-action", out var actions) && actions.Contains("release"))
                            {
                                releaseAttempts++;
                                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                            }
                            var leaseResp = new HttpResponseMessage(HttpStatusCode.Created);
                            leaseResp.Headers.TryAddWithoutValidation("x-ms-lease-id", $"lease-{deleteAttempts}");
                            return Task.FromResult(leaseResp);
                        }
                        deleteAttempts++;
                        throw new HttpRequestException("Simulated transient network drop");
                    })),
                    key => key == "ARM_ACCESS_TOKEN" ? "tok" : null);

                Assert.IsFalse(await throwingDeleteCleaner.DeleteStateBlobIfConfiguredAsync(CreateConfiguredGroup()));
                Assert.AreEqual(3, deleteAttempts);
                Assert.AreEqual(3, releaseAttempts);

                var cancelReleaseCalled = false;
                using var cts = new CancellationTokenSource();
                var cancellingCleaner = new TerraformStateBlobCleaner(
                    NullLogger.Instance,
                    null,
                    new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                    {
                        if (req.Method == HttpMethod.Get)
                        {
                            var resp = new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent("{\"version\":4,\"resources\":[]}", Encoding.UTF8, "application/json")
                            };
                            resp.Headers.ETag = new EntityTagHeaderValue("\"0xC1\"");
                            return Task.FromResult(resp);
                        }
                        if (req.Method == HttpMethod.Put)
                        {
                            if (req.Headers.TryGetValues("x-ms-lease-action", out var actions) && actions.Contains("release"))
                            {
                                cancelReleaseCalled = true;
                                throw new HttpRequestException("Release failed during cancellation");
                            }
                            var leaseResp = new HttpResponseMessage(HttpStatusCode.Created);
                            leaseResp.Headers.TryAddWithoutValidation("x-ms-lease-id", "lease-cancel");
                            return Task.FromResult(leaseResp);
                        }
                        cts.Cancel();
                        throw new OperationCanceledException(cts.Token);
                    })),
                    key => key == "ARM_ACCESS_TOKEN" ? "tok" : null);

                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    cancellingCleaner.DeleteStateBlobIfConfiguredAsync(CreateConfiguredGroup(), cts.Token));
                Assert.IsTrue(cancelReleaseCalled);
            }
            finally
            {
                TerraformStateBlobCleaner.RetryBaseDelay = originalRetryDelay;
            }
        }

        [TestMethod]
        public async Task DeleteStateBlobAsync_RetriesTransientFailuresWithFreshETagAndSucceeds()
        {
            var originalRetryDelay = TerraformStateBlobCleaner.RetryBaseDelay;
            TerraformStateBlobCleaner.RetryBaseDelay = TimeSpan.FromMilliseconds(1);
            try
            {
                var getCount = 0;
                var seenDeleteEtags = new List<string>();
                var cleaner = new TerraformStateBlobCleaner(
                    NullLogger.Instance,
                    null,
                    new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                    {
                        if (req.Method == HttpMethod.Get)
                        {
                            getCount++;
                            if (getCount == 1)
                            {
                                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                            }
                            var resp = new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent("{\"version\":4,\"resources\":[]}", Encoding.UTF8, "application/json")
                            };
                            resp.Headers.ETag = new EntityTagHeaderValue($"\"0xETAG{getCount}\"");
                            return Task.FromResult(resp);
                        }
                        if (req.Method == HttpMethod.Put)
                        {
                            if (req.Headers.TryGetValues("x-ms-lease-action", out var actions) && actions.Contains("release"))
                            {
                                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                            }
                            var leaseResp = new HttpResponseMessage(HttpStatusCode.Created);
                            leaseResp.Headers.TryAddWithoutValidation("x-ms-lease-id", $"lease-{getCount}");
                            return Task.FromResult(leaseResp);
                        }

                        seenDeleteEtags.Add(req.Headers.IfMatch.ToString());
                        if (seenDeleteEtags.Count == 1)
                        {
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                        }
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
                    })),
                    key => key == "ARM_ACCESS_TOKEN" ? "tok" : null);

                var result = await cleaner.DeleteStateBlobAsync("stvalid01", "tfstate", "proj/comp/env.tfstate");
                Assert.AreEqual(TerraformStateBlobCleanupOutcome.Deleted, result.Outcome);
                Assert.IsTrue(result.Succeeded);
                Assert.IsTrue(result.BlobRemoved);
                Assert.AreEqual(3, getCount);
                Assert.HasCount(2, seenDeleteEtags);
                Assert.AreEqual("\"0xETAG2\"", seenDeleteEtags[0]);
                Assert.AreEqual("\"0xETAG3\"", seenDeleteEtags[1]);
            }
            finally
            {
                TerraformStateBlobCleaner.RetryBaseDelay = originalRetryDelay;
            }
        }

        [TestMethod]
        public void ConfigureCliProcessStartInfo_HandlesWindowsAndUnixSafely()
        {
            var args = new[] { "account", "get-access-token", "--resource", "https://storage.azure.com/", "--query", "accessToken", "-o", "tsv" };

            var winPsi = new System.Diagnostics.ProcessStartInfo();
            TerraformStateBlobCleaner.ConfigureCliProcessStartInfo(winPsi, "az.cmd", useCmdWrapper: true, args);
            Assert.AreEqual("cmd.exe", winPsi.FileName);
            Assert.AreEqual("/d", winPsi.ArgumentList[0]);
            Assert.AreEqual("/s", winPsi.ArgumentList[1]);
            Assert.AreEqual("/c", winPsi.ArgumentList[2]);
            Assert.AreEqual("az", winPsi.ArgumentList[3]);
            Assert.AreEqual("account", winPsi.ArgumentList[4]);
            Assert.IsTrue(winPsi.RedirectStandardOutput);
            Assert.IsTrue(winPsi.RedirectStandardError);

            Assert.ThrowsExactly<ArgumentException>(() =>
                TerraformStateBlobCleaner.ConfigureCliProcessStartInfo(new System.Diagnostics.ProcessStartInfo(), "az.cmd", useCmdWrapper: true, new[] { "account", "&calc" }));
            Assert.ThrowsExactly<ArgumentException>(() =>
                TerraformStateBlobCleaner.ConfigureCliProcessStartInfo(new System.Diagnostics.ProcessStartInfo(), "az.cmd", useCmdWrapper: true, new[] { "account", "bad\"arg" }));

            var unixPsi = new System.Diagnostics.ProcessStartInfo();
            TerraformStateBlobCleaner.ConfigureCliProcessStartInfo(unixPsi, "az", useCmdWrapper: false, args);
            Assert.AreEqual("az", unixPsi.FileName);
            Assert.HasCount(args.Length, unixPsi.ArgumentList);
            Assert.AreEqual("account", unixPsi.ArgumentList[0]);
        }

        [TestMethod]
        public async Task DeleteStateBlobAsync_HandlesMissingConfigCredentialsCustomDelegateAndExceptions()
        {
            Assert.ThrowsExactly<ArgumentNullException>(() => new TerraformStateBlobCleaner((ILogger<TerraformStateBlobCleaner>)null!));

            var defaultCleaner = new TerraformStateBlobCleaner(NullLogger<TerraformStateBlobCleaner>.Instance);
            var notConfigured = await defaultCleaner.DeleteStateBlobAsync(null, null, null);
            Assert.AreEqual(TerraformStateBlobCleanupOutcome.NotConfigured, notConfigured.Outcome);
            Assert.IsTrue(notConfigured.Succeeded);
            Assert.IsFalse(notConfigured.BlobRemoved);

            Assert.IsFalse(await defaultCleaner.DeleteStateBlobIfConfiguredAsync(null));
            Assert.IsFalse(await defaultCleaner.DeleteStateBlobIfConfiguredAsync(new ScriptGroup()));
            Assert.IsFalse(await defaultCleaner.DeleteStateBlobIfConfiguredAsync(new ScriptGroup
            {
                TerraformStateStorageAccount = "st01"
            }));
            Assert.IsFalse(await defaultCleaner.DeleteStateBlobIfConfiguredAsync(new ScriptGroup
            {
                TerraformStateStorageAccount = "st01",
                TerraformStateContainerName = "tfstate"
            }));

            // Untrusted CommonProperties fallback is ignored when ScriptGroup state fields are omitted
            var untrustedPropsOnlyGroup = new ScriptGroup
            {
                CommonProperties = new Dictionary<string, VariableValue>
                {
                    [TerraformStateBlobCleaner.StorageAccountPropertyName] = new() { Value = "st01" },
                    [TerraformStateBlobCleaner.ContainerNamePropertyName] = new() { Value = "tfstate" },
                    [TerraformStateBlobCleaner.KeyPropertyName] = new() { Value = "proj/comp/env.tfstate" }
                }
            };
            Assert.IsFalse(await defaultCleaner.DeleteStateBlobIfConfiguredAsync(untrustedPropsOnlyGroup));

            // Partial or non-GUID SPN credentials fail closed
            var partialCredsResult = await defaultCleaner.DeleteStateBlobAsync(
                "st01", "tfstate", "proj/comp/env.tfstate",
                new Dictionary<string, VariableValue>
                {
                    ["TerraformClientId"] = new() { Value = Guid.NewGuid().ToString() }
                });
            Assert.AreEqual(TerraformStateBlobCleanupOutcome.Failed, partialCredsResult.Outcome);

            var invalidGuidCredsResult = await defaultCleaner.DeleteStateBlobAsync(
                "st01", "tfstate", "proj/comp/env.tfstate",
                new Dictionary<string, VariableValue>
                {
                    ["TerraformClientId"] = new() { Value = "not-a-guid" },
                    ["TerraformClientSecret"] = new() { Value = "secret" },
                    ["TerraformTenantId"] = new() { Value = Guid.NewGuid().ToString() }
                });
            Assert.AreEqual(TerraformStateBlobCleanupOutcome.Failed, invalidGuidCredsResult.Outcome);

            foreach (var invalidKey in new[]
            {
                "proj/comp/env.txt",
                "proj/env.tfstate",
                "proj\\comp\\env.tfstate",
                "proj/../comp/env.tfstate",
                "proj/./comp/env.tfstate",
                "proj//env.tfstate",
                "   "
            })
            {
                Assert.IsFalse(TerraformStateBlobCleaner.IsValidStateBlobKey(invalidKey), $"Key '{invalidKey}' should be invalid");
                var invalidKeyGroup = new ScriptGroup
                {
                    TerraformStateStorageAccount = "st01",
                    TerraformStateContainerName = "tfstate",
                    TerraformStateKey = invalidKey
                };
                Assert.IsFalse(await defaultCleaner.DeleteStateBlobIfConfiguredAsync(invalidKeyGroup));
            }
            Assert.IsFalse(TerraformStateBlobCleaner.IsValidStateBlobKey(null));
            Assert.IsTrue(TerraformStateBlobCleaner.IsValidStateBlobKey("proj/comp/env.TFSTATE"));
            Assert.AreEqual("az.cmd", TerraformStateBlobCleaner.ResolveAzCliExecutableForPlatform(true));
            Assert.AreEqual("az", TerraformStateBlobCleaner.ResolveAzCliExecutableForPlatform(false));
            Assert.IsFalse(string.IsNullOrWhiteSpace(TerraformStateBlobCleaner.DefaultAzCliExecutableResolver()));

            var originalAzResolver = TerraformStateBlobCleaner.DefaultAzCliExecutableResolver;
            var originalRetryDelay = TerraformStateBlobCleaner.RetryBaseDelay;
            TerraformStateBlobCleaner.DefaultAzCliExecutableResolver = () => "nonexistent-az-binary-for-unit-tests";
            TerraformStateBlobCleaner.RetryBaseDelay = TimeSpan.FromMilliseconds(1);
            try
            {
                static HttpResponseMessage CreateBlobStorageResponse(HttpRequestMessage req, HttpStatusCode deleteStatus = HttpStatusCode.Accepted)
                {
                    if (req.Method == HttpMethod.Get)
                    {
                        var resp = new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("{\"version\":4,\"resources\":[]}", Encoding.UTF8, "application/json")
                        };
                        resp.Headers.ETag = new EntityTagHeaderValue("\"0x8D1\"");
                        return resp;
                    }
                    if (req.Method == HttpMethod.Put)
                    {
                        if (req.Headers.TryGetValues("x-ms-lease-action", out var actions) && actions.Contains("release"))
                        {
                            return new HttpResponseMessage(HttpStatusCode.OK);
                        }
                        var leaseResp = new HttpResponseMessage(HttpStatusCode.Created);
                        leaseResp.Headers.TryAddWithoutValidation("x-ms-lease-id", "lease-guid-test");
                        return leaseResp;
                    }
                    return new HttpResponseMessage(deleteStatus);
                }

                var groupWithState = new ScriptGroup
                {
                    TerraformStateStorageAccount = "st01",
                    TerraformStateContainerName = "tfstate",
                    TerraformStateKey = "proj/comp/env.tfstate",
                    CommonProperties = new Dictionary<string, VariableValue>()
                };

                var imdsSkipCleaner = new TerraformStateBlobCleaner(
                    NullLogger.Instance,
                    null,
                    new HttpClient(new DelegateHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))),
                    _ => null);
                Assert.IsFalse(await imdsSkipCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                var imdsThrowSkipCleaner = new TerraformStateBlobCleaner(
                    NullLogger.Instance,
                    null,
                    new HttpClient(new DelegateHttpMessageHandler((_, _) => throw new HttpRequestException("IMDS unreachable"))),
                    _ => null);
                Assert.IsFalse(await imdsThrowSkipCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                var directOidcCleaner = new TerraformStateBlobCleaner(
                    NullLogger.Instance,
                    null,
                    new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                    {
                        if (req.RequestUri!.Host.Contains("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase))
                        {
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent("{\"access_token\":\"direct-oidc-tok\"}", Encoding.UTF8, "application/json")
                            });
                        }
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                    })),
                    key => key switch
                    {
                        "ARM_TENANT_ID" => "tenant-oidc",
                        "ARM_CLIENT_ID" => "client-oidc",
                        "ARM_OIDC_TOKEN" => "inline-jwt-assertion",
                        _ => null
                    });
                var notFoundResult = await directOidcCleaner.DeleteStateBlobAsync(
                    groupWithState.TerraformStateStorageAccount,
                    groupWithState.TerraformStateContainerName,
                    groupWithState.TerraformStateKey);
                Assert.AreEqual(TerraformStateBlobCleanupOutcome.NotFound, notFoundResult.Outcome);
                Assert.IsTrue(notFoundResult.Succeeded);
                Assert.IsTrue(notFoundResult.BlobRemoved);

                using var cancelledCts = new CancellationTokenSource();
                cancelledCts.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    TerraformStateBlobCleaner.TryAcquireCliTokenFromProcessAsync("az", new[] { "--version" }, cancelledCts.Token));
                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    TerraformStateBlobCleaner.TryAcquireCliTokenFromProcessAsync("az.cmd", new[] { "--version" }, cancelledCts.Token));
                Assert.IsNull(await TerraformStateBlobCleaner.TryAcquireCliTokenFromProcessAsync("ping", new[] { "127.0.0.1", "-n", "10" }, CancellationToken.None));

                var imdsFailCleaner = new TerraformStateBlobCleaner(
                    NullLogger.Instance,
                    null,
                    new HttpClient(new DelegateHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))),
                    key => key == "ARM_USE_MSI" ? "true" : null);
                Assert.IsFalse(await imdsFailCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                var directTokenCleaner = new TerraformStateBlobCleaner(
                    NullLogger.Instance,
                    null,
                    new HttpClient(new DelegateHttpMessageHandler((req, _) => Task.FromResult(CreateBlobStorageResponse(req)))),
                    key => key == "ARM_ACCESS_TOKEN" ? "direct-storage-tok" : null);
                Assert.IsTrue(await directTokenCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                var cliDelegateCleaner = new TerraformStateBlobCleaner(
                    NullLogger.Instance,
                    null,
                    new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                        Task.FromResult(req.RequestUri!.Host == "169.254.169.254"
                            ? new HttpResponseMessage(HttpStatusCode.NotFound)
                            : CreateBlobStorageResponse(req)))),
                    _ => null,
                    _ => Task.FromResult<string?>("cli-delegate-token"));
                Assert.IsTrue(await cliDelegateCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                var cliEmptyDelegateCleaner = new TerraformStateBlobCleaner(
                    NullLogger.Instance,
                    null,
                    new HttpClient(new DelegateHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))),
                    key => key switch
                    {
                        "ARM_TENANT_ID" => "arm-tenant",
                        "ARM_CLIENT_ID" => "arm-client",
                        "ARM_CLIENT_SECRET" => "arm-secret",
                        _ => null
                    },
                    _ => Task.FromResult<string?>("   "));
                Assert.IsFalse(await cliEmptyDelegateCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                Assert.IsNull(await TerraformStateBlobCleaner.TryAcquireCliTokenFromProcessAsync("dotnet", new[] { "--version" }, CancellationToken.None));
                Assert.IsNull(await TerraformStateBlobCleaner.TryAcquireCliTokenFromProcessAsync("cmd.exe", new[] { "/c", "echo." }, CancellationToken.None));
                Assert.IsNull(await TerraformStateBlobCleaner.TryAcquireCliTokenFromProcessAsync("nonexistent-cli-exe-xyz", Array.Empty<string>(), CancellationToken.None));

                Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState(null));
                Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState("   "));
                Assert.IsFalse(TerraformStateBlobCleaner.HasRemainingResourcesInState("{\"version\":4,\"resources\":[]}"));
                Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState("{\"version\":4}"));
                Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState("{\"version\":4,\"resources\":\"none\"}"));
                Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState("[]"));
                Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState("{\"resources\":[]}"));
                Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState("{\"version\":\"4\",\"resources\":[]}"));
                Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState("{\"version\":4,\"resources\":[{\"type\":\"azurerm_rg\"}]}"));
                Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState("{not-valid-json"));

                var imdsSuccessCleaner = new TerraformStateBlobCleaner(
                    NullLogger.Instance,
                    null,
                    new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                    {
                        if (req.RequestUri!.Host == "169.254.169.254" && req.Headers.Contains("Metadata"))
                        {
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent("{\"access_token\":\"imds-tok\"}", Encoding.UTF8, "application/json")
                            });
                        }

                        return Task.FromResult(CreateBlobStorageResponse(req));
                    })),
                    key => key == "ARM_CLIENT_ID" ? "user-assigned-mi-id" : null);
                Assert.IsTrue(await imdsSuccessCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                var envSpnCleaner = new TerraformStateBlobCleaner(
                    NullLogger.Instance,
                    null,
                    new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                    {
                        if (req.RequestUri!.Host.Contains("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase))
                        {
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent("{\"access_token\":\"env-spn-tok\"}", Encoding.UTF8, "application/json")
                            });
                        }

                        return Task.FromResult(CreateBlobStorageResponse(req, HttpStatusCode.NoContent));
                    })),
                    key => key switch
                    {
                        "ARM_TENANT_ID" => "arm-tenant",
                        "ARM_CLIENT_ID" => "arm-client",
                        "ARM_CLIENT_SECRET" => "arm-secret",
                        _ => null
                    });
                Assert.IsTrue(await envSpnCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                var tempTokenFile = Path.Combine(_root, $"dorc-oidc-{Guid.NewGuid():N}.jwt");
                await File.WriteAllTextAsync(tempTokenFile, "  federated-jwt-assertion  ");
                try
                {
                    var oidcCleaner = new TerraformStateBlobCleaner(
                        NullLogger.Instance,
                        null,
                        new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                        {
                            if (req.RequestUri!.Host.Contains("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase))
                            {
                                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                                {
                                    Content = new StringContent("{\"access_token\":\"oidc-tok\"}", Encoding.UTF8, "application/json")
                                });
                            }

                            return Task.FromResult(CreateBlobStorageResponse(req, HttpStatusCode.Accepted));
                        })),
                        key => key switch
                        {
                            "AZURE_TENANT_ID" => "tenant-oidc",
                            "AZURE_CLIENT_ID" => "client-oidc",
                            "AZURE_FEDERATED_TOKEN_FILE" => tempTokenFile,
                            _ => null
                        });
                    Assert.IsTrue(await oidcCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                    var oidcMissingFileCleaner = new TerraformStateBlobCleaner(
                        NullLogger.Instance,
                        null,
                        new HttpClient(new DelegateHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)))),
                        key => key switch
                        {
                            "AZURE_TENANT_ID" => "tenant-oidc",
                            "AZURE_CLIENT_ID" => "client-oidc",
                            "AZURE_FEDERATED_TOKEN_FILE" => tempTokenFile + ".missing",
                            _ => null
                        });
                    Assert.IsFalse(await oidcMissingFileCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                    var emptyTokenFile = tempTokenFile + ".empty";
                    await File.WriteAllTextAsync(emptyTokenFile, "   ");
                    try
                    {
                        var oidcEmptyFileCleaner = new TerraformStateBlobCleaner(
                            NullLogger.Instance,
                            null,
                            new HttpClient(new DelegateHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)))),
                            key => key switch
                            {
                                "AZURE_TENANT_ID" => "tenant-oidc",
                                "AZURE_CLIENT_ID" => "client-oidc",
                                "AZURE_FEDERATED_TOKEN_FILE" => emptyTokenFile,
                                _ => null
                            });
                        Assert.IsFalse(await oidcEmptyFileCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));
                    }
                    finally
                    {
                        File.Delete(emptyTokenFile);
                    }

                    var oidcHttpFailCleaner = new TerraformStateBlobCleaner(
                        NullLogger.Instance,
                        null,
                        new HttpClient(new DelegateHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)))),
                        key => key switch
                        {
                            "AZURE_TENANT_ID" => "tenant-oidc",
                            "AZURE_CLIENT_ID" => "client-oidc",
                            "AZURE_FEDERATED_TOKEN_FILE" => tempTokenFile,
                            _ => null
                        });
                    Assert.IsFalse(await oidcHttpFailCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                    var miCleaner = new TerraformStateBlobCleaner(
                        NullLogger.Instance,
                        null,
                        new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                        {
                            if (req.Headers.Contains("X-IDENTITY-HEADER"))
                            {
                                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                                {
                                    Content = new StringContent("{\"access_token\":\"mi-tok\"}", Encoding.UTF8, "application/json")
                                });
                            }

                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                        })),
                        key => key switch
                        {
                            "IDENTITY_ENDPOINT" => "http://169.254.169.254/metadata/identity/oauth2/token?custom=1",
                            "IDENTITY_HEADER" => "secret-header",
                            _ => null
                        });
                    Assert.IsTrue(await miCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                    var miFailCleaner = new TerraformStateBlobCleaner(
                        NullLogger.Instance,
                        null,
                        new HttpClient(new DelegateHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)))),
                        key => key switch
                        {
                            "IDENTITY_ENDPOINT" => "http://169.254.169.254/metadata/identity/oauth2/token",
                            "IDENTITY_HEADER" => "secret-header",
                            _ => null
                        });
                    Assert.IsFalse(await miFailCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));
                }
                finally
                {
                    File.Delete(tempTokenFile);
                }

                groupWithState.CommonProperties["TerraformClientId"] = new() { Value = Guid.NewGuid().ToString() };
                groupWithState.CommonProperties["TerraformClientSecret"] = new() { Value = "secret" };
                groupWithState.CommonProperties["TerraformTenantId"] = new() { Value = Guid.NewGuid().ToString() };

                var tokenFailCleaner = new TerraformStateBlobCleaner(NullLogger.Instance, new HttpClient(new DelegateHttpMessageHandler((_, _) =>
                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)))));
                Assert.IsFalse(await tokenFailCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                var missingTokenCleaner = new TerraformStateBlobCleaner(NullLogger.Instance, new HttpClient(new DelegateHttpMessageHandler((_, _) =>
                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"token_type\":\"Bearer\"}", Encoding.UTF8, "application/json")
                    }))));
                Assert.IsFalse(await missingTokenCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                var blankTokenCleaner = new TerraformStateBlobCleaner(NullLogger.Instance, new HttpClient(new DelegateHttpMessageHandler((_, _) =>
                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"access_token\":\"   \"}", Encoding.UTF8, "application/json")
                    }))));
                Assert.IsFalse(await blankTokenCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                foreach (var status in new[] { HttpStatusCode.Accepted, HttpStatusCode.NotFound, HttpStatusCode.InternalServerError })
                {
                    HttpRequestMessage? deleteRequest = null;
                    var httpCleaner = new TerraformStateBlobCleaner(NullLogger.Instance, new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                    {
                        if (req.Method == HttpMethod.Post)
                        {
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent("{\"access_token\":\"tok-123\"}", Encoding.UTF8, "application/json")
                            });
                        }

                        if (req.Method == HttpMethod.Delete)
                        {
                            deleteRequest = req;
                        }

                        return Task.FromResult(CreateBlobStorageResponse(req, status));
                    })));

                    var deleted = await httpCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState);
                    Assert.AreEqual(status != HttpStatusCode.InternalServerError, deleted);
                    Assert.IsNotNull(deleteRequest);
                    Assert.AreEqual("https://st01.blob.core.windows.net/tfstate/proj/comp/env.tfstate", deleteRequest!.RequestUri!.ToString());
                    Assert.AreEqual("Bearer", deleteRequest.Headers.Authorization!.Scheme);
                    Assert.AreEqual("tok-123", deleteRequest.Headers.Authorization.Parameter);
                    Assert.IsTrue(deleteRequest.Headers.Contains("x-ms-version"));
                    Assert.IsTrue(deleteRequest.Headers.Contains("x-ms-delete-snapshots"));
                    Assert.IsTrue(deleteRequest.Headers.Contains("If-Match"));
                    Assert.IsTrue(deleteRequest.Headers.Contains("x-ms-lease-id"));
                }

                var get404Cleaner = new TerraformStateBlobCleaner(NullLogger.Instance, new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                    Task.FromResult(req.Method == HttpMethod.Post
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"tok\"}", Encoding.UTF8, "application/json") }
                        : new HttpResponseMessage(HttpStatusCode.NotFound)))));
                Assert.IsTrue(await get404Cleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                var get500Cleaner = new TerraformStateBlobCleaner(NullLogger.Instance, new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                    Task.FromResult(req.Method == HttpMethod.Post
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"tok\"}", Encoding.UTF8, "application/json") }
                        : new HttpResponseMessage(HttpStatusCode.InternalServerError)))));
                Assert.IsFalse(await get500Cleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                var nonEmptyStateCleaner = new TerraformStateBlobCleaner(NullLogger.Instance, new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                    Task.FromResult(req.Method == HttpMethod.Post
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"tok\"}", Encoding.UTF8, "application/json") }
                        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"version\":4,\"resources\":[{\"type\":\"res\"}]}", Encoding.UTF8, "application/json") }))));
                Assert.IsFalse(await nonEmptyStateCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                var leaseConflictCleaner = new TerraformStateBlobCleaner(NullLogger.Instance, new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                {
                    if (req.Method == HttpMethod.Post)
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"tok\"}", Encoding.UTF8, "application/json") });
                    if (req.Method == HttpMethod.Get)
                    {
                        var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"version\":4,\"resources\":[]}", Encoding.UTF8, "application/json") };
                        resp.Headers.ETag = new EntityTagHeaderValue("\"0x8D1\"");
                        return Task.FromResult(resp);
                    }
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict));
                })));
                Assert.IsFalse(await leaseConflictCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                var leaseNoHeaderCleaner = new TerraformStateBlobCleaner(NullLogger.Instance, new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                {
                    if (req.Method == HttpMethod.Post)
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"tok\"}", Encoding.UTF8, "application/json") });
                    if (req.Method == HttpMethod.Get)
                    {
                        var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"version\":4,\"resources\":[]}", Encoding.UTF8, "application/json") };
                        resp.Headers.ETag = new EntityTagHeaderValue("\"0x8D1\"");
                        return Task.FromResult(resp);
                    }
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                })));
                Assert.IsFalse(await leaseNoHeaderCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));

                var leaseReleased = false;
                var leaseDeleteFailCleaner = new TerraformStateBlobCleaner(NullLogger.Instance, new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                {
                    if (req.Method == HttpMethod.Post)
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"tok\"}", Encoding.UTF8, "application/json") });
                    if (req.Method == HttpMethod.Get)
                    {
                        var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"version\":4,\"resources\":[]}", Encoding.UTF8, "application/json") };
                        resp.Headers.ETag = new EntityTagHeaderValue("\"0x8D1\"");
                        return Task.FromResult(resp);
                    }
                    if (req.Method == HttpMethod.Put)
                    {
                        if (req.Headers.TryGetValues("x-ms-lease-action", out var actions) && actions.Contains("release"))
                        {
                            leaseReleased = true;
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                        }
                        var leaseResp = new HttpResponseMessage(HttpStatusCode.Created);
                        leaseResp.Headers.TryAddWithoutValidation("x-ms-lease-id", "lease-guid-1");
                        return Task.FromResult(leaseResp);
                    }
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                })));
                Assert.IsFalse(await leaseDeleteFailCleaner.DeleteStateBlobIfConfiguredAsync(groupWithState));
                Assert.IsTrue(leaseReleased);

                var explicitGroup = new ScriptGroup
                {
                    TerraformStateStorageAccount = "st02",
                    TerraformStateContainerName = "container02",
                    TerraformStateKey = "proj/comp/key02.tfstate"
                };
                var customCleaner = new TerraformStateBlobCleaner(NullLogger.Instance, (sa, c, k, creds, ct) =>
                    Task.FromResult(new TerraformStateBlobCleanupResult(
                        sa == "st02" && c == "container02" && k == "proj/comp/key02.tfstate" && creds is null
                            ? TerraformStateBlobCleanupOutcome.Deleted
                            : TerraformStateBlobCleanupOutcome.Failed)));
                Assert.IsTrue(await customCleaner.DeleteStateBlobIfConfiguredAsync(explicitGroup));

                var mockLogger = Substitute.For<ILogger>();
                var throwingCleaner = new TerraformStateBlobCleaner(mockLogger, (_, _, _, _, _) =>
                    throw new InvalidOperationException("Storage unreachable"));
                Assert.IsFalse(await throwingCleaner.DeleteStateBlobIfConfiguredAsync(explicitGroup));
                mockLogger.Received().Log(
                    LogLevel.Warning,
                    Arg.Any<EventId>(),
                    Arg.Any<object>(),
                    Arg.Is<Exception>(ex => ex is InvalidOperationException && ex.Message.Contains("Storage unreachable")),
                    Arg.Any<Func<object, Exception?, string>>());
            }
            finally
            {
                TerraformStateBlobCleaner.DefaultAzCliExecutableResolver = originalAzResolver;
                TerraformStateBlobCleaner.RetryBaseDelay = originalRetryDelay;
            }
        }

        [TestMethod]
        public void HasRemainingResourcesInState_IgnoresDataSourcesAndEmptyManagedInstances_FailsClosedOtherwise()
        {
            const string dataOnlyState = """
                {
                  "version": 4,
                  "resources": [
                    {
                      "mode": "data",
                      "type": "azurerm_client_config",
                      "name": "current",
                      "instances": [{ "schema_version": 0, "attributes": { "tenant_id": "t1" } }]
                    }
                  ]
                }
                """;
            Assert.IsFalse(TerraformStateBlobCleaner.HasRemainingResourcesInState(dataOnlyState));

            const string managedEmptyInstancesState = """
                {
                  "version": 4,
                  "resources": [
                    {
                      "mode": "managed",
                      "type": "azurerm_resource_group",
                      "name": "rg",
                      "instances": []
                    }
                  ]
                }
                """;
            Assert.IsFalse(TerraformStateBlobCleaner.HasRemainingResourcesInState(managedEmptyInstancesState));

            const string managedWithInstanceState = """
                {
                  "version": 4,
                  "resources": [
                    {
                      "mode": "data",
                      "type": "azurerm_client_config",
                      "name": "current",
                      "instances": [{ "schema_version": 0 }]
                    },
                    {
                      "mode": "managed",
                      "type": "azurerm_resource_group",
                      "name": "rg",
                      "instances": [{ "schema_version": 0, "attributes": { "id": "/subscriptions/s1/resourceGroups/rg1" } }]
                    }
                  ]
                }
                """;
            Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState(managedWithInstanceState));

            const string missingModeWithInstanceState = """
                {
                  "version": 4,
                  "resources": [
                    {
                      "type": "azurerm_resource_group",
                      "name": "rg",
                      "instances": [{ "schema_version": 0 }]
                    }
                  ]
                }
                """;
            Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState(missingModeWithInstanceState));

            const string managedMissingInstancesState = """
                {
                  "version": 4,
                  "resources": [
                    {
                      "mode": "managed",
                      "type": "azurerm_resource_group",
                      "name": "rg"
                    }
                  ]
                }
                """;
            Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState(managedMissingInstancesState));

            const string missingModeWithEmptyInstancesState = """
                {
                  "version": 4,
                  "resources": [
                    {
                      "type": "azurerm_resource_group",
                      "name": "rg",
                      "instances": []
                    }
                  ]
                }
                """;
            Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState(missingModeWithEmptyInstancesState));

            const string unknownModeWithEmptyInstancesState = """
                {
                  "version": 4,
                  "resources": [
                    {
                      "mode": "ephemeral",
                      "type": "azurerm_key_vault_secret",
                      "name": "ephemeral_secret",
                      "instances": []
                    }
                  ]
                }
                """;
            Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState(unknownModeWithEmptyInstancesState));

            const string nonStringModeWithEmptyInstancesState = """
                {
                  "version": 4,
                  "resources": [
                    {
                      "mode": 123,
                      "type": "azurerm_resource_group",
                      "name": "rg",
                      "instances": []
                    }
                  ]
                }
                """;
            Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState(nonStringModeWithEmptyInstancesState));
        }

        [TestMethod]
        [DataRow(5)]
        [DataRow(0)]
        [DataRow(-1)]
        public async Task DeleteStateBlobAsync_UnsupportedStateVersion_FailsClosedAndDoesNotDelete(int unsupportedVersion)
        {
            var stateJson = $"{{\"version\":{unsupportedVersion},\"resources\":[]}}";
            Assert.IsTrue(TerraformStateBlobCleaner.HasRemainingResourcesInState(stateJson));

            var deleteCalled = false;
            var cleaner = new TerraformStateBlobCleaner(
                NullLogger.Instance,
                null,
                new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                {
                    if (req.Method == HttpMethod.Get)
                    {
                        var resp = new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(stateJson, Encoding.UTF8, "application/json")
                        };
                        resp.Headers.ETag = new EntityTagHeaderValue("\"0x8D1\"");
                        return Task.FromResult(resp);
                    }

                    if (req.Method == HttpMethod.Delete)
                    {
                        deleteCalled = true;
                    }

                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
                })),
                key => key == "ARM_ACCESS_TOKEN" ? "tok" : null);

            var result = await cleaner.DeleteStateBlobAsync("stvalid01", "tfstate", "proj/comp/env.tfstate");
            Assert.AreEqual(TerraformStateBlobCleanupOutcome.Failed, result.Outcome);
            Assert.IsFalse(result.BlobRemoved);
            Assert.IsFalse(deleteCalled);
        }
    }
}
