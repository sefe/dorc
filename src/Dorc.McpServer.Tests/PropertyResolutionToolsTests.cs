using Dorc.ApiModel;
using Dorc.McpServer.Tools;
using NSubstitute;

namespace Dorc.McpServer.Tests;

[TestClass]
public sealed class PropertyResolutionToolsTests
{
    [TestMethod]
    public async Task PropertyResolutionTools_CoversAllMethodsAndBranches()
    {
        var gateway = Substitute.For<IDorcApiGateway>();
        var allowGuard = new ProductionEnvironmentGuard(new DorcMcpOptions { ReadOnly = false, AllowProd = true });
        var roGuard = new ProductionEnvironmentGuard(new DorcMcpOptions { ReadOnly = true, AllowProd = false });

        Assert.ThrowsExactly<ArgumentNullException>(() => new PropertyResolutionTools(null!, allowGuard));
        Assert.ThrowsExactly<ArgumentNullException>(() => new PropertyResolutionTools(gateway, null!));

        var tools = new PropertyResolutionTools(gateway, allowGuard);
        var roTools = new PropertyResolutionTools(gateway, roGuard);

        gateway.GetAsync<List<PropertyApiModel>>("Properties", Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Success(new List<PropertyApiModel>()));
        Assert.IsTrue((await tools.ListPropertiesAsync()).Succeeded);

        gateway.GetAsync<PropertyApiModel>("Properties/id=AppTimeout", Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Success(new PropertyApiModel { Name = "AppTimeout", Secure = false }));
        Assert.IsTrue((await tools.GetPropertyAsync(" AppTimeout ")).Succeeded);

        // GetPropertyValuesAsync: no filters (validation error), both filters, failure
        var noFiltersResult = await tools.GetPropertyValuesAsync(null, null);
        Assert.IsFalse(noFiltersResult.Succeeded);
        StringAssert.Contains(noFiltersResult.Error!, "At least one of 'propertyName' or 'environmentName' must be provided");

        gateway.GetAsync<List<PropertyValueDto>>("PropertyValues?propertyName=P1&environmentName=DEV", Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Success(new List<PropertyValueDto>()));
        Assert.IsTrue((await tools.GetPropertyValuesAsync(" P1 ", " DEV ")).Succeeded);

        gateway.GetAsync<List<PropertyValueDto>>("PropertyValues?environmentName=DEV", Arg.Any<CancellationToken>())
            .Returns(new McpToolOutcome<List<PropertyValueDto>>(true, new List<PropertyValueDto>(), null, null));
        Assert.IsTrue((await tools.GetPropertyValuesAsync(null, "DEV")).Succeeded);

        gateway.GetAsync<List<PropertyValueDto>>("PropertyValues?propertyName=ERR", Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Failure<List<PropertyValueDto>>("fail", 500));
        Assert.IsFalse((await tools.GetPropertyValuesAsync("ERR", null)).Succeeded);

        // SearchPropertyValuesAsync: with and without filters, failure
        gateway.PutAsync<PagedDataOperators, GetScopedPropertyValuesResponseDto>(
                "RefDataSearchPropertyValues?page=1&limit=25",
                Arg.Any<PagedDataOperators>(),
                Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Success(new GetScopedPropertyValuesResponseDto { Items = [] }));
        Assert.IsTrue((await tools.SearchPropertyValuesAsync(1, 25, "Prop", "Scope")).Succeeded);
        Assert.IsTrue((await tools.SearchPropertyValuesAsync(1, 25, null, null)).Succeeded);

        gateway.PutAsync<PagedDataOperators, GetScopedPropertyValuesResponseDto>(
                "RefDataSearchPropertyValues?page=2&limit=10",
                Arg.Any<PagedDataOperators>(),
                Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Failure<GetScopedPropertyValuesResponseDto>("fail", 500));
        Assert.IsFalse((await tools.SearchPropertyValuesAsync(2, 10)).Succeeded);

        // GetPropertyScopeOptionsAsync: success and failure
        gateway.GetAsync<List<PropertyValueScopeOptionApiModel>>("PropertyValues/ScopeOptions?propertyValueScope=DEV", Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Success(new List<PropertyValueScopeOptionApiModel>()));
        Assert.IsTrue((await tools.GetPropertyScopeOptionsAsync("DEV")).Succeeded);

        gateway.GetAsync<List<PropertyValueScopeOptionApiModel>>("PropertyValues/ScopeOptions?propertyValueScope=ERR", Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Failure<List<PropertyValueScopeOptionApiModel>>("fail", 500));
        Assert.IsFalse((await tools.GetPropertyScopeOptionsAsync("ERR")).Succeeded);

        // SearchPropertyValuesAuditAsync: with filters, without filters, failure
        gateway.PutAsync<PagedDataOperators, GetPropertyValuesAuditListResponseDto>(
                "PropertyValuesAudit?page=1&limit=25&useAndLogic=true",
                Arg.Any<PagedDataOperators>(),
                Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Success(new GetPropertyValuesAuditListResponseDto { Items = [] }));
        Assert.IsTrue((await tools.SearchPropertyValuesAuditAsync(1, 25, "P", "E", "U")).Succeeded);
        Assert.IsTrue((await tools.SearchPropertyValuesAuditAsync(1, 25, null, null, null)).Succeeded);

        gateway.PutAsync<PagedDataOperators, GetPropertyValuesAuditListResponseDto>(
                "PropertyValuesAudit?page=2&limit=10&useAndLogic=true",
                Arg.Any<PagedDataOperators>(),
                Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Failure<GetPropertyValuesAuditListResponseDto>("fail", 500));
        Assert.IsFalse((await tools.SearchPropertyValuesAuditAsync(2, 10)).Succeeded);

        // Create / Update / Delete PropertyValueAsync validation and execution paths
        Assert.IsFalse((await tools.CreatePropertyValueAsync(" ", "v", "DEV")).Succeeded);
        Assert.IsFalse((await tools.UpdatePropertyValueAsync(10, "DbPassword", "v", "DEV")).Succeeded);
        Assert.IsFalse((await roTools.DeletePropertyValueAsync(10, "AppTimeout", "DEV")).Succeeded);

        gateway.GetAsync<PropertyApiModel>("Properties/id=MissingProp", Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Failure<PropertyApiModel>("not found", 404));
        Assert.IsFalse((await tools.CreatePropertyValueAsync("MissingProp", "v", "DEV")).Succeeded);

        gateway.GetAsync<PropertyApiModel>("Properties/id=NoStatusProp", Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Failure<PropertyApiModel>("net err", null));
        Assert.IsFalse((await tools.CreatePropertyValueAsync("NoStatusProp", "v", "DEV")).Succeeded);

        gateway.GetAsync<PropertyApiModel>("Properties/id=NullProp", Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Success<PropertyApiModel>(null!));
        Assert.IsFalse((await tools.CreatePropertyValueAsync("NullProp", "v", "DEV")).Succeeded);

        gateway.GetAsync<PropertyApiModel>("Properties/id=SecureFlagProp", Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Success(new PropertyApiModel { Name = "SecureFlagProp", Secure = true }));
        Assert.IsFalse((await tools.CreatePropertyValueAsync("SecureFlagProp", "v", "DEV")).Succeeded);

        gateway.PostAsync<List<PropertyValueDto>, List<Response>>(
                "PropertyValues",
                Arg.Any<List<PropertyValueDto>>(),
                Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Success(new List<Response>()));
        Assert.IsTrue((await tools.CreatePropertyValueAsync(" AppTimeout ", "30", " DEV ")).Succeeded);

        // Update/Delete ID verification failures (HTTP error, network error, null data, ID mismatch)
        gateway.GetAsync<List<PropertyValueDto>>("PropertyValues?propertyName=AppTimeout&environmentName=FAIL", Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Failure<List<PropertyValueDto>>("err", 500));
        Assert.IsFalse((await tools.UpdatePropertyValueAsync(10, "AppTimeout", "60", "FAIL")).Succeeded);

        gateway.GetAsync<List<PropertyValueDto>>("PropertyValues?propertyName=AppTimeout&environmentName=NETERR", Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Failure<List<PropertyValueDto>>("net", null));
        Assert.IsFalse((await tools.UpdatePropertyValueAsync(10, "AppTimeout", "60", "NETERR")).Succeeded);

        gateway.GetAsync<List<PropertyValueDto>>("PropertyValues?propertyName=AppTimeout&environmentName=NULLDATA", Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Success<List<PropertyValueDto>>(null!));
        Assert.IsFalse((await tools.DeletePropertyValueAsync(10, "AppTimeout", "NULLDATA")).Succeeded);

        gateway.GetAsync<List<PropertyValueDto>>("PropertyValues?propertyName=AppTimeout&environmentName=DEV", Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Success(new List<PropertyValueDto>
            {
                new() { Id = 10, PropertyValueFilter = "DEV", Property = new PropertyApiModel { Name = "AppTimeout" } }
            }));
        Assert.IsFalse((await tools.UpdatePropertyValueAsync(999, "AppTimeout", "60", "DEV")).Succeeded);
        Assert.IsFalse((await tools.DeletePropertyValueAsync(999, "AppTimeout", "DEV")).Succeeded);

        gateway.PutAsync<List<PropertyValueDto>, List<Response>>(
                "PropertyValues",
                Arg.Any<List<PropertyValueDto>>(),
                Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Success(new List<Response>()));
        Assert.IsTrue((await tools.UpdatePropertyValueAsync(10, " AppTimeout ", "60", " DEV ")).Succeeded);

        gateway.DeleteAsync<List<PropertyValueDto>, List<Response>>(
                "PropertyValues",
                Arg.Any<List<PropertyValueDto>>(),
                Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Success(new List<Response>()));
        Assert.IsTrue((await tools.DeletePropertyValueAsync(10, " AppTimeout ", " DEV ")).Succeeded);

        // Item-level API errors returned with HTTP 200 must surface as Succeeded=false
        gateway.PostAsync<List<PropertyValueDto>, List<Response>>(
                "PropertyValues",
                Arg.Any<List<PropertyValueDto>>(),
                Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Success(new List<Response>
            {
                new() { Status = "success" },
                new() { Status = "error: duplicate property value" }
            }));
        var createItemErr = await tools.CreatePropertyValueAsync("AppTimeout", "30", "DEV");
        Assert.IsFalse(createItemErr.Succeeded);
        StringAssert.Contains(createItemErr.Error!, "duplicate property value");

        gateway.PutAsync<List<PropertyValueDto>, List<Response>>(
                "PropertyValues",
                Arg.Any<List<PropertyValueDto>>(),
                Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Success(new List<Response>
            {
                new() { Status = "" }
            }));
        var updateItemErr = await tools.UpdatePropertyValueAsync(10, "AppTimeout", "60", "DEV");
        Assert.IsFalse(updateItemErr.Succeeded);
        StringAssert.Contains(updateItemErr.Error!, "unknown item error");

        gateway.DeleteAsync<List<PropertyValueDto>, List<Response>>(
                "PropertyValues",
                Arg.Any<List<PropertyValueDto>>(),
                Arg.Any<CancellationToken>())
            .Returns(McpToolOutcome.Failure<List<Response>>("HTTP 500", 500));
        var deleteHttpErr = await tools.DeletePropertyValueAsync(10, "AppTimeout", "DEV");
        Assert.IsFalse(deleteHttpErr.Succeeded);
        Assert.AreEqual(500, deleteHttpErr.HttpStatusCode);
    }
}
