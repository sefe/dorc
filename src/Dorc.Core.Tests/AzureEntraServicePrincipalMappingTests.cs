using Dorc.Core;
using Microsoft.Graph.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dorc.Core.Tests;

[TestClass]
public class AzureEntraServicePrincipalMappingTests
{
    [TestMethod]
    public void MapServicePrincipal_UsesTenantObjectIdAsPidAndAppIdAsUsername()
    {
        var mapped = AzureEntraSearcher.MapServicePrincipal(new ServicePrincipal
        {
            Id = "tenant-service-principal-object-id",
            AppId = "application-client-id",
            DisplayName = "Deployment app"
        });

        Assert.AreEqual("tenant-service-principal-object-id", mapped.Pid);
        Assert.AreEqual("application-client-id", mapped.Username);
        Assert.AreEqual("Deployment app", mapped.DisplayName);
        Assert.IsFalse(mapped.IsGroup);
        Assert.AreEqual(string.Empty, mapped.Email);
    }

    [TestMethod]
    public void AwaitGraphRequest_PropagatesFaultWithoutAggregateException()
    {
        var graphError = new Microsoft.Kiota.Abstractions.ApiException
        {
            ResponseStatusCode = 404
        };
        var failedRequest = Task.FromException<Microsoft.Graph.Models.User>(graphError);

        var thrown = Assert.ThrowsExactly<Microsoft.Kiota.Abstractions.ApiException>(
            () => AzureEntraSearcher.AwaitGraphRequest(failedRequest));

        Assert.AreSame(graphError, thrown);
        Assert.AreEqual(404, thrown.ResponseStatusCode);
    }

    [TestMethod]
    public void BuildServicePrincipalSearchFilter_IncludesExactObjectAndApplicationIdsForGuids()
    {
        var id = Guid.NewGuid();

        var filter = AzureEntraSearcher.BuildServicePrincipalSearchFilter(id.ToString());

        StringAssert.Contains(filter, $"id eq '{id:D}'");
        StringAssert.Contains(filter, $"appId eq '{id:D}'");
        StringAssert.Contains(filter, $"startsWith(displayName,'{id:D}')");
    }

    [TestMethod]
    public void BuildServicePrincipalSearchFilter_DoesNotTreatNonGuidSearchAsAnId()
    {
        var filter = AzureEntraSearcher.BuildServicePrincipalSearchFilter("deploy");

        StringAssert.Contains(filter, "startsWith(displayName,'deploy')");
        Assert.IsFalse(filter.Contains("id eq", StringComparison.Ordinal));
        Assert.IsFalse(filter.Contains("appId eq", StringComparison.Ordinal));
    }

    [TestMethod]
    public void BuildServicePrincipalSearchFilter_EscapesApostropheOnlyOnce()
    {
        var filter = AzureEntraSearcher.BuildServicePrincipalSearchFilter("O'Brien");

        StringAssert.Contains(filter, "startsWith(displayName,'O''Brien')");
        Assert.IsFalse(filter.Contains("O''''Brien", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ResolveDirectoryObjectById_FallsThroughUserAndGroup404ToServicePrincipal()
    {
        var servicePrincipal = new ServicePrincipal
        {
            Id = "tenant-service-principal-object-id",
            AppId = "application-client-id",
            DisplayName = "Deployment app"
        };

        var mapped = AzureEntraSearcher.ResolveDirectoryObjectById(
            "tenant-service-principal-object-id",
            () => throw CreateNotFound(),
            () => throw CreateNotFound(),
            () => servicePrincipal,
            NullLogger<AzureEntraSearcher>.Instance);

        Assert.AreEqual("tenant-service-principal-object-id", mapped.Pid);
        Assert.AreEqual("application-client-id", mapped.Username);
    }

    private static Microsoft.Kiota.Abstractions.ApiException CreateNotFound()
    {
        return new Microsoft.Kiota.Abstractions.ApiException { ResponseStatusCode = 404 };
    }
}
