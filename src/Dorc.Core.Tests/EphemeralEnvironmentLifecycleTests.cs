using System.Data;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Claims;
using System.Security.Principal;
using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using Dorc.PersistentData;
using Dorc.PersistentData.Contexts;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Environment = Dorc.PersistentData.Model.Environment;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class EphemeralEnvironmentLifecycleTests
    {
        private static DeploymentContext CreateContextWithoutEnsureCreated()
        {
            typeof(DeploymentContext)
                .GetField("_ensuredCreated", BindingFlags.NonPublic | BindingFlags.Static)!
                .SetValue(null, true);
            return new DeploymentContext("Server=model-test-only;Database=none;Integrated Security=true;TrustServerCertificate=true");
        }

        private sealed class InMemoryQueryProvider : IQueryProvider
        {
            private readonly IQueryProvider _inner;
            private readonly Func<Expression> _rootExpression;

            public InMemoryQueryProvider(IQueryProvider inner, Func<Expression> rootExpression)
            {
                _inner = inner;
                _rootExpression = rootExpression;
            }

            public IQueryable CreateQuery(Expression expression) =>
                _inner.CreateQuery(Rewrite(expression));

            public IQueryable<TElement> CreateQuery<TElement>(Expression expression) =>
                new InMemoryQueryable<TElement>(_inner.CreateQuery<TElement>(Rewrite(expression)), this);

            public object? Execute(Expression expression) =>
                _inner.Execute(Rewrite(expression));

            public TResult Execute<TResult>(Expression expression)
            {
                if (expression is MethodCallExpression { Method.Name: "ExecuteUpdate" } mce && mce.Arguments.Count >= 2)
                {
                    var source = _inner.CreateQuery(Rewrite(mce.Arguments[0]));
                    var items = source.Cast<object>().ToList();
                    ApplySetPropertyCalls(items, mce.Arguments[1]);
                    return (TResult)(object)items.Count;
                }

                return _inner.Execute<TResult>(Rewrite(expression));
            }

            private static void ApplySetPropertyCalls(List<object> items, Expression settersExpression)
            {
                var body = (settersExpression as UnaryExpression)?.Operand as LambdaExpression
                    ?? settersExpression as LambdaExpression;
                if (body == null)
                    return;

                var calls = new List<MethodCallExpression>();
                var current = body.Body;
                while (current is MethodCallExpression call && call.Method.Name == "SetProperty")
                {
                    calls.Add(call);
                    current = call.Object;
                }
                calls.Reverse();

                foreach (var item in items)
                {
                    foreach (var call in calls)
                    {
                        var propLambda = UnwrapLambda(call.Arguments[0]);
                        if (propLambda?.Body is MemberExpression { Member: PropertyInfo propInfo })
                        {
                            var valLambda = UnwrapLambda(call.Arguments[1]);
                            object? newVal = valLambda != null
                                ? valLambda.Compile().DynamicInvoke(valLambda.Parameters.Count == 1 ? new[] { item } : Array.Empty<object>())
                                : Expression.Lambda(call.Arguments[1]).Compile().DynamicInvoke();
                            propInfo.SetValue(item, newVal);
                        }
                    }
                }
            }

            private static LambdaExpression? UnwrapLambda(Expression expr) =>
                expr switch
                {
                    UnaryExpression { Operand: LambdaExpression l } => l,
                    LambdaExpression l => l,
                    _ => null
                };

            private Expression Rewrite(Expression expression) =>
                new CollateAndIncludeVisitor(_rootExpression).Visit(expression);

            private sealed class CollateAndIncludeVisitor : ExpressionVisitor
            {
                private readonly Func<Expression> _rootExpression;

                public CollateAndIncludeVisitor(Func<Expression> rootExpression)
                {
                    _rootExpression = rootExpression;
                }

                protected override Expression VisitExtension(Expression node)
                {
                    if (node.GetType().Name.Contains("QueryRootExpression", StringComparison.Ordinal))
                    {
                        return _rootExpression();
                    }

                    return base.VisitExtension(node);
                }

                protected override Expression VisitMethodCall(MethodCallExpression node)
                {
                    if (node.Method.Name == nameof(RelationalDbFunctionsExtensions.Collate) && node.Arguments.Count >= 2)
                    {
                        var operand = Visit(node.Arguments[1]);
                        var coalesce = Expression.Coalesce(operand, Expression.Constant(string.Empty));
                        return Expression.Call(coalesce, typeof(string).GetMethod(nameof(string.ToLowerInvariant), Type.EmptyTypes)!);
                    }

                    if (node.Method.Name is "Include" or "ThenInclude" or "AsNoTracking" or "FromSqlRaw" or "FromSqlOnQueryable" && node.Arguments.Count >= 1)
                    {
                        return Visit(node.Arguments[0]);
                    }

                    return base.VisitMethodCall(node);
                }
            }
        }

        private sealed class InMemoryQueryable<T> : IOrderedQueryable<T>
        {
            private readonly IQueryable<T> _inner;
            private readonly Expression? _expressionOverride;
            public InMemoryQueryable(IQueryable<T> inner, IQueryProvider provider, Expression? expressionOverride = null)
            {
                _inner = inner;
                Provider = provider;
                _expressionOverride = expressionOverride;
            }

            public Type ElementType => _inner.ElementType;
            public Expression Expression => _expressionOverride ?? _inner.Expression;
            public IQueryProvider Provider { get; }
            public IEnumerator<T> GetEnumerator() => _inner.GetEnumerator();
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _inner.GetEnumerator();
        }

        private static DbSet<T> CreateMockDbSet<T>(List<T> data, Action<T>? onAdd = null, Expression? expressionOverride = null) where T : class
        {
            var rawQueryable = data.AsQueryable();
            var provider = new InMemoryQueryProvider(rawQueryable.Provider, () => data.AsQueryable().Expression);
            var queryable = new InMemoryQueryable<T>(rawQueryable, provider, expressionOverride);

            var dbSet = Substitute.For<DbSet<T>, IQueryable<T>, IOrderedQueryable<T>>();
            dbSet.AsQueryable().Returns(queryable);
            ((IQueryable<T>)dbSet).Provider.Returns(queryable.Provider);
            ((IQueryable<T>)dbSet).Expression.Returns(_ => expressionOverride ?? data.AsQueryable().Expression);
            ((IQueryable<T>)dbSet).ElementType.Returns(queryable.ElementType);
            ((IQueryable<T>)dbSet).GetEnumerator().Returns(_ => data.GetEnumerator());
            dbSet.When(d => d.Add(Arg.Any<T>())).Do(c =>
            {
                var item = c.Arg<T>();
                onAdd?.Invoke(item);
                data.Add(item);
            });
            dbSet.When(d => d.Remove(Arg.Any<T>())).Do(c => data.Remove(c.Arg<T>()));
            dbSet.When(d => d.RemoveRange(Arg.Any<IEnumerable<T>>())).Do(c =>
            {
                foreach (var item in c.Arg<IEnumerable<T>>().ToList())
                    data.Remove(item);
            });
            return dbSet;
        }

        private sealed class TestDatabaseFacade : DatabaseFacade, IInfrastructure<IServiceProvider>
        {
            private readonly IServiceProvider _serviceProvider;

            public TestDatabaseFacade(DbContext context) : base(context)
            {
                var tx = Substitute.For<IDbContextTransaction>();
                var txManager = Substitute.For<IRelationalTransactionManager>();
                txManager.BeginTransaction().Returns(tx);
                txManager.BeginTransaction(Arg.Any<IsolationLevel>()).Returns(tx);

                var relationalConn = Substitute.For<IRelationalConnection>();
                var relCmd = Substitute.For<IRelationalCommand>();
                var rawSqlBuilder = Substitute.For<IRawSqlCommandBuilder>();
                var model = Substitute.For<Microsoft.EntityFrameworkCore.Metadata.IModel>();
                var rawSqlCmd = new RawSqlCommand(relCmd, new Dictionary<string, object?>());
                rawSqlBuilder.Build(
                    Arg.Any<string>(),
                    Arg.Any<IEnumerable<object>>(),
                    Arg.Any<Microsoft.EntityFrameworkCore.Metadata.IModel>())
                    .Returns(rawSqlCmd);
                var concurrencyDetector = Substitute.For<IConcurrencyDetector>();

                var deps = Substitute.For<IRelationalDatabaseFacadeDependencies>();
                deps.TransactionManager.Returns(txManager);
                deps.RelationalConnection.Returns(relationalConn);
                deps.RawSqlCommandBuilder.Returns(rawSqlBuilder);
                deps.ConcurrencyDetector.Returns(concurrencyDetector);

                var sp = Substitute.For<IServiceProvider>();
                sp.GetService(typeof(IDbContextTransactionManager)).Returns(txManager);
                sp.GetService(typeof(IRelationalTransactionManager)).Returns(txManager);
                sp.GetService(typeof(IRelationalConnection)).Returns(relationalConn);
                sp.GetService(typeof(Microsoft.EntityFrameworkCore.Metadata.IModel)).Returns(model);

                typeof(DatabaseFacade)
                    .GetField("_dependencies", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?.SetValue(this, deps);

                _serviceProvider = sp;
            }

            public override IExecutionStrategy CreateExecutionStrategy() => new PassthroughExecutionStrategy();

            IServiceProvider IInfrastructure<IServiceProvider>.Instance => _serviceProvider;
        }

        private sealed class PassthroughExecutionStrategy : IExecutionStrategy
        {
            public bool RetriesOnFailure => false;

            public void Execute<TState>(TState state, Action<TState> operation, Func<TState, ExecutionResult<object>>? verifySucceeded) =>
                operation(state);

            public TResult Execute<TState, TResult>(
                TState state,
                Func<DbContext, TState, TResult> operation,
                Func<DbContext, TState, ExecutionResult<TResult>>? verifySucceeded) =>
                operation(null!, state);

            public Task<TResult> ExecuteAsync<TState, TResult>(
                TState state,
                Func<DbContext, TState, CancellationToken, Task<TResult>> operation,
                Func<DbContext, TState, CancellationToken, Task<ExecutionResult<TResult>>>? verifySucceeded,
                CancellationToken cancellationToken = default) =>
                operation(null!, state, cancellationToken);
        }

        [TestMethod]
        public void DeploymentContext_Model_MapsEnvironmentTemplateAndEphemeralColumns()
        {
            using var context = CreateContextWithoutEnsureCreated();
            var model = context.Model;

            var templateEntity = model.FindEntityType(typeof(EnvironmentTemplate));
            Assert.IsNotNull(templateEntity);
            Assert.AreEqual("EnvironmentTemplate", templateEntity.GetTableName());
            Assert.AreEqual("deploy", templateEntity.GetSchema());
            Assert.IsNotNull(templateEntity.FindProperty(nameof(EnvironmentTemplate.TeardownComponentIdsJson)));

            var envEntity = model.FindEntityType(typeof(Environment));
            Assert.IsNotNull(envEntity);
            Assert.IsNotNull(envEntity.FindProperty(nameof(Environment.IsEphemeral)));
            Assert.IsNotNull(envEntity.FindProperty(nameof(Environment.EnvironmentTier)));
            Assert.IsNotNull(envEntity.FindProperty(nameof(Environment.TemplateId)));
            Assert.IsNotNull(envEntity.FindProperty(nameof(Environment.ExpiresAtUtc)));
            Assert.IsNotNull(envEntity.FindProperty(nameof(Environment.EphemeralState)));

            var receiptEntity = model.FindEntityType(typeof(TerraformDeploymentReceipt));
            Assert.IsNotNull(receiptEntity);
            Assert.IsNotNull(receiptEntity.FindProperty(nameof(TerraformDeploymentReceipt.Operation)));
        }

        [TestMethod]
        public void EphemeralEnvironmentModels_And_Entities_RoundTripAllProperties()
        {
            foreach (var state in EphemeralEnvironmentStates.All)
            {
                Assert.IsTrue(EphemeralEnvironmentStates.IsValid(state));
            }
            Assert.IsFalse(EphemeralEnvironmentStates.IsValid("Unknown"));
            Assert.IsFalse(EphemeralEnvironmentStates.IsValid(""));

            var approval = new TerraformPlanApproval();
            Assert.IsNull(approval.ConfirmedBy);
            approval.ConfirmedBy = TerraformPlanApproval.EphemeralAutoApproveActor;
            Assert.AreEqual("system:ephemeral-auto-approve", approval.ApprovedBy);
            Assert.AreEqual("system:ephemeral-auto-approve", approval.ConfirmedBy);

            var receiptModel = new TerraformDeploymentReceiptApiModel { Operation = "Destroy" };
            Assert.AreEqual("Destroy", receiptModel.Operation);
            var receiptEntity = new TerraformDeploymentReceipt { Operation = "Destroy" };
            Assert.AreEqual("Destroy", receiptEntity.Operation);

            var templateEntity = new EnvironmentTemplate
            {
                Id = 1,
                ProjectId = 2,
                Name = "PR",
                Description = "Desc",
                DefaultTier = "ephemeral",
                BaseEnvironmentId = 3,
                DefaultTtlMinutes = 120,
                MaxTtlMinutes = 480,
                ProvisionComponentIdsJson = "[1,2]",
                ValidationComponentIdsJson = "[3]",
                TierParameterOverridesJson = "{\"a\":\"b\"}",
                CreatedBy = "user",
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
                Project = new Project { Id = 2, Name = "P" },
                BaseEnvironment = new Environment { Id = 3, Name = "E" },
                Environments = new List<Environment>()
            };
            Assert.AreEqual("PR", templateEntity.Name);
            Assert.AreEqual(0, templateEntity.Environments.Count);
            var envWithTemplate = new Environment { Template = templateEntity };
            Assert.AreSame(templateEntity, envWithTemplate.Template);

            var provReq = new EphemeralEnvironmentProvisionRequestApiModel
            {
                ProjectId = 1,
                TemplateId = 2,
                EnvironmentName = "eph-1",
                EnvironmentTier = "ephemeral",
                TtlMinutes = 60,
                BaseEnvironmentId = 3,
                ParameterOverrides = new Dictionary<string, string> { ["k"] = "v" },
                RunValidationComponents = true,
                BuildNum = "20260417.1",
                BuildUrl = "https://dev.azure.com/org/proj/_build/results?buildId=99"
            };
            Assert.AreEqual("eph-1", provReq.EnvironmentName);
            Assert.IsTrue(provReq.RunValidationComponents);
            Assert.AreEqual(1, provReq.ProjectId);
            Assert.AreEqual(2, provReq.TemplateId);
            Assert.AreEqual("ephemeral", provReq.EnvironmentTier);
            Assert.AreEqual(60, provReq.TtlMinutes);
            Assert.AreEqual(3, provReq.BaseEnvironmentId);
            Assert.AreEqual("v", provReq.ParameterOverrides["k"]);
            Assert.AreEqual("20260417.1", provReq.BuildNum);
            Assert.AreEqual("https://dev.azure.com/org/proj/_build/results?buildId=99", provReq.BuildUrl);

            Assert.IsFalse(TerraformDestroyOperationConstants.IsReservedLifecycleProperty(null!));
            Assert.IsFalse(TerraformDestroyOperationConstants.IsReservedLifecycleProperty("   "));
            Assert.IsFalse(TerraformDestroyOperationConstants.IsReservedLifecycleProperty("RegularProperty"));
            foreach (var reserved in TerraformDestroyOperationConstants.ReservedLifecycleProperties)
            {
                Assert.IsTrue(TerraformDestroyOperationConstants.IsReservedLifecycleProperty(reserved));
                Assert.IsTrue(TerraformDestroyOperationConstants.IsReservedLifecycleProperty("  " + reserved.ToUpperInvariant() + "  "));
            }

            var provResp = new EphemeralEnvironmentProvisionResponseApiModel
            {
                Environment = new EnvironmentApiModel { EnvironmentName = "eph-1" },
                ProvisionRequestIds = new List<int> { 10 },
                ValidationRequestIds = new List<int> { 11 },
                SeededComponentInputs = new Dictionary<string, Dictionary<string, string>>
                {
                    ["c1"] = new() { ["p"] = "v" }
                }
            };
            Assert.AreEqual("eph-1", provResp.Environment.EnvironmentName);
            Assert.AreEqual(10, provResp.ProvisionRequestIds[0]);
            Assert.AreEqual(11, provResp.ValidationRequestIds[0]);
            Assert.AreEqual("v", provResp.SeededComponentInputs["c1"]["p"]);

            var tdReq = new EphemeralEnvironmentTeardownRequestApiModel
            {
                Reason = "PR merged",
                ForceDeleteMetadataOnNoComponents = true
            };
            Assert.AreEqual("PR merged", tdReq.Reason);
            Assert.IsTrue(tdReq.ForceDeleteMetadataOnNoComponents);

            var tdResp = new EphemeralEnvironmentTeardownResponseApiModel
            {
                EnvironmentName = "eph-1",
                EphemeralState = EphemeralEnvironmentStates.TearingDown,
                CancelledRequestIds = new List<int> { 5 },
                DestroyRequestId = 6,
                EnvironmentDeleted = true
            };
            Assert.AreEqual("eph-1", tdResp.EnvironmentName);
            Assert.AreEqual(EphemeralEnvironmentStates.TearingDown, tdResp.EphemeralState);
            Assert.AreEqual(5, tdResp.CancelledRequestIds[0]);
            Assert.AreEqual(6, tdResp.DestroyRequestId);
            Assert.IsTrue(tdResp.EnvironmentDeleted);

            var ttlReq = new EphemeralEnvironmentExtendTtlRequestApiModel
            {
                AdditionalMinutes = 30,
                NewExpiresAtUtc = DateTime.UtcNow.AddMinutes(30)
            };
            Assert.AreEqual(30, ttlReq.AdditionalMinutes);
            Assert.IsNotNull(ttlReq.NewExpiresAtUtc);

            var previewReq = new EphemeralEnvironmentTierPreviewRequestApiModel
            {
                ProjectId = 1,
                TemplateId = 2,
                EnvironmentName = "eph-1",
                EnvironmentTier = "ephemeral",
                BaseEnvironmentId = 3,
                ParameterOverrides = new Dictionary<string, string> { ["x"] = "y" }
            };
            Assert.AreEqual("eph-1", previewReq.EnvironmentName);
            Assert.AreEqual(1, previewReq.ProjectId);
            Assert.AreEqual(2, previewReq.TemplateId);
            Assert.AreEqual("ephemeral", previewReq.EnvironmentTier);
            Assert.AreEqual(3, previewReq.BaseEnvironmentId);
            Assert.AreEqual("y", previewReq.ParameterOverrides["x"]);

            var compPreview = new EphemeralComponentParameterPreviewApiModel
            {
                ComponentId = 9,
                ComponentName = "Infra-Postgres",
                TemplateName = "postgresql-database",
                IsSharedService = true,
                ResolvedParameters = new Dictionary<string, string> { ["create_service"] = "false" },
                ForcedInvariants = new Dictionary<string, string> { ["termination_protection"] = "false" }
            };
            var previewResp = new EphemeralEnvironmentTierPreviewResponseApiModel
            {
                EnvironmentTier = "ephemeral",
                IsEphemeral = true,
                ComponentPreviews = new List<EphemeralComponentParameterPreviewApiModel> { compPreview }
            };
            Assert.IsTrue(previewResp.IsEphemeral);
            Assert.AreEqual("ephemeral", previewResp.EnvironmentTier);
            Assert.AreEqual(9, previewResp.ComponentPreviews[0].ComponentId);
            Assert.AreEqual("Infra-Postgres", previewResp.ComponentPreviews[0].ComponentName);
            Assert.AreEqual("postgresql-database", previewResp.ComponentPreviews[0].TemplateName);
            Assert.IsTrue(previewResp.ComponentPreviews[0].IsSharedService);
            Assert.AreEqual("false", previewResp.ComponentPreviews[0].ResolvedParameters["create_service"]);
            Assert.AreEqual("false", previewResp.ComponentPreviews[0].ForcedInvariants["termination_protection"]);
        }

        [TestMethod]
        public void EnvironmentTemplatesPersistentSource_CrudAndValidation_CoversAllBranches()
        {
            var projects = new List<Project>
            {
                new() { Id = 1, Name = "Traveler" }
            };
            var environments = new List<Environment>
            {
                new() { Id = 10, Name = "Traveler DV 01", IsProd = false },
                new() { Id = 11, Name = "Traveler PR 01", IsProd = true },
                new() { Id = 12, Name = "Eph Child", TemplateId = 1 }
            };
            var templates = new List<EnvironmentTemplate>();
            var nextId = 1;

            var projectsSet = CreateMockDbSet(projects);
            var environmentsSet = CreateMockDbSet(environments);
            var templatesSet = CreateMockDbSet(templates, t =>
            {
                if (t.Id == 0) t.Id = nextId++;
            });
            var context = Substitute.For<IDeploymentContext>();
            context.Projects.Returns(projectsSet);
            context.Environments.Returns(environmentsSet);
            context.EnvironmentTemplates.Returns(templatesSet);

            var factory = Substitute.For<IDeploymentContextFactory>();
            factory.GetContext().Returns(_ => context);

            var sut = new EnvironmentTemplatesPersistentSource(factory);

            // Validation failures
            Assert.Throws<ArgumentNullException>(() => sut.CreateTemplate(null!, "user"));
            Assert.Throws<ArgumentException>(() => sut.CreateTemplate(new EnvironmentTemplateApiModel { Name = "" }, "user"));
            Assert.Throws<ArgumentException>(() => sut.CreateTemplate(new EnvironmentTemplateApiModel { Name = "T", ProjectId = 0 }, "user"));
            Assert.Throws<ArgumentException>(() => sut.CreateTemplate(new EnvironmentTemplateApiModel { Name = "T", ProjectId = 999 }, "user"));
            Assert.Throws<ArgumentException>(() => sut.CreateTemplate(new EnvironmentTemplateApiModel { Name = "T", ProjectId = 1, DefaultTtlMinutes = 0 }, "user"));
            Assert.Throws<ArgumentException>(() => sut.CreateTemplate(new EnvironmentTemplateApiModel { Name = "T", ProjectId = 1, DefaultTtlMinutes = 100, MaxTtlMinutes = 50 }, "user"));
            Assert.Throws<ArgumentException>(() => sut.CreateTemplate(new EnvironmentTemplateApiModel { Name = "T", ProjectId = 1, DefaultTtlMinutes = 100, MaxTtlMinutes = 10081 }, "user"));
            Assert.Throws<ArgumentException>(() => sut.CreateTemplate(new EnvironmentTemplateApiModel { Name = "T", ProjectId = 1, DefaultTier = "prod" }, "user"));
            Assert.Throws<ArgumentException>(() => sut.CreateTemplate(new EnvironmentTemplateApiModel { Name = "T", ProjectId = 1, DefaultTier = "prd" }, "user"));
            Assert.Throws<ArgumentException>(() => sut.CreateTemplate(new EnvironmentTemplateApiModel { Name = "T", ProjectId = 1, DefaultTier = "live" }, "user"));
            Assert.Throws<ArgumentException>(() => sut.CreateTemplate(new EnvironmentTemplateApiModel { Name = "T", ProjectId = 1, BaseEnvironmentId = 999 }, "user"));
            Assert.Throws<ArgumentException>(() => sut.CreateTemplate(new EnvironmentTemplateApiModel { Name = "T", ProjectId = 1, BaseEnvironmentId = 11 }, "user"));
            Assert.Throws<ArgumentException>(() => sut.CreateTemplate(new EnvironmentTemplateApiModel { Name = "T", ProjectId = 1, TierParameterOverridesJson = "{not-json" }, "user"));
            Assert.Throws<ArgumentException>(() => sut.CreateTemplate(new EnvironmentTemplateApiModel { Name = "T", ProjectId = 1, TierParameterOverridesJson = "[1,2,3]" }, "user"));

            // Create valid template (with blank DefaultTier and blank username so fallback CreatedBy is used)
            var created = sut.CreateTemplate(new EnvironmentTemplateApiModel
            {
                ProjectId = 1,
                Name = "  PR Smoke  ",
                Description = "Smoke template",
                DefaultTier = "  ",
                BaseEnvironmentId = 10,
                DefaultTtlMinutes = 120,
                MaxTtlMinutes = 480,
                ProvisionComponentIds = new List<int> { 101, 102 },
                ValidationComponentIds = new List<int>(),
                TierParameterOverridesJson = "{\"plan\":\"startup-4\"}",
                CreatedBy = "model-creator"
            }, "");

            Assert.AreEqual(1, created.Id);
            Assert.AreEqual("PR Smoke", created.Name);
            Assert.AreEqual("ephemeral", created.DefaultTier);
            Assert.AreEqual("Traveler", created.ProjectName);
            Assert.AreEqual("Traveler DV 01", created.BaseEnvironmentName);
            Assert.AreEqual("model-creator", created.CreatedBy);
            CollectionAssert.AreEqual(new[] { 101, 102 }, created.ProvisionComponentIds.ToArray());
            Assert.AreEqual(0, created.ValidationComponentIds.Count);

            // Duplicate name rejected
            Assert.Throws<ArgumentException>(() => sut.CreateTemplate(new EnvironmentTemplateApiModel
            {
                ProjectId = 1,
                Name = "pr smoke"
            }, "user"));

            // GetTemplateById / GetTemplateByName / GetTemplatesForProject
            Assert.IsNull(sut.GetTemplateById(999));
            Assert.IsNotNull(sut.GetTemplateById(1));
            Assert.IsNull(sut.GetTemplateByName(1, ""));
            Assert.IsNull(sut.GetTemplateByName(1, "non-existent"));
            Assert.IsNotNull(sut.GetTemplateByName(1, "pr smoke"));
            Assert.AreEqual(1, sut.GetTemplatesForProject(1).Count());

            // UpdateTemplate
            Assert.Throws<ArgumentNullException>(() => sut.UpdateTemplate(null!, "user"));
            Assert.Throws<ArgumentException>(() => sut.UpdateTemplate(new EnvironmentTemplateApiModel { Id = 999, Name = "X" }, "user"));

            // Also test corrupted JSON in DeserializeComponentIds and populated navigation properties
            templates[0].ProvisionComponentIdsJson = "not-valid-json";
            templates[0].ValidationComponentIdsJson = "null";
            templates[0].Project = projects[0];
            templates[0].BaseEnvironment = environments[0];
            var corruptEx = Assert.Throws<InvalidDataException>(() => sut.GetTemplateById(1));
            StringAssert.Contains(corruptEx.Message, "1");
            StringAssert.Contains(corruptEx.Message, "PR Smoke");

            templates[0].ProvisionComponentIdsJson = "";
            var loadedWithEmptyJson = sut.GetTemplateById(1)!;
            Assert.AreEqual(0, loadedWithEmptyJson.ProvisionComponentIds.Count);
            Assert.AreEqual(0, loadedWithEmptyJson.ValidationComponentIds.Count);

            // Missing project / base environment navigation fallback without null-forgiving crash
            templates[0].Project = null!;
            templates[0].BaseEnvironment = null!;
            templates[0].ProjectId = 9999;
            templates[0].BaseEnvironmentId = 9999;
            var loadedWithMissingRefs = sut.GetTemplateById(1)!;
            Assert.AreEqual(string.Empty, loadedWithMissingRefs.ProjectName);
            Assert.IsNull(loadedWithMissingRefs.BaseEnvironmentName);
            templates[0].ProjectId = 1;
            templates[0].BaseEnvironmentId = 10;

            var updated = sut.UpdateTemplate(new EnvironmentTemplateApiModel
            {
                Id = 1,
                ProjectId = 0, // falls back to entity.ProjectId
                Name = "PR Integration",
                DefaultTier = "DV",
                BaseEnvironmentId = null,
                DefaultTtlMinutes = 180,
                MaxTtlMinutes = 600,
                ProvisionComponentIds = null!,
                ValidationComponentIds = new List<int> { 201 }
            }, "editor");
            Assert.AreEqual("PR Integration", updated.Name);
            Assert.AreEqual("dv", updated.DefaultTier);
            Assert.IsNull(updated.BaseEnvironmentId);
            CollectionAssert.AreEqual(new[] { 201 }, updated.ValidationComponentIds.ToArray());

            // Create second template with explicit username
            var second = sut.CreateTemplate(new EnvironmentTemplateApiModel
            {
                ProjectId = 1,
                Name = "Second",
                CreatedBy = "ignored"
            }, "explicit-user");
            Assert.AreEqual("explicit-user", second.CreatedBy);

            // DeleteTemplate (without DatabaseFacade and with DatabaseFacade transaction)
            Assert.IsFalse(sut.DeleteTemplate(999));
            var activeEph = new Environment { Id = 13, Name = "Eph Active", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Ready, TemplateId = 1 };
            environments.Add(activeEph);
            Assert.Throws<InvalidOperationException>(() => sut.DeleteTemplate(1));
            activeEph.EphemeralState = EphemeralEnvironmentStates.TornDown;
            Assert.IsTrue(sut.DeleteTemplate(1));
            Assert.IsNull(environments.Single(e => e.Id == 12).TemplateId);
            Assert.IsNull(activeEph.TemplateId);

            using var txDummyContext = CreateContextWithoutEnsureCreated();
            var txFacade = new TestDatabaseFacade(txDummyContext);
            context.ChangeTracker.Returns(txDummyContext.ChangeTracker);
            context.Database.Returns(txFacade);
            Assert.IsFalse(sut.DeleteTemplate(999));
            Assert.IsTrue(sut.DeleteTemplate(second.Id));
        }

        [TestMethod]
        public void EnvironmentsPersistentSource_EphemeralLifecycleMethods_CoverAllBranches()
        {
            var project = new Project { Id = 5, Name = "Traveler" };
            var parentEnv = new Environment { Id = 1, Name = "Traveler DV 01", IsEphemeral = false };
            var childEnv = new Environment { Id = 2, Name = "Child", IsEphemeral = false };
            var nowUtc = DateTime.UtcNow;

            var environments = new List<Environment>
            {
                parentEnv,
                childEnv,
                new()
                {
                    Id = 100,
                    Name = "eph-active",
                    IsEphemeral = true,
                    EnvironmentTier = "ephemeral",
                    TemplateId = 1,
                    ExpiresAtUtc = nowUtc.AddMinutes(-5),
                    EphemeralState = EphemeralEnvironmentStates.Ready,
                    ParentId = 1,
                    ParentEnvironment = parentEnv,
                    ChildEnvironments = new List<Environment> { childEnv },
                    Projects = new List<Project> { project }
                },
                new()
                {
                    Id = 101,
                    Name = "eph-tearing-down",
                    IsEphemeral = true,
                    EnvironmentTier = "ephemeral",
                    ExpiresAtUtc = nowUtc.AddMinutes(-10),
                    EphemeralState = EphemeralEnvironmentStates.TearingDown,
                    Projects = new List<Project>()
                }
            };

            var environmentsSet = CreateMockDbSet(environments);
            var catalogInputs = new List<CatalogEnvironmentInputs>
            {
                new() { EnvironmentId = 102, ComponentId = 10, TemplateVersion = "1.0.0", InputsJson = "{}" }
            };
            var provenances = new List<TerraformInventoryProvenance>
            {
                new() { ComponentId = 10, EnvironmentId = 102, CloudResourceId = 50, DatabaseId = 1 },
                new() { ComponentId = 10, EnvironmentId = 102, CloudResourceId = 0, DatabaseId = 0 },
                new() { ComponentId = 10, EnvironmentId = 1, CloudResourceId = 52, DatabaseId = 5 }
            };
            var compStatuses = new List<EnvironmentComponentStatus>
            {
                new() { Id = 1, Environment = new Environment { Id = 102, Name = "eph-deletable" } }
            };
            var ownerAc = new AccessControl
            {
                Id = 1,
                ObjectId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
                Name = "owner-user",
                Pid = "pid-owner",
#pragma warning disable CS0618
                Sid = "S-1-5-21-999",
#pragma warning restore CS0618
                Allow = (int)AccessLevel.Owner
            };
            var accessControls = new List<AccessControl> { ownerAc };

            var sharedCr = new CloudResource { Id = 51, Name = "cr-shared" };
            var provCr = new CloudResource { Id = 52, Name = "cr-prov" };
            var unrefCr = new CloudResource { Id = 50, Name = "cr1" };
            var manualCr = new CloudResource { Id = 53, Name = "cr-manual-global" };
            var sharedDb = new Dorc.PersistentData.Model.Database { Id = 2, Name = "db-shared" };
            var projSourceDb = new Dorc.PersistentData.Model.Database { Id = 3, Name = "db-proj-source" };
            var userMappedDb = new Dorc.PersistentData.Model.Database { Id = 4, Name = "db-user-map" };
            var provDb = new Dorc.PersistentData.Model.Database { Id = 5, Name = "db-prov" };
            var unrefDb = new Dorc.PersistentData.Model.Database { Id = 1, Name = "db1" };
            var manualDb = new Dorc.PersistentData.Model.Database { Id = 6, Name = "db-manual-global" };
            project.SourceDatabaseId = 3;
            parentEnv.CloudResources = new List<CloudResource> { sharedCr };
            parentEnv.Databases = new List<Dorc.PersistentData.Model.Database> { sharedDb };
            var cloudResourcesList = new List<CloudResource> { unrefCr, sharedCr, provCr, manualCr };
            var databasesList = new List<Dorc.PersistentData.Model.Database> { unrefDb, sharedDb, projSourceDb, userMappedDb, provDb, manualDb };
            var environmentUsersList = new List<EnvironmentUser>
            {
                new() { DbId = 4, UserId = 1, PermissionId = 1 }
            };

            environments.Add(new Environment
            {
                Id = 102,
                ObjectId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
                Name = "eph-deletable",
                IsEphemeral = true,
                IsProd = false,
                EnvironmentTier = "ephemeral",
                ExpiresAtUtc = nowUtc.AddMinutes(30),
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ChildEnvironments = new List<Environment>(),
                AccessControls = new List<AccessControl> { ownerAc },
                CloudResources = new List<CloudResource> { unrefCr, sharedCr, provCr, manualCr },
                Databases = new List<Dorc.PersistentData.Model.Database> { unrefDb, sharedDb, projSourceDb, userMappedDb, provDb, manualDb },
                Projects = new List<Project> { project },
                ComponentStatus = compStatuses
            });

            var cloudResourcesSet = CreateMockDbSet(cloudResourcesList);
            var databasesSet = CreateMockDbSet(databasesList);
            var projectsSet = CreateMockDbSet(new List<Project> { project });
            var environmentUsersSet = CreateMockDbSet(environmentUsersList);
            var catalogInputsSet = CreateMockDbSet(catalogInputs);
            var provenancesSet = CreateMockDbSet(provenances);
            var compStatusesSet = CreateMockDbSet(compStatuses);
            var accessControlsSet = CreateMockDbSet(accessControls);
            var propValue = new PropertyValue { Id = 700, Value = "sec-val" };
            var propertyValues = new List<PropertyValue> { propValue };
            var propertyValueFilters = new List<PropertyValueFilter>
            {
                new() { Id = 800, Value = "eph-deletable", PropertyValue = propValue }
            };
            var propertyValuesSet = CreateMockDbSet(propertyValues);
            var propertyValueFiltersSet = CreateMockDbSet(propertyValueFilters);

            var context = Substitute.For<IDeploymentContext>();
            using var dummyContext = CreateContextWithoutEnsureCreated();
            var dbFacade = new TestDatabaseFacade(dummyContext);
            context.ChangeTracker.Returns(dummyContext.ChangeTracker);
            context.Database.Returns(dbFacade);
            context.Environments.Returns(environmentsSet);
            context.CloudResources.Returns(cloudResourcesSet);
            context.Databases.Returns(databasesSet);
            context.Projects.Returns(projectsSet);
            context.EnvironmentUsers.Returns(environmentUsersSet);
            context.CatalogEnvironmentInputs.Returns(catalogInputsSet);
            context.TerraformInventoryProvenance.Returns(provenancesSet);
            context.EnvironmentComponentStatuses.Returns(compStatusesSet);
            context.AccessControls.Returns(accessControlsSet);
            context.PropertyValues.Returns(propertyValuesSet);
            context.PropertyValueFilters.Returns(propertyValueFiltersSet);
            var earlyRequests = new List<DeploymentRequest>();
            var earlyRequestsSet = CreateMockDbSet(earlyRequests);
            context.DeploymentRequests.Returns(earlyRequestsSet);

            var factory = Substitute.For<IDeploymentContextFactory>();
            factory.GetContext().Returns(_ => context);

            var roleChecker = Substitute.For<IRolePrivilegesChecker>();
            var claimsReader = Substitute.For<IClaimsPrincipalReader>();
            var objectFilter = Substitute.For<ISecurityObjectFilter>();
            var sut = new EnvironmentsPersistentSource(
                factory,
                objectFilter,
                roleChecker,
                Substitute.For<IPropertyValuesPersistentSource>(),
                Substitute.For<ILogger<EnvironmentsPersistentSource>>(),
                claimsReader,
                Substitute.For<IAccessControlPersistentSource>());

            // GetEnvironment(int) and GetEnvironment(int, ClaimsPrincipal) with null user
            Assert.IsNull(sut.GetEnvironment(999));
            Assert.IsNull(sut.GetEnvironment(999, null!));
            Assert.IsFalse(sut.IsEnvironmentOwner("", null!));
            Assert.IsFalse(sut.IsEnvironmentOwner("eph-active", null!));
            Assert.IsNull(sut.GetEnvironment("", (IPrincipal)null!));
            Assert.IsNotNull(sut.GetEnvironment("eph-active", (IPrincipal)null!));
            var byId = sut.GetEnvironment(100);
            Assert.IsNotNull(byId);
            Assert.IsTrue(byId!.IsEphemeral);
            Assert.IsNotNull(byId.ParentEnvironment);
            Assert.AreEqual(1, byId.ChildEnvironments.Count);
            Assert.IsNotNull(sut.GetEnvironment(100, (ClaimsPrincipal)null!));
            Assert.IsNull(sut.GetEnvironment("", (IPrincipal)null!));
            Assert.IsNull(sut.GetEnvironment("missing-env", (IPrincipal)null!));

            // GetEphemeralEnvironments (with and without user)
            Assert.AreEqual(3, sut.GetEphemeralEnvironments().Count());
            Assert.AreEqual(3, sut.GetEphemeralEnvironments(projectId: 0).Count());
            Assert.AreEqual(2, sut.GetEphemeralEnvironments(projectId: 5).Count());
            Assert.AreEqual(2, sut.GetEphemeralEnvironments(state: EphemeralEnvironmentStates.Ready).Count());

            var adminUser = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "admin"), new Claim("oid", "oid-admin") }, "test"));
            roleChecker.IsAdmin(adminUser).Returns(true);
            claimsReader.GetUserId(adminUser).Returns("pid-owner");
            claimsReader.GetUserLogin(adminUser).Returns("admin-login");
            claimsReader.GetSidsForUser(adminUser).Returns(new List<string> { "S-1-5-21-999" });
            Assert.IsNotNull(sut.GetEnvironment(100, adminUser));
            var adminEphList = sut.GetEphemeralEnvironments(projectId: 5, user: adminUser).ToList();
            Assert.IsTrue(adminEphList.All(e => e.UserEditable));
            Assert.IsTrue(adminEphList.Single(e => e.EnvironmentId == 102).IsOwner);

            var regularUser = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "owner-user"), new Claim(ClaimTypes.Sid, "S-1-5-21-777") }, "test"));
            roleChecker.IsAdmin(regularUser).Returns(false);
            claimsReader.GetUserId(regularUser).Returns("pid-owner");
            claimsReader.GetSidsForUser(regularUser).Returns(new List<string> { "pid-owner" });
            Assert.IsNotNull(sut.GetEnvironment(102, regularUser));
            var regularEphList = sut.GetEphemeralEnvironments(projectId: 5, user: regularUser).ToList();
            Assert.AreEqual(1, regularEphList.Count);
            Assert.IsTrue(regularEphList.Single(e => e.EnvironmentId == 102).UserEditable);

            // Also cover Pid == userId, Pid == null, Deny != 0, ReadSecrets, and non-ClaimsPrincipal user with null SIDs
            claimsReader.GetSidsForUser(regularUser).Returns(new List<string>());
            var pidByUserIdList = sut.GetEphemeralEnvironments(projectId: 5, user: regularUser).ToList();
            Assert.AreEqual(1, pidByUserIdList.Count);
            Assert.IsTrue(pidByUserIdList.Single(e => e.EnvironmentId == 102).IsOwner);

            ownerAc.Pid = null;
            ownerAc.Allow = (int)AccessLevel.Write;
            ownerAc.Deny = 1;
            claimsReader.GetSidsForUser(regularUser).Returns(new List<string> { "S-1-5-21-999" });
            var deniedList = sut.GetEphemeralEnvironments(projectId: 5, user: regularUser).ToList();
            Assert.AreEqual(0, deniedList.Count);
#pragma warning disable CS0618
            ownerAc.Sid = "S-1-5-21-other";
            var nullPidNoSidList = sut.GetEphemeralEnvironments(projectId: 5, user: regularUser).ToList();
            Assert.AreEqual(0, nullPidNoSidList.Count);
            ownerAc.Sid = "S-1-5-21-999";
            ownerAc.Deny = 0;
            var writeOnlyList = sut.GetEphemeralEnvironments(projectId: 5, user: regularUser).ToList();
            Assert.AreEqual(1, writeOnlyList.Count);
            Assert.IsTrue(writeOnlyList.Single(e => e.EnvironmentId == 102).UserEditable);
            ownerAc.Allow = (int)AccessLevel.ReadSecrets;
            var readSecretsList = sut.GetEphemeralEnvironments(projectId: 5, user: regularUser).ToList();
            Assert.AreEqual(1, readSecretsList.Count);
            Assert.IsFalse(readSecretsList.Single(e => e.EnvironmentId == 102).UserEditable);
            ownerAc.Allow = (int)AccessLevel.Write;
            ownerAc.Sid = "S-1-5-21-other";
            ownerAc.Pid = "S-1-5-21-999";
            var pidInSidsList = sut.GetEphemeralEnvironments(projectId: 5, user: regularUser).ToList();
            Assert.AreEqual(1, pidInSidsList.Count);
            Assert.IsTrue(pidInSidsList.Single(e => e.EnvironmentId == 102).UserEditable);
            ownerAc.Sid = "S-1-5-21-other";
            ownerAc.Pid = "pid-not-matching";
            var noMatchList = sut.GetEphemeralEnvironments(projectId: 5, user: regularUser).ToList();
            Assert.AreEqual(0, noMatchList.Count);
            ownerAc.Sid = "S-1-5-21-999";
#pragma warning restore CS0618
            ownerAc.Pid = "pid-owner";
            ownerAc.Allow = (int)AccessLevel.Owner;

            var genericPrincipal = Substitute.For<IPrincipal>();
            claimsReader.GetSidsForUser(genericPrincipal).Returns((List<string>)null!);
            Assert.AreEqual(0, sut.GetEphemeralEnvironments(projectId: 5, user: genericPrincipal).Count());
            Assert.IsNotNull(sut.GetEnvironment("eph-active", genericPrincipal));

            // CreateEnvironment populates Owner ACL PID/SID from user claims and honors template MaxTtlMinutes up to 10080
            var envTemplates = new List<EnvironmentTemplate>
            {
                new() { Id = 77, ProjectId = 5, Name = "MultiDayTpl", DefaultTtlMinutes = 2880, MaxTtlMinutes = 4320 }
            };
            var envTemplatesSet = CreateMockDbSet(envTemplates);
            context.EnvironmentTemplates.Returns(envTemplatesSet);
            claimsReader.GetSidsForUser(adminUser).Returns((List<string>)null!);
            claimsReader.GetSidsForUser(regularUser).Returns((List<string>)null!);
            var histories = new List<EnvironmentHistory>();
            var historiesSet = CreateMockDbSet(histories);
            context.EnvironmentHistories.Returns(historiesSet);
            var createdModel = sut.CreateEnvironment(new EnvironmentApiModel
            {
                EnvironmentName = "eph-created-oauth",
                IsEphemeral = true,
                EnvironmentTier = "ephemeral",
                TemplateId = 77,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(2880),
                Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "admin-login" }
            }, adminUser);
            Assert.IsNotNull(createdModel);
            var createdEntity = environments.Single(e => e.Name == "eph-created-oauth");
            Assert.AreEqual("pid-owner", createdEntity.AccessControls.First().Pid);
            Assert.AreEqual("admin-login", createdEntity.AccessControls.First().Name);
            Assert.IsTrue(createdEntity.ExpiresAtUtc > DateTime.UtcNow.AddMinutes(2800));

            claimsReader.GetUserId(regularUser).Returns(string.Empty);
            Assert.Throws<InvalidOperationException>(() => sut.CreateEnvironment(new EnvironmentApiModel
            {
                EnvironmentName = "eph-missing-tpl",
                IsEphemeral = true,
                EnvironmentTier = "ephemeral",
                TemplateId = 999,
                Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "owner-user" }
            }, regularUser));
            var createdSidModel = sut.CreateEnvironment(new EnvironmentApiModel
            {
                EnvironmentName = "eph-created-sid",
                IsEphemeral = true,
                EnvironmentTier = "ephemeral",
                TemplateId = 77,
                Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "owner-user" }
            }, regularUser);
            Assert.IsNotNull(createdSidModel);
            var createdSidEntity = environments.Single(e => e.Name == "eph-created-sid");
#pragma warning disable CS0618
            Assert.AreEqual("S-1-5-21-777", createdSidEntity.AccessControls.First().Sid);
#pragma warning restore CS0618
            Assert.AreEqual("owner-user", createdSidEntity.AccessControls.First().Name);

            claimsReader.GetUserId(adminUser).Returns(string.Empty);
            var createdOidModel = sut.CreateEnvironment(new EnvironmentApiModel
            {
                EnvironmentName = "eph-created-oid",
                IsEphemeral = true,
                EnvironmentTier = "ephemeral",
                Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "admin-login" }
            }, adminUser);
            Assert.IsNotNull(createdOidModel);
            var createdOidEntity = environments.Single(e => e.Name == "eph-created-oid");
            Assert.AreEqual("oid-admin", createdOidEntity.AccessControls.First().Pid);

            var claimlessUser = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "claimless") }, "test"));
            claimsReader.GetUserId(claimlessUser).Returns(string.Empty);
            claimsReader.GetUserLogin(claimlessUser).Returns("claimless");
            var createdExplicitOwnerId = sut.CreateEnvironment(new EnvironmentApiModel
            {
                EnvironmentName = "eph-created-explicit",
                IsEphemeral = true,
                EnvironmentTier = "ephemeral",
                Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "claimless", EnvironmentOwnerId = "explicit-pid" }
            }, claimlessUser);
            Assert.IsNotNull(createdExplicitOwnerId);
            var createdNoId = sut.CreateEnvironment(new EnvironmentApiModel
            {
                EnvironmentName = "eph-created-noid",
                IsEphemeral = true,
                EnvironmentTier = "ephemeral",
                Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "claimless" }
            }, claimlessUser);
            Assert.IsNotNull(createdNoId);
            var createdNullDetails = sut.CreateEnvironment(new EnvironmentApiModel
            {
                EnvironmentName = "eph-created-nulldetails",
                IsEphemeral = false,
                EnvironmentTier = "dv",
                Details = null
            }, claimlessUser);
            Assert.IsNotNull(createdNullDetails);
            Assert.Throws<InvalidOperationException>(() => sut.CreateEnvironment(new EnvironmentApiModel
            {
                EnvironmentName = "eph-created-nulldetails",
                IsEphemeral = true
            }, claimlessUser));
            Assert.IsNotNull(sut.CreateEnvironment(new EnvironmentApiModel
            {
                EnvironmentName = "eph-created-nulldetails",
                IsEphemeral = false
            }, claimlessUser));

            environments.RemoveAll(e => e.Name.StartsWith("eph-created-"));

            // GetExpiredEphemeralEnvironments excludes TearingDown/TornDown/TeardownFailed unless allowReclaimStrandedTearingDown is true
            var expired = sut.GetExpiredEphemeralEnvironments(nowUtc).ToList();
            Assert.AreEqual(1, expired.Count);
            Assert.AreEqual(100, expired[0].EnvironmentId);
            var expiredWithStranded = sut.GetExpiredEphemeralEnvironments(nowUtc, allowReclaimStrandedTearingDown: true).ToList();
            Assert.AreEqual(2, expiredWithStranded.Count);

            // TryClaimExpiredEphemeralEnvironmentForTeardown
            Assert.IsFalse(sut.TryClaimExpiredEphemeralEnvironmentForTeardown(0, nowUtc));
            Assert.IsFalse(sut.TryClaimExpiredEphemeralEnvironmentForTeardown(999, nowUtc));
            Assert.IsFalse(sut.TryClaimExpiredEphemeralEnvironmentForTeardown(1, nowUtc)); // non-ephemeral
            Assert.IsFalse(sut.TryClaimExpiredEphemeralEnvironmentForTeardown(102, nowUtc)); // future expiry
            Assert.IsFalse(sut.TryClaimExpiredEphemeralEnvironmentForTeardown(101, nowUtc)); // already TearingDown
            earlyRequests.Add(new DeploymentRequest { Id = 8801, Environment = "eph-tearing-down", Status = "Running" });
            Assert.IsFalse(sut.TryClaimExpiredEphemeralEnvironmentForTeardown(101, nowUtc, allowReclaimStrandedTearingDown: true)); // blocked by active request
            earlyRequests[0].Status = "Complete";
            Assert.IsTrue(sut.TryClaimExpiredEphemeralEnvironmentForTeardown(101, nowUtc, allowReclaimStrandedTearingDown: true)); // reclaim stranded TearingDown
            earlyRequests.Clear();
            Assert.IsFalse(sut.TryClaimEphemeralEnvironmentForTeardown(101, requireExpired: false, nowUtc, out _, allowReclaimStrandedTearingDown: true)); // blocked by 2-minute lease
            var eph101Sentinel = environments.Single(e => e.Id == 101);
            eph101Sentinel.ExpiresAtUtc = DateTime.UnixEpoch;
            Assert.IsTrue(sut.TryClaimEphemeralEnvironmentForTeardown(101, requireExpired: false, nowUtc.AddMinutes(3), out var prevState101, allowReclaimStrandedTearingDown: true));
            Assert.AreEqual(DateTime.UnixEpoch, eph101Sentinel.ExpiresAtUtc);
            Assert.AreEqual(EphemeralEnvironmentStates.TearingDown, prevState101);
            eph101Sentinel.ExpiresAtUtc = null;
            Assert.IsTrue(sut.TryClaimEphemeralEnvironmentForTeardown(101, requireExpired: false, nowUtc.AddMinutes(6), out _, allowReclaimStrandedTearingDown: true));
            Assert.IsNotNull(eph101Sentinel.ExpiresAtUtc);
            var eph100 = environments.Single(e => e.Id == 100);
            eph100.IsProd = true;
            Assert.IsFalse(sut.TryClaimExpiredEphemeralEnvironmentForTeardown(100, nowUtc));
            eph100.IsProd = false;
            var savedExpires = eph100.ExpiresAtUtc;
            eph100.ExpiresAtUtc = null;
            Assert.IsFalse(sut.TryClaimExpiredEphemeralEnvironmentForTeardown(100, nowUtc));
            eph100.ExpiresAtUtc = savedExpires;
            eph100.EphemeralState = EphemeralEnvironmentStates.TornDown;
            Assert.IsFalse(sut.TryClaimExpiredEphemeralEnvironmentForTeardown(100, nowUtc));
            Assert.IsFalse(sut.TryClaimExpiredEphemeralEnvironmentForTeardown(100, nowUtc, allowReclaimStrandedTearingDown: true));
            eph100.EphemeralState = EphemeralEnvironmentStates.TeardownFailed;
            Assert.IsFalse(sut.TryClaimExpiredEphemeralEnvironmentForTeardown(100, nowUtc));
            Assert.IsFalse(sut.TryClaimExpiredEphemeralEnvironmentForTeardown(100, nowUtc, allowReclaimStrandedTearingDown: true));
            eph100.EphemeralState = EphemeralEnvironmentStates.Ready;
            Assert.IsTrue(sut.TryClaimExpiredEphemeralEnvironmentForTeardown(100, nowUtc));
            Assert.AreEqual(EphemeralEnvironmentStates.TearingDown, eph100.EphemeralState);
            Assert.IsFalse(sut.TryClaimExpiredEphemeralEnvironmentForTeardown(100, nowUtc)); // second claim returns false
            eph100.EphemeralState = EphemeralEnvironmentStates.Ready;

            // TryTransitionEphemeralState covers valid transitions, mismatched current state, non-ephemeral/prod, and invalid args
            Assert.IsFalse(sut.TryTransitionEphemeralState("", new[] { EphemeralEnvironmentStates.Ready }, EphemeralEnvironmentStates.Testing));
            Assert.IsFalse(sut.TryTransitionEphemeralState("eph-active", null!, EphemeralEnvironmentStates.Testing));
            Assert.IsFalse(sut.TryTransitionEphemeralState("eph-active", Array.Empty<string>(), EphemeralEnvironmentStates.Testing));
            Assert.IsFalse(sut.TryTransitionEphemeralState("eph-active", new[] { EphemeralEnvironmentStates.Ready }, "InvalidNextState"));
            Assert.IsFalse(sut.TryTransitionEphemeralState("missing-env", new[] { EphemeralEnvironmentStates.Ready }, EphemeralEnvironmentStates.Testing));
            Assert.IsFalse(sut.TryTransitionEphemeralState("Traveler DV 01", new[] { EphemeralEnvironmentStates.Ready }, EphemeralEnvironmentStates.Testing));
            eph100.IsProd = true;
            Assert.IsFalse(sut.TryTransitionEphemeralState("eph-active", new[] { EphemeralEnvironmentStates.Ready }, EphemeralEnvironmentStates.Testing));
            eph100.IsProd = false;
            Assert.IsFalse(sut.TryTransitionEphemeralState("eph-active", new[] { EphemeralEnvironmentStates.Provisioning }, EphemeralEnvironmentStates.Testing));
            Assert.IsFalse(sut.TryTransitionEphemeralState("eph-active", new[] { EphemeralEnvironmentStates.Ready }, EphemeralEnvironmentStates.Testing, expectedEnvironmentId: 999));
            Assert.IsTrue(sut.TryTransitionEphemeralState("eph-active", new[] { EphemeralEnvironmentStates.Ready }, EphemeralEnvironmentStates.Testing, expectedEnvironmentId: 100));
            Assert.AreEqual(EphemeralEnvironmentStates.Testing, eph100.EphemeralState);
            eph100.EphemeralState = null;
            Assert.IsFalse(sut.TryTransitionEphemeralState("eph-active", new[] { EphemeralEnvironmentStates.Provisioning }, EphemeralEnvironmentStates.Ready));
            eph100.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            Assert.IsTrue(sut.TryTransitionEphemeralState("eph-active", new[] { EphemeralEnvironmentStates.Provisioning }, EphemeralEnvironmentStates.Ready));
            Assert.AreEqual(EphemeralEnvironmentStates.Ready, eph100.EphemeralState);

            // DeleteEnvironmentInternal (non-relational fallback + relational ExecuteSqlRaw + onlyIfProvisioningWithoutRequests)
            Assert.IsFalse(sut.DeleteEnvironmentInternal(0));
            Assert.IsFalse(sut.DeleteEnvironmentInternal(999));
            Assert.Throws<InvalidOperationException>(() => sut.DeleteEnvironmentInternal(1)); // non-ephemeral
            eph100.IsProd = true;
            Assert.Throws<InvalidOperationException>(() => sut.DeleteEnvironmentInternal(100)); // prod ephemeral
            eph100.IsProd = false;
            // onlyIfProvisioningWithoutRequests: returns false when state is not Provisioning and not Testing (e.g. TearingDown or Ready)
            var eph102 = environments.Single(e => e.Id == 102);
            eph102.EphemeralState = EphemeralEnvironmentStates.TearingDown;
            Assert.IsFalse(sut.DeleteEnvironmentInternal(102, onlyIfProvisioningWithoutRequests: true));
            // onlyIfProvisioningWithoutRequests: when state is Provisioning or Testing and a matching request exists for this environment ID, transitions to ProvisionFailed and returns false
            var requests = new List<DeploymentRequest>();
            var requestsSet = CreateMockDbSet(requests);
            context.DeploymentRequests.Returns(requestsSet);
            eph102.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            requests.Add(new DeploymentRequest
            {
                Id = 9001,
                Environment = "other-env",
                RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>102</Value></PropertyPair></Properties></DeploymentRequestDetail>"
            });
            requests.Add(new DeploymentRequest
            {
                Id = 9002,
                Environment = eph102.Name,
                RequestDetails = null!
            });
            requests.Add(new DeploymentRequest
            {
                Id = 9003,
                Environment = eph102.Name,
                RequestDetails = new DeploymentRequestDetailSerializer().Serialize(new DeploymentRequestDetail
                {
                    Properties = new List<PropertyPair>
                    {
                        new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "9999")
                    }
                })
            });
            requests.Add(new DeploymentRequest
            {
                Id = 9004,
                Environment = eph102.Name,
                RequestDetails = new DeploymentRequestDetailSerializer().Serialize(new DeploymentRequestDetail
                {
                    Properties = new List<PropertyPair>
                    {
                        new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, "102")
                    }
                })
            });
            Assert.IsFalse(sut.DeleteEnvironmentInternal(102, onlyIfProvisioningWithoutRequests: true));
            Assert.AreEqual(EphemeralEnvironmentStates.ProvisionFailed, eph102.EphemeralState);
            requests.RemoveAll(r => r.Id == 9004);
            // onlyIfProvisioningWithoutRequests: when state is Testing and no matching request exists for this environment ID, deletes the environment and returns true
            eph102.EphemeralState = EphemeralEnvironmentStates.Testing;
            childEnv.ParentId = 102;
            Assert.IsTrue(sut.DeleteEnvironmentInternal(102, onlyIfProvisioningWithoutRequests: true));
            requests.RemoveAll(r => r.Id >= 9001 && r.Id <= 9003);
            Assert.IsNull(childEnv.ParentId);
            Assert.AreEqual(0, catalogInputs.Count);
            Assert.AreEqual(1, provenances.Count);
            Assert.AreEqual(0, accessControls.Count);
            Assert.AreEqual(0, propertyValueFilters.Count);
            Assert.AreEqual(0, propertyValues.Count);
            Assert.IsFalse(environments.Any(e => e.Id == 102));
            Assert.IsFalse(cloudResourcesList.Any(c => c.Id == 50));
            Assert.IsTrue(cloudResourcesList.Any(c => c.Id == 51));
            Assert.IsTrue(cloudResourcesList.Any(c => c.Id == 52));
            Assert.IsTrue(cloudResourcesList.Any(c => c.Id == 53));
            Assert.IsFalse(databasesList.Any(d => d.Id == 1));
            Assert.IsTrue(databasesList.Any(d => d.Id == 2));
            Assert.IsTrue(databasesList.Any(d => d.Id == 3));
            Assert.IsTrue(databasesList.Any(d => d.Id == 4));
            Assert.IsTrue(databasesList.Any(d => d.Id == 5));
            Assert.IsTrue(databasesList.Any(d => d.Id == 6));

            // Also cover relational branch of DeleteEnvironmentInternal and TryClaimEphemeralEnvironmentForTeardown(requireExpired: false)
            environments.Add(new Environment
            {
                Id = 103,
                ObjectId = Guid.NewGuid(),
                Name = "eph-deletable-rel",
                IsEphemeral = true,
                IsProd = false,
                EnvironmentTier = "ephemeral",
                ExpiresAtUtc = nowUtc.AddMinutes(30),
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ChildEnvironments = new List<Environment>(),
                AccessControls = new List<AccessControl>(),
                CloudResources = new List<CloudResource>(),
                Databases = new List<Dorc.PersistentData.Model.Database>(),
                Projects = new List<Project>(),
                ComponentStatus = new List<EnvironmentComponentStatus>()
            });
            Assert.IsTrue(sut.TryClaimEphemeralEnvironmentForTeardown(103, requireExpired: false, nowUtc, out var prevState103));
            Assert.AreEqual(EphemeralEnvironmentStates.Ready, prevState103);
            Assert.IsTrue(sut.DeleteEnvironmentInternal(103));

            // SetParentForEnvironment rejects ephemeral parent environment and allows non-ephemeral parent environment
            context.GetFullEnvironmentChain(100).Returns(new List<EnvironmentChainItemDto> { new() { Id = 100, Name = "eph-active" } });
            context.GetFullEnvironmentChain(1).Returns(new List<EnvironmentChainItemDto> { new() { Id = 1, Name = "Traveler DV 01" } });
            Assert.Throws<ArgumentException>(() => sut.SetParentForEnvironment(100, 1, adminUser));
            sut.SetParentForEnvironment(1, 100, adminUser);

            // UpdateEphemeralState(int, ...)
            Assert.Throws<ArgumentOutOfRangeException>(() => sut.UpdateEphemeralState(0, EphemeralEnvironmentStates.Ready));
            Assert.Throws<ArgumentException>(() => sut.UpdateEphemeralState(100, "BadState"));
            Assert.IsNull(sut.UpdateEphemeralState(999, EphemeralEnvironmentStates.Ready));
            Assert.Throws<InvalidOperationException>(() => sut.UpdateEphemeralState(1, EphemeralEnvironmentStates.Ready));

            var newExpiry = nowUtc.AddHours(2);
            var updatedById = sut.UpdateEphemeralState(100, EphemeralEnvironmentStates.Testing, newExpiry);
            Assert.IsNotNull(updatedById);
            Assert.AreEqual(EphemeralEnvironmentStates.Testing, updatedById!.EphemeralState);
            Assert.AreEqual(newExpiry, updatedById.ExpiresAtUtc);
            Assert.IsNotNull(sut.UpdateEphemeralState(100, EphemeralEnvironmentStates.Ready));

            // UpdateEphemeralState(string, ...)
            Assert.Throws<ArgumentException>(() => sut.UpdateEphemeralState("", EphemeralEnvironmentStates.Ready));
            Assert.Throws<ArgumentException>(() => sut.UpdateEphemeralState("eph-active", "BadState"));
            Assert.IsNull(sut.UpdateEphemeralState("missing-env", EphemeralEnvironmentStates.Ready));
            Assert.Throws<InvalidOperationException>(() => sut.UpdateEphemeralState("Traveler DV 01", EphemeralEnvironmentStates.Ready));

            var updatedByName = sut.UpdateEphemeralState("eph-active", EphemeralEnvironmentStates.Testing, newExpiry);
            Assert.IsNotNull(updatedByName);
            Assert.AreEqual(EphemeralEnvironmentStates.Testing, updatedByName!.EphemeralState);
            Assert.IsNotNull(sut.UpdateEphemeralState("eph-active", EphemeralEnvironmentStates.Ready));

            // ExtendEphemeralTtl(int, ...) & ExtendEphemeralTtl(string, ...)
            Assert.Throws<ArgumentOutOfRangeException>(() => sut.ExtendEphemeralTtl(0, DateTime.UtcNow.AddHours(1)));
            Assert.IsNull(sut.ExtendEphemeralTtl(999, DateTime.UtcNow.AddHours(1)));
            Assert.Throws<ArgumentException>(() => sut.ExtendEphemeralTtl("", DateTime.UtcNow.AddHours(1), 60));
            Assert.Throws<ArgumentOutOfRangeException>(() => sut.ExtendEphemeralTtl("eph-active", DateTime.UtcNow.AddHours(1), 0));
            Assert.Throws<ArgumentException>(() => sut.ExtendEphemeralTtl("eph-active", DateTime.UtcNow.AddMinutes(-1), 60));
            Assert.Throws<ArgumentException>(() => sut.ExtendEphemeralTtl("eph-active", DateTime.UtcNow.AddMinutes(120), 60));
            Assert.IsNull(sut.ExtendEphemeralTtl("missing-env", DateTime.UtcNow.AddMinutes(30), 60));
            Assert.Throws<InvalidOperationException>(() => sut.ExtendEphemeralTtl("Traveler DV 01", DateTime.UtcNow.AddMinutes(30), 60));
            Assert.Throws<InvalidOperationException>(() => sut.ExtendEphemeralTtl("eph-tearing-down", DateTime.UtcNow.AddMinutes(30), 60));
            var eph101 = environments.Single(e => e.Id == 101);
            eph101.EphemeralState = EphemeralEnvironmentStates.TornDown;
            Assert.Throws<InvalidOperationException>(() => sut.ExtendEphemeralTtl("eph-tearing-down", DateTime.UtcNow.AddMinutes(30), 60));
            eph101.EphemeralState = EphemeralEnvironmentStates.TeardownFailed;
            Assert.Throws<InvalidOperationException>(() => sut.ExtendEphemeralTtl("eph-tearing-down", DateTime.UtcNow.AddMinutes(30), 60));
            eph101.EphemeralState = EphemeralEnvironmentStates.TearingDown;

            eph100.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(40);
            Assert.Throws<ArgumentException>(() => sut.ExtendEphemeralTtl(100, DateTime.UtcNow.AddMinutes(30), 120));
            var extended = sut.ExtendEphemeralTtl(100, DateTime.UtcNow.AddMinutes(45), 120);
            Assert.IsNotNull(extended);
            Assert.IsNull(sut.ExtendEphemeralTtl("eph-active", DateTime.UtcNow.AddMinutes(50), 120, adminUser, expectedEnvironmentId: 999));
            var extendedWithUser = sut.ExtendEphemeralTtl("eph-active", DateTime.UtcNow.AddMinutes(50), 120, adminUser, expectedEnvironmentId: 100);
            Assert.IsNotNull(extendedWithUser);
            Assert.IsTrue(extendedWithUser!.UserEditable);

            // ExtendEphemeralTtl with additionalMinutes recomputes from locked currentExpiry (when currentExpiry > nowUtc) and enforces maxAllowedUtc
            eph100.ExpiresAtUtc = null;
            Assert.IsNotNull(sut.ExtendEphemeralTtl("eph-active", DateTime.UtcNow.AddMinutes(30), 120, adminUser, expectedEnvironmentId: 100, additionalMinutes: 15));
            eph100.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5);
            Assert.IsNotNull(sut.ExtendEphemeralTtl("eph-active", DateTime.UtcNow.AddMinutes(30), 120, adminUser, expectedEnvironmentId: 100, additionalMinutes: 15));
            eph100.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(60);
            var additiveExtended = sut.ExtendEphemeralTtl("eph-active", DateTime.UtcNow.AddMinutes(40), 120, adminUser, expectedEnvironmentId: 100, additionalMinutes: 30);
            Assert.IsNotNull(additiveExtended);
            Assert.IsTrue(additiveExtended!.ExpiresAtUtc > DateTime.UtcNow.AddMinutes(85));
            // When newExpiresAtUtc is already >= recomputedExpiry
            eph100.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(20);
            Assert.IsNotNull(sut.ExtendEphemeralTtl("eph-active", DateTime.UtcNow.AddMinutes(90), 120, adminUser, expectedEnvironmentId: 100, additionalMinutes: 10));
            // When recomputedExpiry exceeds maxAllowedUtc
            eph100.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(100);
            Assert.Throws<ArgumentException>(() =>
                sut.ExtendEphemeralTtl("eph-active", DateTime.UtcNow.AddMinutes(30), 120, adminUser, expectedEnvironmentId: 100, additionalMinutes: 30));

            // ExtendEphemeralTtl rejects shortening explicit newExpiresAtUtc <= current.ExpiresAtUtc
            eph100.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(60);
            Assert.Throws<ArgumentException>(() =>
                sut.ExtendEphemeralTtl("eph-active", DateTime.UtcNow.AddMinutes(30), 120, adminUser, expectedEnvironmentId: 100));
            Assert.Throws<ArgumentException>(() =>
                sut.ExtendEphemeralTtl("eph-active", eph100.ExpiresAtUtc.Value, 120, adminUser, expectedEnvironmentId: 100));

            // RenewEphemeralTeardownClaim heartbeat
            Assert.IsFalse(sut.RenewEphemeralTeardownClaim(0, DateTime.UtcNow));
            Assert.IsFalse(sut.RenewEphemeralTeardownClaim(100, DateTime.UtcNow)); // Ready, not TearingDown
            var heartbeatUtc = DateTime.UtcNow.AddMinutes(10);
            Assert.IsTrue(sut.RenewEphemeralTeardownClaim(101, heartbeatUtc));
            Assert.AreEqual(heartbeatUtc, eph101.LastUpdate);

            // DeleteEnvironment blocks active ephemeral AND TeardownFailed environments (even for admins); permits non-ephemeral / TornDown past the guard
            var activeDelEx = Assert.Throws<InvalidOperationException>(() =>
                sut.DeleteEnvironment(new EnvironmentApiModel { EnvironmentName = "eph-active" }, adminUser));
            StringAssert.Contains(activeDelEx.Message, "cannot be deleted directly");
            var nonEphDelEx = Assert.Throws<InvalidOperationException>(() =>
                sut.DeleteEnvironment(new EnvironmentApiModel { EnvironmentName = "Traveler DV 01" }, adminUser));
            StringAssert.Contains(nonEphDelEx.Message, "ExecuteDelete");
            eph101.EphemeralState = EphemeralEnvironmentStates.TornDown;
            var tornDownDelEx = Assert.Throws<InvalidOperationException>(() =>
                sut.DeleteEnvironment(new EnvironmentApiModel { EnvironmentName = "eph-tearing-down" }, adminUser));
            StringAssert.Contains(tornDownDelEx.Message, "ExecuteDelete");
            eph101.EphemeralState = EphemeralEnvironmentStates.TeardownFailed;
            var adminFailedDelEx = Assert.Throws<InvalidOperationException>(() =>
                sut.DeleteEnvironment(new EnvironmentApiModel { EnvironmentName = "eph-tearing-down" }, adminUser));
            StringAssert.Contains(adminFailedDelEx.Message, "cannot be deleted directly");
            roleChecker.IsAdmin(Arg.Any<IPrincipal>()).Returns(false);
            objectFilter.HasPrivilege(Arg.Any<Environment>(), Arg.Any<IPrincipal>(), AccessLevel.Owner).Returns(true);
            var nonAdminFailedDelEx = Assert.Throws<InvalidOperationException>(() =>
                sut.DeleteEnvironment(new EnvironmentApiModel { EnvironmentName = "eph-tearing-down" }, adminUser));
            StringAssert.Contains(nonAdminFailedDelEx.Message, "cannot be deleted directly");
            roleChecker.IsAdmin(Arg.Any<IPrincipal>()).Returns(true);
            eph101.EphemeralState = EphemeralEnvironmentStates.TearingDown;

            // UpdateEnvironment blocks renaming an ephemeral environment while allowing renaming a non-ephemeral environment
            Assert.Throws<InvalidOperationException>(() =>
                sut.UpdateEnvironment(new EnvironmentApiModel
                {
                    EnvironmentId = 100,
                    EnvironmentName = "eph-active-renamed",
                    Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "owner" }
                }, adminUser));
            var nonRenamedEph = sut.UpdateEnvironment(new EnvironmentApiModel
            {
                EnvironmentId = 100,
                EnvironmentName = "eph-active",
                Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "owner" }
            }, adminUser);
            Assert.AreEqual("eph-active", nonRenamedEph.EnvironmentName);
            var renamedNonEph = sut.UpdateEnvironment(new EnvironmentApiModel
            {
                EnvironmentId = 1,
                EnvironmentName = "Traveler DV 01 Renamed",
                Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "owner" }
            }, adminUser);
            Assert.AreEqual("Traveler DV 01 Renamed", renamedNonEph.EnvironmentName);
            environments.Single(e => e.Id == 1).Name = "Traveler DV 01";

            // UpdateEnvironment blocks promoting a base environment to production while it has active ephemeral children
            var originalParentId = eph100.ParentId;
            eph100.ParentId = 1;
            var promoteEx = Assert.Throws<InvalidOperationException>(() =>
                sut.UpdateEnvironment(new EnvironmentApiModel
                {
                    EnvironmentId = 1,
                    EnvironmentName = "Traveler DV 01",
                    EnvironmentIsProd = true,
                    Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "owner" }
                }, adminUser));
            StringAssert.Contains(promoteEx.Message, "active ephemeral child environments");
            eph100.ParentId = originalParentId;

            // MapToEnvironment rejects ephemeral + prod (both when env.IsEphemeral and when existing entity e.IsEphemeral)
            var mapMethod = typeof(EnvironmentsPersistentSource)
                .GetMethod("MapToEnvironment", BindingFlags.NonPublic | BindingFlags.Static)!;
            var targetIssue = Assert.Throws<TargetInvocationException>(() => mapMethod.Invoke(null, new object?[]
            {
                new EnvironmentApiModel { EnvironmentName = "bad", IsEphemeral = true, EnvironmentIsProd = true },
                new Environment(),
                true,
                1440,
                240,
                null,
                null
            }));
            Assert.IsInstanceOfType<ArgumentException>(targetIssue.InnerException);

            var existingEphemeralIssue = Assert.Throws<TargetInvocationException>(() => mapMethod.Invoke(null, new object?[]
            {
                new EnvironmentApiModel { EnvironmentName = "bad", IsEphemeral = false, EnvironmentIsProd = true },
                new Environment { IsEphemeral = true },
                false,
                1440,
                240,
                null,
                null
            }));
            Assert.IsInstanceOfType<ArgumentException>(existingEphemeralIssue.InnerException);

            var nonEphemeralProdEntity = new Environment { IsEphemeral = false };
            mapMethod.Invoke(null, new object?[]
            {
                new EnvironmentApiModel
                {
                    EnvironmentName = "prod-ok",
                    IsEphemeral = false,
                    EnvironmentIsProd = true,
                    Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "owner", EnvironmentOwnerId = "pid-1" }
                },
                nonEphemeralProdEntity,
                false,
                1440,
                240,
                null,
                null
            });
            Assert.IsTrue(nonEphemeralProdEntity.IsProd);

            var mappedEntity = new Environment();
            mapMethod.Invoke(null, new object?[]
            {
                new EnvironmentApiModel
                {
                    EnvironmentName = "eph-ok",
                    IsEphemeral = true,
                    EnvironmentIsProd = false,
                    EnvironmentTier = "ephemeral",
                    TemplateId = 3,
                    ExpiresAtUtc = newExpiry,
                    EphemeralState = EphemeralEnvironmentStates.Provisioning,
                    Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "owner", EnvironmentOwnerId = "pid-1" }
                },
                mappedEntity,
                true,
                1440,
                240,
                null,
                null
            });
            Assert.IsTrue(mappedEntity.IsEphemeral);
            Assert.AreEqual("ephemeral", mappedEntity.EnvironmentTier);
            Assert.AreEqual(3, mappedEntity.TemplateId);
            Assert.AreEqual(EphemeralEnvironmentStates.Provisioning, mappedEntity.EphemeralState);

            // MapToEnvironment on new ephemeral environment with null/expired ExpiresAtUtc defaults to DefaultTtlHours, and > MaxTtlHours clamps to MaxTtlHours
            var mappedNullExpiry = new Environment();
            mapMethod.Invoke(null, new object?[]
            {
                new EnvironmentApiModel
                {
                    EnvironmentName = "eph-null-exp",
                    IsEphemeral = true,
                    ExpiresAtUtc = null,
                    Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "owner", EnvironmentOwnerId = "pid-1" }
                },
                mappedNullExpiry,
                true,
                1440,
                240,
                null,
                null
            });
            Assert.IsNotNull(mappedNullExpiry.ExpiresAtUtc);

            var mappedPastExpiry = new Environment();
            mapMethod.Invoke(null, new object?[]
            {
                new EnvironmentApiModel
                {
                    EnvironmentName = "eph-past-exp",
                    IsEphemeral = true,
                    ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-10),
                    Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "owner", EnvironmentOwnerId = "pid-1" }
                },
                mappedPastExpiry,
                true,
                1440,
                240,
                null,
                null
            });
            Assert.IsTrue(mappedPastExpiry.ExpiresAtUtc > DateTime.UtcNow);

            var mappedOverMaxExpiry = new Environment();
            mapMethod.Invoke(null, new object?[]
            {
                new EnvironmentApiModel
                {
                    EnvironmentName = "eph-max-exp",
                    IsEphemeral = true,
                    ExpiresAtUtc = DateTime.UtcNow.AddDays(30),
                    Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "owner", EnvironmentOwnerId = "pid-1" }
                },
                mappedOverMaxExpiry,
                true,
                1440,
                240,
                null,
                null
            });
            Assert.IsTrue(mappedOverMaxExpiry.ExpiresAtUtc <= DateTime.UtcNow.AddMinutes(1441));

            var mappedNonEphCreation = new Environment();
            mapMethod.Invoke(null, new object?[]
            {
                new EnvironmentApiModel
                {
                    EnvironmentName = "std-new",
                    IsEphemeral = false,
                    Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "owner", EnvironmentOwnerId = "pid-1" }
                },
                mappedNonEphCreation,
                true,
                1440,
                240,
                null,
                null
            });
            Assert.IsNull(mappedNonEphCreation.ExpiresAtUtc);

            // B5: MapToEnvironment on existing environment (Id > 0) does NOT overwrite ephemeral fields
            var existingNonEph = new Environment { Id = 42, IsEphemeral = false, EnvironmentTier = null, TemplateId = null };
            mapMethod.Invoke(null, new object?[]
            {
                new EnvironmentApiModel
                {
                    EnvironmentId = 42,
                    EnvironmentName = "normal-env",
                    IsEphemeral = true,
                    EnvironmentTier = "ephemeral",
                    TemplateId = 9,
                    ExpiresAtUtc = newExpiry,
                    EphemeralState = EphemeralEnvironmentStates.Ready,
                    Details = new EnvironmentDetailsApiModel { EnvironmentOwner = "owner" }
                },
                existingNonEph,
                false,
                1440,
                240,
                null,
                null
            });
            Assert.IsFalse(existingNonEph.IsEphemeral);
            Assert.IsNull(existingNonEph.EnvironmentTier);
            Assert.IsNull(existingNonEph.TemplateId);
            Assert.IsNull(existingNonEph.ExpiresAtUtc);
            Assert.IsNull(existingNonEph.EphemeralState);
        }

        [TestMethod]
        public void RequestsPersistentSource_TerraformAutoApproveAndProvenanceDeregistration_CoversAllBranches()
        {
            var requests = new List<DeploymentRequest>
            {
                new() { Id = 10, Status = DeploymentRequestStatus.Running.ToString() },
                new() { Id = 11, Status = DeploymentRequestStatus.WaitingConfirmation.ToString() },
                new() { Id = 12, Status = DeploymentRequestStatus.Completed.ToString() }
            };
            var results = new List<DeploymentResult>
            {
                new()
                {
                    Id = 100,
                    Status = DeploymentResultStatus.WaitingConfirmation.ToString(),
                    DeploymentRequest = requests[0],
                    Component = new Component { Id = 7, Name = "Infra-Postgres" }
                },
                new()
                {
                    Id = 101,
                    Status = DeploymentResultStatus.WaitingConfirmation.ToString(),
                    DeploymentRequest = requests[1],
                    Component = new Component { Id = 8, Name = "Infra-Kafka" }
                },
                new()
                {
                    Id = 102,
                    Status = DeploymentResultStatus.Running.ToString(),
                    DeploymentRequest = requests[0],
                    Component = new Component { Id = 9, Name = "Infra-Redis" }
                }
            };
            var approvals = new List<TerraformPlanApproval>();
            var receipts = new List<TerraformDeploymentReceipt>();
            var outcomes = new List<TerraformDeploymentOutcome>();
            var provenance = new List<TerraformInventoryProvenance>
            {
                new()
                {
                    ComponentId = 7,
                    EnvironmentId = 50,
                    CloudResourceId = 301,
                    DatabaseId = 401,
                    FirstSeenResultId = 90,
                    LastSeenResultId = 100,
                    LastSeenAt = DateTimeOffset.UtcNow,
                    ResourceIdentifier = "azurerm_postgresql.db",
                    ReconciliationState = "Observed",
                    Revision = 1
                },
                new()
                {
                    ComponentId = 8,
                    EnvironmentId = 50,
                    CloudResourceId = 302,
                    DatabaseId = null,
                    FirstSeenResultId = 200,
                    LastSeenResultId = 201,
                    LastSeenAt = DateTimeOffset.UtcNow,
                    ResourceIdentifier = "aiven_kafka_topic.t",
                    ReconciliationState = "Observed",
                    Revision = 1
                }
            };

            var requestsSet = CreateMockDbSet(requests);
            var resultsSet = CreateMockDbSet(results);
            var approvalsSet = CreateMockDbSet(approvals);
            var receiptsSet = CreateMockDbSet(receipts);
            var outcomesSet = CreateMockDbSet(outcomes);
            var provenanceSet = CreateMockDbSet(provenance);
            var context = Substitute.For<IDeploymentContext>();
            context.DeploymentRequests.Returns(requestsSet);
            context.DeploymentResults.Returns(resultsSet);
            context.TerraformPlanApprovals.Returns(approvalsSet);
            context.TerraformDeploymentReceipts.Returns(receiptsSet);
            context.TerraformDeploymentOutcomes.Returns(outcomesSet);
            context.TerraformInventoryProvenance.Returns(provenanceSet);

            using var dummyContext = CreateContextWithoutEnsureCreated();
            var dbFacade = new TestDatabaseFacade(dummyContext);
            context.Database.Returns(dbFacade);

            var factory = Substitute.For<IDeploymentContextFactory>();
            factory.GetContext().Returns(_ => context);

            var sut = new RequestsPersistentSource(
                factory,
                Substitute.For<IClaimsPrincipalReader>());

            // 1. SaveTerraformDeploymentReceipt defaults blank Operation to "Plan" and preserves "Destroy"
            var planReceipt = new TerraformDeploymentReceipt { DeploymentResultId = 100, Operation = "" };
            sut.SaveTerraformDeploymentReceipt(planReceipt);
            Assert.AreEqual("Plan", planReceipt.Operation);

            var destroyReceipt = new TerraformDeploymentReceipt { DeploymentResultId = 101, Operation = "Destroy" };
            sut.SaveTerraformDeploymentReceipt(destroyReceipt);
            Assert.AreEqual("Destroy", destroyReceipt.Operation);

            // 2. TryConfirmTerraformPlan validation & auto-approve on Running parent request
            var result100 = new DeploymentResultApiModel { Id = 100, RequestId = 10, Status = "WaitingConfirmation" };
            Assert.Throws<ArgumentException>(() => sut.TryConfirmTerraformPlan(result100, new TerraformPlanApproval { ApprovedBy = "" }));
            Assert.Throws<ArgumentException>(() => sut.TryConfirmTerraformPlan(result100, new TerraformPlanApproval
            {
                DeploymentResultId = 999,
                DeploymentRequestId = 10,
                ApprovedBy = "user"
            }));

            // Manual approval fails when parent request is Running (not WaitingConfirmation/Confirmed)
            Assert.IsFalse(sut.TryConfirmTerraformPlan(result100, new TerraformPlanApproval
            {
                DeploymentResultId = 100,
                DeploymentRequestId = 10,
                ConfirmedBy = "human-reviewer"
            }));

            // Ephemeral auto-approval succeeds while parent request is Running and keeps parent Running
            Assert.IsTrue(sut.TryConfirmTerraformPlan(result100, new TerraformPlanApproval
            {
                DeploymentResultId = 100,
                DeploymentRequestId = 10,
                ConfirmedBy = TerraformPlanApproval.EphemeralAutoApproveActor,
                PlanSha256 = "p",
                SourceSha256 = "s",
                PlanContentSha256 = "c"
            }));
            Assert.AreEqual(DeploymentRequestStatus.Running.ToString(), requests[0].Status);
            Assert.AreEqual(DeploymentResultStatus.Confirmed.ToString(), result100.Status);

            // Result not in WaitingConfirmation returns false
            var result102 = new DeploymentResultApiModel { Id = 102, RequestId = 10, Status = "Running" };
            Assert.IsFalse(sut.TryConfirmTerraformPlan(result102, new TerraformPlanApproval
            {
                DeploymentResultId = 102,
                DeploymentRequestId = 10,
                ConfirmedBy = TerraformPlanApproval.EphemeralAutoApproveActor
            }));

            // Manual approval on WaitingConfirmation transitions parent to Confirmed
            var result101 = new DeploymentResultApiModel { Id = 101, RequestId = 11, Status = "WaitingConfirmation" };
            Assert.IsTrue(sut.TryConfirmTerraformPlan(result101, new TerraformPlanApproval
            {
                DeploymentResultId = 101,
                DeploymentRequestId = 11,
                ConfirmedBy = "human-reviewer"
            }));
            Assert.AreEqual(DeploymentRequestStatus.Confirmed.ToString(), requests[1].Status);

            // 2b. UpdateRequestStatus(requestId, status, user, CancelledTime) atomic cancellation & terminal status guard
            var cancelReqRunning = new DeploymentRequest { Id = 910, Status = DeploymentRequestStatus.Running.ToString() };
            var cancelReqPending = new DeploymentRequest { Id = 911, Status = DeploymentRequestStatus.Pending.ToString() };
            var cancelReqCompleted = new DeploymentRequest { Id = 912, Status = DeploymentRequestStatus.Completed.ToString() };
            requests.AddRange(new[] { cancelReqRunning, cancelReqPending, cancelReqCompleted });
            var cancelTimestamp = DateTimeOffset.UtcNow;
            sut.UpdateRequestStatus(910, DeploymentRequestStatus.Cancelled, "reaper", cancelTimestamp);
            Assert.AreEqual(DeploymentRequestStatus.Cancelling.ToString(), cancelReqRunning.Status);
            sut.UpdateRequestStatus(911, DeploymentRequestStatus.Cancelling, "reaper", cancelTimestamp);
            Assert.AreEqual(DeploymentRequestStatus.Cancelling.ToString(), cancelReqPending.Status);
            cancelReqPending.Status = DeploymentRequestStatus.Pending.ToString();
            sut.UpdateRequestStatus(911, DeploymentRequestStatus.Cancelled, "reaper", cancelTimestamp);
            Assert.AreEqual(DeploymentRequestStatus.Cancelled.ToString(), cancelReqPending.Status);
            sut.UpdateRequestStatus(912, DeploymentRequestStatus.Cancelled, "reaper", cancelTimestamp);
            Assert.AreEqual(DeploymentRequestStatus.Completed.ToString(), cancelReqCompleted.Status);
            requests.RemoveAll(r => r.Id >= 910 && r.Id <= 912);

            // 3. GetTerraformInventoryForEnvironment & DeleteTerraformInventoryProvenance
            Assert.AreEqual(2, sut.GetTerraformInventoryForEnvironment(50).Count);
            Assert.AreEqual(1, sut.GetTerraformInventoryForEnvironment(50, 100).Count);
            Assert.AreEqual(1, sut.GetTerraformInventoryForEnvironment(50, 200).Count);

            // Delete with non-matching resultId (rows.Count == 0)
            sut.DeleteTerraformInventoryProvenance(50, 999);
            Assert.AreEqual(2, provenance.Count);

            // Delete with deploymentResultId matching result 100 (has ComponentId = 7)
            sut.DeleteTerraformInventoryProvenance(50, 100);
            Assert.AreEqual(1, provenance.Count);

            // Delete with deploymentResultId where DeploymentResult is not in table (componentId == null branch)
            sut.DeleteTerraformInventoryProvenance(50, 200);
            Assert.AreEqual(0, provenance.Count);

            // Archived DeploymentResults fallback to TerraformDeploymentReceipts for componentId, targetProject, and otherProjectResultIds
            provenance.Add(new TerraformInventoryProvenance
            {
                ComponentId = 7,
                EnvironmentId = 50,
                CloudResourceId = 310,
                FirstSeenResultId = 500,
                LastSeenResultId = 500
            });
            provenance.Add(new TerraformInventoryProvenance
            {
                ComponentId = 7,
                EnvironmentId = 50,
                CloudResourceId = 311,
                FirstSeenResultId = 501,
                LastSeenResultId = 501
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentResultId = 500,
                DeploymentRequestId = 9000,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ProjectName = "ArchivedProjA",
                ComponentId = 7,
                ComponentName = "Infra-Postgres",
                Operation = "Apply"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentResultId = 501,
                DeploymentRequestId = 9001,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ProjectName = "ArchivedProjB",
                ComponentId = 7,
                ComponentName = "Infra-Postgres",
                Operation = "Destroy"
            });
            var archivedProjBInventory = sut.GetTerraformInventoryForEnvironment(50, 501);
            Assert.AreEqual(1, archivedProjBInventory.Count);
            Assert.AreEqual(311, archivedProjBInventory[0].CloudResourceId);
            sut.DeleteTerraformInventoryProvenance(50, 501);
            Assert.AreEqual(1, provenance.Count);
            Assert.AreEqual(310, provenance[0].CloudResourceId);
            provenance.Clear();
            receipts.RemoveAll(r => r.DeploymentResultId is 500 or 501);

            // Re-add and delete all for environment (deploymentResultId == null branch)
            provenance.Add(new TerraformInventoryProvenance { ComponentId = 8, EnvironmentId = 50, CloudResourceId = 302 });
            sut.DeleteTerraformInventoryProvenance(50);
            Assert.AreEqual(0, provenance.Count);

            // 4. GetProvisionedComponentIdsForEnvironment & GetProvisionedProjectsForComponent
            Assert.AreEqual(0, sut.GetProvisionedComponentIdsForEnvironment(0).Count);
            Assert.AreEqual(0, sut.GetProvisionedProjectsForComponent(0, 7).Count);
            Assert.AreEqual(0, sut.GetProvisionedProjectsForComponent(50, 0).Count);
            var catalogInputsList = new List<CatalogEnvironmentInputs>
            {
                new() { EnvironmentId = 50, ComponentId = 15 }
            };
            var catalogInputsSet = CreateMockDbSet(catalogInputsList);
            context.CatalogEnvironmentInputs.Returns(catalogInputsSet);
            requests[0].Project = "ProjA";
            requests[1].Project = "ProjB";
            requests[2].Project = "";
            provenance.Add(new TerraformInventoryProvenance
            {
                ComponentId = 8,
                EnvironmentId = 50,
                CloudResourceId = 302,
                FirstSeenResultId = 101,
                LastSeenResultId = 101
            });
            provenance.Add(new TerraformInventoryProvenance
            {
                ComponentId = 8,
                EnvironmentId = 50,
                CloudResourceId = 303,
                FirstSeenResultId = 999,
                LastSeenResultId = 999
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentResultId = 100,
                DeploymentRequestId = 10,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ComponentId = 7,
                ComponentName = "Infra-Postgres",
                Operation = "Plan"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentResultId = 102,
                DeploymentRequestId = 10,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ComponentId = 7,
                ComponentName = "Infra-Postgres",
                Operation = "Plan"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentResultId = 103,
                DeploymentRequestId = 12,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ComponentId = 7,
                ComponentName = "Infra-Postgres",
                Operation = "Plan"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentResultId = 104,
                DeploymentRequestId = 999,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ProjectName = "ArchivedProj",
                ComponentId = 9,
                ComponentName = "Infra-Orphan",
                Operation = "Plan"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentResultId = 105,
                DeploymentRequestId = 999,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ProjectName = "",
                ComponentId = 0,
                ComponentName = "InvalidId",
                Operation = "Plan"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentResultId = 106,
                DeploymentRequestId = 999,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ProjectName = "ProjB",
                ComponentId = 7,
                ComponentName = "Infra-Postgres",
                Operation = "Plan"
            });
            provenance.Add(new TerraformInventoryProvenance
            {
                ComponentId = 10,
                EnvironmentId = 50,
                CloudResourceId = 399,
                FirstSeenResultId = 998,
                LastSeenResultId = 998
            });
            provenance.Add(new TerraformInventoryProvenance
            {
                ComponentId = 9,
                EnvironmentId = 50,
                CloudResourceId = 397,
                FirstSeenResultId = 104,
                LastSeenResultId = 104
            });
            provenance.Add(new TerraformInventoryProvenance
            {
                ComponentId = 8,
                EnvironmentId = 50,
                CloudResourceId = 398,
                FirstSeenResultId = 101,
                LastSeenResultId = 101
            });

            var provisionedIds = sut.GetProvisionedComponentIdsForEnvironment(50);
            CollectionAssert.AreEqual(new[] { 7, 9, 7, 8, 10 }, provisionedIds.ToArray());
            CollectionAssert.AreEqual(new[] { "ProjA", "ProjB" }, sut.GetProvisionedProjectsForComponent(50, 7).ToArray());
            CollectionAssert.AreEquivalent(new[] { "ProjB" }, sut.GetProvisionedProjectsForComponent(50, 8).ToArray());
            CollectionAssert.AreEqual(new[] { "ArchivedProj" }, sut.GetProvisionedProjectsForComponent(50, 9).ToArray());
            Assert.AreEqual(0, sut.GetProvisionedProjectsForComponent(50, 10).Count);
            Assert.AreEqual(6, sut.GetTerraformReceiptsForEnvironment("eph-50").Count);

            // Cross-project provenance exclusion on GetTerraformInventoryForEnvironment and DeleteTerraformInventoryProvenance
            provenance.Add(new TerraformInventoryProvenance
            {
                ComponentId = 7,
                EnvironmentId = 50,
                CloudResourceId = 304,
                FirstSeenResultId = 100,
                LastSeenResultId = 100
            });
            provenance.Add(new TerraformInventoryProvenance
            {
                ComponentId = 7,
                EnvironmentId = 50,
                CloudResourceId = 305,
                FirstSeenResultId = 105,
                LastSeenResultId = 105
            });
            results.Add(new DeploymentResult
            {
                Id = 105,
                Status = DeploymentResultStatus.Running.ToString(),
                DeploymentRequest = requests[1],
                Component = new Component { Id = 7, Name = "Infra-Postgres" }
            });
            var projAInv = sut.GetTerraformInventoryForEnvironment(50, 100);
            Assert.AreEqual(1, projAInv.Count);
            Assert.AreEqual(304, projAInv[0].CloudResourceId);
            sut.DeleteTerraformInventoryProvenance(50, 100);
            Assert.IsFalse(provenance.Any(p => p.CloudResourceId == 304));
            Assert.IsTrue(provenance.Any(p => p.CloudResourceId == 305));

            // 5. EnsureEphemeralEnvironmentAcceptsSubmission & IsDestroyRequestXml & SubmitRequest guard
            var envEntities = new List<Environment>
            {
                new() { Id = 1, Name = "non-eph", IsEphemeral = false },
                new() { Id = 2, Name = "eph-ready", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Ready },
                new() { Id = 3, Name = "eph-tearingdown", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.TearingDown },
                new() { Id = 4, Name = "eph-torndown", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.TornDown }
            };
            var envDbSet = CreateMockDbSet(envEntities);
            context.Environments.Returns(envDbSet);

            Assert.IsFalse(RequestsPersistentSource.IsDestroyRequestXml(null));
            Assert.IsFalse(RequestsPersistentSource.IsDestroyRequestXml("   "));
            Assert.IsFalse(RequestsPersistentSource.IsDestroyRequestXml("<invalid-xml"));
            Assert.IsFalse(RequestsPersistentSource.IsDestroyRequestXml("<DeploymentRequestDetail><Properties><PropertyPair><Other>x</Other></PropertyPair><PropertyPair><Name>TerraformOperation</Name><Value>Plan</Value></PropertyPair><PropertyPair><Name>IsDestroy</Name><Value>false</Value></PropertyPair></Properties></DeploymentRequestDetail>"));
            Assert.IsTrue(RequestsPersistentSource.IsDestroyRequestXml("<DeploymentRequestDetail><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair></Properties></DeploymentRequestDetail>"));
            Assert.IsTrue(RequestsPersistentSource.IsDestroyRequestXml("<DeploymentRequestDetail><Properties><PropertyPair><Name>IsDestroy</Name><Value>true</Value></PropertyPair></Properties></DeploymentRequestDetail>"));
            Assert.IsNull(RequestsPersistentSource.TryGetExpectedEphemeralEnvironmentId(null));
            Assert.AreEqual(2, RequestsPersistentSource.TryGetExpectedEphemeralEnvironmentId("<DeploymentRequestDetail><Properties><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>2</Value></PropertyPair></Properties></DeploymentRequestDetail>"));
            Assert.IsFalse(RequestsPersistentSource.HasLifecycleTargetStatePropertyXml(null));
            Assert.IsFalse(RequestsPersistentSource.HasLifecycleTargetStatePropertyXml("   "));
            Assert.IsFalse(RequestsPersistentSource.HasLifecycleTargetStatePropertyXml("<invalid-xml"));
            Assert.IsFalse(RequestsPersistentSource.HasLifecycleTargetStatePropertyXml("<DeploymentRequestDetail><Properties><PropertyPair><Other>x</Other></PropertyPair><PropertyPair><Name>Env</Name><Value>Dev</Value></PropertyPair></Properties></DeploymentRequestDetail>"));
            Assert.IsTrue(RequestsPersistentSource.HasLifecycleTargetStatePropertyXml("<DeploymentRequestDetail><Properties><PropertyPair><Name>EphemeralTargetState</Name><Value>Ready</Value></PropertyPair></Properties></DeploymentRequestDetail>"));
            Assert.IsTrue(RequestsPersistentSource.HasLifecycleTargetStatePropertyXml("<DeploymentRequestDetail><Properties><PropertyPair><Name>DeferredValidationComponents</Name><Value>1</Value></PropertyPair></Properties></DeploymentRequestDetail>"));
            Assert.IsTrue(RequestsPersistentSource.HasLifecycleTargetStatePropertyXml("<DeploymentRequestDetail><Properties><PropertyPair><Name>RunValidationRequest</Name><Value>true</Value></PropertyPair></Properties></DeploymentRequestDetail>"));
            Assert.AreEqual(2, RequestsPersistentSource.TryGetExpectedEphemeralEnvironmentId(RequestsPersistentSource.StampEphemeralEnvironmentIdXml(null, 2)));
            Assert.AreEqual(2, RequestsPersistentSource.TryGetExpectedEphemeralEnvironmentId(RequestsPersistentSource.StampEphemeralEnvironmentIdXml("<DeploymentRequestDetail><Properties><PropertyPair><Name>Custom</Name><Value>1</Value></PropertyPair></Properties></DeploymentRequestDetail>", 2)));

            RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(context, new DeploymentRequest { Environment = "" });
            RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(context, new DeploymentRequest { Environment = "non-eph" });
            var unstampedReadyReq = new DeploymentRequest { Environment = "eph-ready", RequestDetails = "" };
            RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(context, unstampedReadyReq);
            Assert.AreEqual(2, RequestsPersistentSource.TryGetExpectedEphemeralEnvironmentId(unstampedReadyReq.RequestDetails));
            Assert.Throws<InvalidOperationException>(() =>
                RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(context, new DeploymentRequest
                {
                    Environment = "non-eph",
                    RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair></Properties></DeploymentRequestDetail>"
                }));
            Assert.Throws<InvalidOperationException>(() =>
                RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(context, new DeploymentRequest
                {
                    Environment = "non-eph",
                    RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>EphemeralTargetState</Name><Value>Ready</Value></PropertyPair></Properties></DeploymentRequestDetail>"
                }));
            RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(context, new DeploymentRequest
            {
                Environment = "eph-ready",
                RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>2</Value></PropertyPair></Properties></DeploymentRequestDetail>"
            });
            RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(context, new DeploymentRequest
            {
                Environment = "eph-ready",
                RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>2</Value></PropertyPair><PropertyPair><Name>EphemeralTargetState</Name><Value>Ready</Value></PropertyPair></Properties></DeploymentRequestDetail>"
            });
            RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(
                new Environment { Id = 0, Name = "eph-zero", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.TearingDown },
                new DeploymentRequest
                {
                    Environment = "eph-zero",
                    RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair></Properties></DeploymentRequestDetail>"
                });
            Assert.Throws<InvalidOperationException>(() =>
                RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(context, new DeploymentRequest { Environment = "missing-deleted-env" }));
            Assert.Throws<InvalidOperationException>(() =>
                RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(context, new DeploymentRequest
                {
                    Environment = "eph-ready",
                    RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>999</Value></PropertyPair></Properties></DeploymentRequestDetail>"
                }));
            Assert.Throws<InvalidOperationException>(() =>
                RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(context, new DeploymentRequest
                {
                    Environment = "eph-tearingdown",
                    RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair></Properties></DeploymentRequestDetail>"
                }));
            Assert.Throws<InvalidOperationException>(() =>
                RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(context, new DeploymentRequest
                {
                    Environment = "eph-ready",
                    RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>2</Value></PropertyPair></Properties></DeploymentRequestDetail>"
                }));
            Assert.Throws<InvalidOperationException>(() =>
                RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(
                    new Environment { Id = 3, Name = "eph-prod-td", IsEphemeral = true, IsProd = true, EphemeralState = EphemeralEnvironmentStates.TearingDown },
                    new DeploymentRequest
                    {
                        Environment = "eph-prod-td",
                        RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>3</Value></PropertyPair></Properties></DeploymentRequestDetail>"
                    }));
            RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(context, new DeploymentRequest
            {
                Environment = "eph-tearingdown",
                RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>3</Value></PropertyPair></Properties></DeploymentRequestDetail>"
            });
            Assert.Throws<InvalidOperationException>(() =>
                RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(context, new DeploymentRequest { Environment = "eph-torndown" }));
            Assert.Throws<InvalidOperationException>(() =>
                RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(
                    new Environment { Id = 5, Name = "eph-prov", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Provisioning },
                    new DeploymentRequest { Environment = "eph-prov" }));
            Assert.Throws<InvalidOperationException>(() =>
                RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(
                    new Environment { Id = 6, Name = "eph-testing", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Testing },
                    new DeploymentRequest { Environment = "eph-testing" }));
            RequestsPersistentSource.EnsureEphemeralEnvironmentAcceptsSubmission(
                new Environment { Id = 5, Name = "eph-prov", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Provisioning },
                new DeploymentRequest
                {
                    Environment = "eph-prov",
                    RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>5</Value></PropertyPair><PropertyPair><Name>EphemeralTargetState</Name><Value>Ready</Value></PropertyPair></Properties></DeploymentRequestDetail>"
                });
            Assert.Throws<InvalidOperationException>(() =>
                sut.SubmitRequest(new DeploymentRequest { Environment = "eph-tearingdown", RequestDetails = "" }));
            Assert.Throws<InvalidOperationException>(() =>
                RequestsPersistentSource.CaptureDefinitions(context, new DeploymentRequest { Environment = "eph-torndown", RequestDetails = "" }));

            // 6. GetLatestAppliedRequestForEnvironment & BackfillRequestBuildMetadata
            Assert.IsNull(sut.GetLatestAppliedRequestForEnvironment(""));
            Assert.IsNull(sut.GetLatestAppliedRequestForEnvironment("   "));
            requests.Add(new DeploymentRequest
            {
                Id = 501,
                Environment = "eph-50",
                Project = "Traveler",
                Status = DeploymentRequestStatus.Completed.ToString(),
                BuildNumber = "cat-1",
                RequestDetails = "<DeploymentRequestDetail><BuildDetail><Uri>dorc-catalog://bundled</Uri><DropLocation>catalog://bundled</DropLocation></BuildDetail></DeploymentRequestDetail>"
            });
            requests.Add(new DeploymentRequest
            {
                Id = 502,
                Environment = "eph-50",
                Project = "Traveler",
                Status = DeploymentRequestStatus.Completed.ToString(),
                BuildNumber = "20260401.2",
                RequestDetails = "<DeploymentRequestDetail><BuildDetail><Uri>vstfs:///Build/Build/502</Uri><DropLocation>\\\\drop\\502</DropLocation></BuildDetail><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair></Properties></DeploymentRequestDetail>"
            });
            requests.Add(new DeploymentRequest
            {
                Id = 503,
                Environment = "eph-50",
                Project = "Traveler",
                Status = DeploymentRequestStatus.Completed.ToString(),
                BuildNumber = "20260401.3",
                RequestDetails = "<DeploymentRequestDetail><BuildDetail><Uri>vstfs:///Build/Build/503</Uri><DropLocation>\\\\drop\\503</DropLocation></BuildDetail></DeploymentRequestDetail>"
            });
            requests.Add(new DeploymentRequest
            {
                Id = 504,
                Environment = "eph-50",
                Project = "Traveler",
                BuildNumber = "20260401.4",
                RequestDetails = "<DeploymentRequestDetail><BuildDetail><DropLocation>\\\\drop\\504</DropLocation></BuildDetail></DeploymentRequestDetail>"
            });
            requests.Add(new DeploymentRequest
            {
                Id = 505,
                Environment = "eph-50-empty",
                Project = "Traveler",
                RequestDetails = ""
            });
            requests.Add(new DeploymentRequest
            {
                Id = 506,
                Environment = "eph-50",
                Project = "Traveler",
                Status = "Cancelled",
                BuildNumber = "20260401.6",
                RequestDetails = "<DeploymentRequestDetail><BuildDetail><Uri>vstfs:///Build/Build/506</Uri><DropLocation>\\\\drop\\506</DropLocation></BuildDetail></DeploymentRequestDetail>"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentRequestId = 99999,
                DeploymentResultId = 606,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ComponentId = 7,
                ComponentName = "Infra-Postgres",
                Operation = "Plan"
            });
            requests.Add(new DeploymentRequest
            {
                Id = 507,
                Project = "OtherProject",
                Environment = "eph-50",
                Status = DeploymentRequestStatus.Completed.ToString(),
                BuildNumber = "20260401.7",
                RequestDetails = "<DeploymentRequestDetail><BuildDetail><Uri>vstfs:///Build/Build/507</Uri><DropLocation>\\\\drop\\507</DropLocation></BuildDetail></DeploymentRequestDetail>"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentRequestId = 507,
                DeploymentResultId = 607,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ComponentId = 7,
                ComponentName = "Infra-Postgres",
                Operation = "Plan"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentRequestId = 501,
                DeploymentResultId = 605,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ComponentId = 7,
                ComponentName = "Infra-Postgres",
                Operation = "Plan"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentRequestId = 503,
                DeploymentResultId = 603,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ComponentId = 7,
                ComponentName = "Infra-Postgres",
                Operation = "Plan"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentRequestId = 506,
                DeploymentResultId = 604,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ComponentId = 7,
                ComponentName = "Infra-Postgres",
                Operation = "Plan"
            });
            var byReceipt = sut.GetLatestAppliedRequestForEnvironment("eph-50", "Traveler", 7);
            Assert.IsNotNull(byReceipt);
            Assert.AreEqual(503, byReceipt!.Id);
            var byReceiptNullProj = sut.GetLatestAppliedRequestForEnvironment("eph-50", null, 7);
            Assert.IsNotNull(byReceiptNullProj);
            Assert.AreEqual(507, byReceiptNullProj!.Id);

            // Component without receipt falls back to candidate scan
            var byScan = sut.GetLatestAppliedRequestForEnvironment("eph-50", "Traveler", 99);
            Assert.IsNotNull(byScan);
            Assert.AreEqual(504, byScan!.Id);
            var byNullProject = sut.GetLatestAppliedRequestForEnvironment("eph-50", null, null);
            Assert.IsNotNull(byNullProject);
            Assert.IsNull(sut.GetLatestAppliedRequestForEnvironment("eph-50", "NonExistentProject", 0));

            // When a Cancelled request (506, result 604) has a recorded TerraformDeploymentOutcome or Operation == "Apply", it is retained
            outcomes.Add(new TerraformDeploymentOutcome { DeploymentResultId = 604, ApplyOutcome = "Succeeded" });
            var byAppliedCancelledReceipt = sut.GetLatestAppliedRequestForEnvironment("eph-50", "Traveler", 7);
            Assert.IsNotNull(byAppliedCancelledReceipt);
            Assert.AreEqual(506, byAppliedCancelledReceipt!.Id);
            var byAppliedCancelledScan = sut.GetLatestAppliedRequestForEnvironment("eph-50", "Traveler", 99);
            Assert.IsNotNull(byAppliedCancelledScan);
            Assert.AreEqual(506, byAppliedCancelledScan!.Id);
            outcomes.RemoveAll(o => o.DeploymentResultId == 604);
            receipts.Single(r => r.DeploymentResultId == 604).Operation = "Apply";
            var byApplyOpCancelledReceipt = sut.GetLatestAppliedRequestForEnvironment("eph-50", "Traveler", 7);
            Assert.IsNotNull(byApplyOpCancelledReceipt);
            Assert.AreEqual(506, byApplyOpCancelledReceipt!.Id);
            var byApplyOpCancelledScan = sut.GetLatestAppliedRequestForEnvironment("eph-50", "Traveler", 99);
            Assert.IsNotNull(byApplyOpCancelledScan);
            Assert.AreEqual(506, byApplyOpCancelledScan!.Id);
            receipts.Single(r => r.DeploymentResultId == 604).Operation = "Plan";
            outcomes.Add(new TerraformDeploymentOutcome { DeploymentResultId = 604, ApplyOutcome = "Succeeded" });

            // BackfillRequestBuildMetadata covers guard branches, missing request, empty RequestDetails, and partial/full updates
            sut.BackfillRequestBuildMetadata(0, "u", "d", "n");
            sut.BackfillRequestBuildMetadata(501, null, " ", "");
            sut.BackfillRequestBuildMetadata(99999, "u", "d", "n");
            sut.BackfillRequestBuildMetadata(505, "vstfs:///Build/Build/777", null, null);
            Assert.AreEqual("vstfs:///Build/Build/777", requests.Single(r => r.Id == 505).BuildUri);
            sut.BackfillRequestBuildMetadata(505, null, @"\\drop\777", "20260401.7");
            Assert.AreEqual("20260401.7", requests.Single(r => r.Id == 505).BuildNumber);
            StringAssert.Contains(requests.Single(r => r.Id == 505).RequestDetails, "<DropLocation>\\\\drop\\777</DropLocation>");

            // 7. GetProvisionedComponentDefinitionsForEnvironment & CaptureDestroyCatalogInputs & Destroy CaptureDefinitions fallback
            Assert.AreEqual(0, sut.GetProvisionedComponentDefinitionsForEnvironment(0).Count);
            Assert.AreEqual(0, sut.GetProvisionedComponentDefinitionsForEnvironment(99999).Count);
            envEntities.Add(new Environment { Id = 50, Name = "eph-50", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Ready });
            var projJson = System.Text.Json.JsonSerializer.Serialize(new ProjectApiModel
            {
                ProjectId = 1,
                ProjectName = "Traveler",
                TerraformStateBackends = new List<TerraformStateBackendApiModel>
                {
                    new() { EnvironmentId = 50, StorageAccount = "sa", ContainerName = "tf", SubscriptionId = "sub", ResourceGroup = "rg" }
                }
            });
            var tfDefJson = System.Text.Json.JsonSerializer.Serialize(new ComponentApiModel
            {
                ComponentId = 7,
                ComponentName = "DeletedTerraformComp",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog,
                TerraformTemplateName = "azure-vnet",
                TerraformTemplateVersion = "2.0.0"
            });
            var gitDefJson = System.Text.Json.JsonSerializer.Serialize(new ComponentApiModel
            {
                ComponentId = 8,
                ComponentName = "GitComp",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Git
            });
            var psDefJson = System.Text.Json.JsonSerializer.Serialize(new ComponentApiModel
            {
                ComponentId = 9,
                ComponentName = "PsComp",
                ComponentType = ComponentType.PowerShell
            });
            var requestDefs = new List<DeploymentRequestDefinition>
            {
                new()
                {
                    DeploymentRequestId = 501,
                    Ordinal = 0,
                    ProjectId = 1,
                    ComponentId = 7,
                    ComponentName = "DeletedTerraformComp",
                    DefinitionRevisionId = Guid.NewGuid(),
                    DefinitionRevision = "rev-1",
                    ProjectJson = projJson,
                    DefinitionJson = tfDefJson
                },
                new()
                {
                    DeploymentRequestId = 502,
                    Ordinal = 0,
                    ProjectId = 1,
                    ComponentId = 7,
                    ComponentName = "DeletedTerraformComp",
                    DefinitionRevisionId = Guid.NewGuid(),
                    DefinitionRevision = "rev-1",
                    ProjectJson = projJson,
                    DefinitionJson = tfDefJson
                },
                new()
                {
                    DeploymentRequestId = 503,
                    Ordinal = 0,
                    ProjectId = 1,
                    ComponentId = 7,
                    ComponentName = "DeletedTerraformComp",
                    DefinitionRevisionId = Guid.NewGuid(),
                    DefinitionRevision = "rev-1",
                    ProjectJson = projJson,
                    DefinitionJson = tfDefJson
                },
                new()
                {
                    DeploymentRequestId = 503,
                    Ordinal = 1,
                    ProjectId = 1,
                    ComponentId = 9,
                    ComponentName = "PsComp",
                    DefinitionRevisionId = Guid.NewGuid(),
                    DefinitionRevision = "rev-2",
                    ProjectJson = projJson,
                    DefinitionJson = psDefJson
                }
            };
            var requestDefsSet = CreateMockDbSet(requestDefs);
            context.DeploymentRequestDefinitions.Returns(requestDefsSet);

            var pinnedDefs = sut.GetProvisionedComponentDefinitionsForEnvironment(50);
            Assert.HasCount(2, pinnedDefs);
            Assert.AreEqual("DeletedTerraformComp", pinnedDefs[0].Component.ComponentName);
            Assert.AreEqual("PsComp", pinnedDefs[1].Component.ComponentName);

            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentRequestId = 506,
                DeploymentResultId = 604,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ProjectName = "Traveler",
                ComponentId = 14,
                ComponentName = "PinnedCatComp",
                Operation = "Plan"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentRequestId = 506,
                DeploymentResultId = 609,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ProjectName = "OtherProject",
                ComponentId = 14,
                ComponentName = "PinnedCatComp",
                Operation = "Apply"
            });
            var propsSet = CreateMockDbSet(new List<Property>());
            var cfgValuesSet = CreateMockDbSet(new List<ConfigValue>());
            var catalogRequestInputsList = new List<CatalogRequestInputs>
            {
                new()
                {
                    DeploymentRequestId = 506,
                    ComponentId = 14,
                    TemplateName = "azure-vnet-pinned",
                    TemplateVersion = "0.9.5",
                    ConfigurationRevision = 2,
                    InputsJson = "{\"vnet_name\":\"pinned-req-vnet\"}"
                }
            };
            var catalogRequestInputsSet = CreateMockDbSet(catalogRequestInputsList);
            context.Properties.Returns(propsSet);
            context.ConfigValues.Returns(cfgValuesSet);
            context.CatalogRequestInputs.Returns(catalogRequestInputsSet);
            catalogInputsList.Add(new CatalogEnvironmentInputs
            {
                EnvironmentId = 50,
                ComponentId = 7,
                TemplateVersion = "1.0.0",
                Revision = 3,
                InputsJson = "{\"vnet_name\":\"eph-vnet\"}"
            });
            catalogInputsList.Add(new CatalogEnvironmentInputs
            {
                EnvironmentId = 50,
                ComponentId = 8,
                TemplateVersion = "1.5.0",
                Revision = 4,
                InputsJson = "{\"vnet_name\":\"restored-cat\"}"
            });
            var destroyDefs = new List<DeploymentRequestDefinition>
            {
                new() { ComponentId = 14, DefinitionJson = gitDefJson },
                new() { ComponentId = 7, DefinitionJson = tfDefJson },
                new() { ComponentId = 15, DefinitionJson = tfDefJson },
                new() { ComponentId = 16, DefinitionJson = tfDefJson },
                new() { ComponentId = 8, DefinitionJson = gitDefJson },
                new() { ComponentId = 999, DefinitionJson = gitDefJson }
            };
            var destroySnapshots = RequestsPersistentSource.CaptureDestroyCatalogInputs(
                context,
                new DeploymentRequest { Environment = "eph-50", Project = "Traveler" },
                destroyDefs);
            Assert.AreEqual(5, destroySnapshots.Count);
            Assert.AreEqual("0.9.5", destroySnapshots[0].TemplateVersion);
            Assert.AreEqual("azure-vnet-pinned", destroySnapshots[0].TemplateName);
            Assert.AreEqual("1.0.0", destroySnapshots[1].TemplateVersion);
            Assert.AreEqual("2.0.0", destroySnapshots[2].TemplateVersion);
            Assert.AreEqual("2.0.0", destroySnapshots[3].TemplateVersion);
            Assert.AreEqual("1.5.0", destroySnapshots[4].TemplateVersion);
            Assert.AreEqual("GitComp", destroySnapshots[4].TemplateName);

            // Confirmed apply on 604 + retry 6100 cancelled before runner started (NotStarted / NotAttempted) preserves 604's inputs (0.9.5), whereas 6100 FailedOrUnknown / RunningOrUnknown requires reconciliation
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentRequestId = 599,
                DeploymentResultId = 6100,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ProjectName = "Traveler",
                ComponentId = 14,
                ComponentName = "PinnedCatComp",
                Operation = "Plan"
            });
            catalogRequestInputsList.Add(new CatalogRequestInputs
            {
                DeploymentRequestId = 599,
                ComponentId = 14,
                TemplateName = "azure-vnet-unapplied",
                TemplateVersion = "9.9.9",
                ConfigurationRevision = 9,
                InputsJson = "{\"vnet_name\":\"unapplied-retry-vnet\"}"
            });
            outcomes.Add(new TerraformDeploymentOutcome { DeploymentResultId = 6100, ApplyOutcome = TerraformDeploymentOutcome.ApplyNotStarted });
            var confirmedWithNotStartedRetry = RequestsPersistentSource.CaptureDestroyCatalogInputs(
                context,
                new DeploymentRequest { Environment = "eph-50", Project = "Traveler" },
                destroyDefs);
            Assert.AreEqual(5, confirmedWithNotStartedRetry.Count);
            Assert.AreEqual("0.9.5", confirmedWithNotStartedRetry[0].TemplateVersion);
            Assert.AreEqual("azure-vnet-pinned", confirmedWithNotStartedRetry[0].TemplateName);

            outcomes.Single(o => o.DeploymentResultId == 6100).ApplyOutcome = "NotAttempted";
            var confirmedWithNotAttemptedRetry = RequestsPersistentSource.CaptureDestroyCatalogInputs(
                context,
                new DeploymentRequest { Environment = "eph-50", Project = "Traveler" },
                destroyDefs);
            Assert.AreEqual("0.9.5", confirmedWithNotAttemptedRetry[0].TemplateVersion);

            outcomes.Single(o => o.DeploymentResultId == 6100).ApplyOutcome = TerraformDeploymentOutcome.ApplyFailedOrUnknown;
            var reconcileEx = Assert.Throws<InvalidOperationException>(() =>
                RequestsPersistentSource.CaptureDestroyCatalogInputs(
                    context,
                    new DeploymentRequest { Environment = "eph-50", Project = "Traveler" },
                    destroyDefs));
            StringAssert.Contains(reconcileEx.Message, "Reconcile Terraform state");

            outcomes.Single(o => o.DeploymentResultId == 6100).ApplyOutcome = TerraformDeploymentOutcome.ApplyRunningOrUnknown;
            Assert.Throws<InvalidOperationException>(() =>
                RequestsPersistentSource.CaptureDestroyCatalogInputs(
                    context,
                    new DeploymentRequest { Environment = "eph-50", Project = "Traveler" },
                    destroyDefs));
            receipts.RemoveAll(r => r.DeploymentResultId == 6100);
            outcomes.RemoveAll(o => o.DeploymentResultId == 6100);
            var neverRanFallback = TerraformApplyReceiptSelection.SelectStateMutatingReceipt(
                new[] { (new TerraformDeploymentReceipt { DeploymentResultId = 1, Operation = "Plan" }, (string?)TerraformDeploymentOutcome.ApplyNotStarted) },
                allowNeverRanFallback: true);
            Assert.AreEqual(1, neverRanFallback?.DeploymentResultId);

            var noEnvSnapshots = RequestsPersistentSource.CaptureDestroyCatalogInputs(
                context,
                new DeploymentRequest { Environment = "missing-env" },
                new List<DeploymentRequestDefinition> { new() { ComponentId = 7, DefinitionJson = tfDefJson } });
            Assert.AreEqual(1, noEnvSnapshots.Count);
            Assert.AreEqual("2.0.0", noEnvSnapshots[0].TemplateVersion);

            // Array-valued EffectiveInputsJson on a pinned receipt must not throw JsonException and must preserve array entries
            var pinnedReceiptFor14 = receipts.First(r => r.ComponentId == 14);
            var originalEffectiveInputs = pinnedReceiptFor14.EffectiveInputsJson;
            pinnedReceiptFor14.EffectiveInputsJson = "{\"subnets\":[\"10.0.1.0/24\",\"10.0.2.0/24\"],\"vnet_name\":\"receipt-vnet\"}";
            var arrayDestroySnapshots = RequestsPersistentSource.CaptureDestroyCatalogInputs(
                context,
                new DeploymentRequest { Environment = "eph-50", Project = "Traveler" },
                new List<DeploymentRequestDefinition> { new() { ComponentId = 14, DefinitionJson = gitDefJson } });
            pinnedReceiptFor14.EffectiveInputsJson = originalEffectiveInputs;
            Assert.AreEqual(1, arrayDestroySnapshots.Count);
            StringAssert.Contains(arrayDestroySnapshots[0].InputsJson, "10.0.1.0/24");
            StringAssert.Contains(arrayDestroySnapshots[0].InputsJson, "receipt-vnet");

            // 8. CaptureDefinitions & SubmitRequest for normal and Destroy requests (including deleted component fallback)
            var travelerProjEntity = new Project
            {
                Id = 1,
                Name = "Traveler",
                TerraformStateBackendsJson = "[{\"EnvironmentId\":50,\"StorageAccount\":\"teststate\",\"ContainerName\":\"tfstate\",\"SubscriptionId\":\"11111111-1111-1111-1111-111111111111\",\"ResourceGroup\":\"rg-test\"}]"
            };
            var activeCatCompEntity = new Component
            {
                Id = 17,
                Name = "ActiveCatComp",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog,
                TerraformTemplateName = "azure-vnet",
                TerraformTemplateVersion = "2.0.0",
                IsEnabled = true,
                Projects = new List<Project> { travelerProjEntity }
            };
            catalogInputsList.Add(new CatalogEnvironmentInputs
            {
                EnvironmentId = 50,
                ComponentId = 17,
                TemplateVersion = "2.0.0",
                Revision = 1,
                InputsJson = "{\"vnet_name\":\"active-vnet\"}"
            });
            envEntities.Single(e => e.Id == 50).Projects.Add(travelerProjEntity);
            var projectsSet = CreateMockDbSet(new List<Project> { travelerProjEntity }, expressionOverride: ((IQueryable<Project>)dummyContext.Projects).Expression);
            var componentsSet = CreateMockDbSet(new List<Component> { activeCatCompEntity }, expressionOverride: ((IQueryable<Component>)dummyContext.Components).Expression);
            var revisionsSet = CreateMockDbSet(new List<DeploymentDefinitionRevision>());
            revisionsSet.Local.Returns(dummyContext.DeploymentDefinitionRevisions.Local);
            context.Projects.Returns(projectsSet);
            context.Components.Returns(componentsSet);
            context.DeploymentDefinitionRevisions.Returns(revisionsSet);
            requestsSet.Add(Arg.Any<DeploymentRequest>()).Returns(c =>
            {
                var req = c.Arg<DeploymentRequest>();
                req.Id = 900 + requests.Count;
                requests.Add(req);
                return dummyContext.Entry(req);
            });

            // Empty components or unknown non-prior component throws
            Assert.Throws<InvalidOperationException>(() =>
                RequestsPersistentSource.CaptureDefinitions(context, new DeploymentRequest
                {
                    Environment = "non-eph",
                    Project = "Traveler",
                    Components = ""
                }));
            Assert.Throws<InvalidOperationException>(() =>
                RequestsPersistentSource.CaptureDefinitions(context, new DeploymentRequest
                {
                    Environment = "eph-50",
                    Project = "Traveler",
                    Components = "UnknownComp"
                }));

            // Normal SubmitRequest (non-destroy)
            var submittedNormalId = sut.SubmitRequest(new DeploymentRequest
            {
                Environment = "eph-50",
                Project = "Traveler",
                Components = "ActiveCatComp",
                RequestDetails = "<DeploymentRequestDetail xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\"><ComponentsToSkip /></DeploymentRequestDetail>",
                RequestedTime = DateTimeOffset.UtcNow,
                UserName = "alice"
            });
            Assert.IsTrue(submittedNormalId > 0);

            // Destroy SubmitRequest with both active component and deleted component (from priorByName), testing both null and non-null RequestedTime/UserName
            var eph50 = envEntities.Single(e => e.Id == 50);
            eph50.EphemeralState = EphemeralEnvironmentStates.TearingDown;
            var destroyXml = "<DeploymentRequestDetail xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\"><ComponentsToSkip /><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>50</Value></PropertyPair></Properties></DeploymentRequestDetail>";
            var submittedDestroyId = sut.SubmitRequest(new DeploymentRequest
            {
                Environment = "eph-50",
                Project = "Traveler",
                Components = "ActiveCatComp|DeletedTerraformComp",
                RequestDetails = destroyXml,
                RequestedTime = null,
                UserName = null!
            });
            Assert.IsTrue(submittedDestroyId > 0);

            var capturedWithMeta = RequestsPersistentSource.CaptureDefinitions(context, new DeploymentRequest
            {
                Environment = "eph-50",
                Project = "Traveler",
                Components = "DeletedTerraformComp",
                RequestDetails = destroyXml,
                RequestedTime = DateTimeOffset.UtcNow,
                UserName = "reaper"
            });
            Assert.AreEqual(1, capturedWithMeta.Count);
            Assert.AreEqual("DeletedTerraformComp", capturedWithMeta[0].ComponentName);
            Assert.AreEqual("reaper", capturedWithMeta[0].SubmittedBy);

            var destroyWithExplicitIdsXml = "<DeploymentRequestDetail xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\"><ComponentsToSkip /><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair><PropertyPair><Name>DOrcDestroyComponentIds</Name><Value>7</Value></PropertyPair><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>50</Value></PropertyPair></Properties></DeploymentRequestDetail>";
            var capturedExplicitIds = RequestsPersistentSource.CaptureDefinitions(context, new DeploymentRequest
            {
                Environment = "eph-50",
                Project = "Traveler",
                Components = "ActiveCatComp|DeletedTerraformComp",
                RequestDetails = destroyWithExplicitIdsXml,
                RequestedTime = DateTimeOffset.UtcNow,
                UserName = "reaper"
            });
            Assert.AreEqual(1, capturedExplicitIds.Count);
            Assert.AreEqual(7, capturedExplicitIds[0].ComponentId);

            var destroyExplicitActiveXml = "<DeploymentRequestDetail xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\"><ComponentsToSkip /><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair><PropertyPair><Name>DOrcDestroyComponentIds</Name><Value>17</Value></PropertyPair><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>50</Value></PropertyPair></Properties></DeploymentRequestDetail>";
            var capturedExplicitActive = RequestsPersistentSource.CaptureDefinitions(context, new DeploymentRequest
            {
                Environment = "eph-50",
                Project = "Traveler",
                Components = "ActiveCatComp|DeletedTerraformComp",
                RequestDetails = destroyExplicitActiveXml,
                RequestedTime = DateTimeOffset.UtcNow,
                UserName = "reaper"
            });
            Assert.AreEqual(1, capturedExplicitActive.Count);
            Assert.AreEqual(17, capturedExplicitActive[0].ComponentId);

            // Historical component capture does NOT resurrect or mutate deleted rows in [deploy].[Component]
            Assert.IsFalse(context.Components.Any(c => c.Id == 7));

            // 9. GetProvisionedRequestPropertiesForEnvironment & RequestPropertyRedaction component-scoped names
            var tombstoneCompEntity = new Component { Id = 19, Name = "TombComp (deleted-19)", ComponentType = ComponentType.Terraform, IsEnabled = true };
            var cleanComponentsSet = CreateMockDbSet(new List<Component> { activeCatCompEntity, tombstoneCompEntity });
            context.Components.Returns(cleanComponentsSet);
            Assert.AreEqual(0, sut.GetProvisionedRequestPropertiesForEnvironment(99999).Count);
            requests.Single(r => r.Id == 502).Components = "Postgres|Redis|OldCatComp";
            requests.Single(r => r.Id == 502).RequestDetails =
                "<DeploymentRequestDetail xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\"><Properties>" +
                "<PropertyPair><Name>Redis:region</Name><Value>eu-west-1</Value><IsSensitive>false</IsSensitive></PropertyPair>" +
                "<PropertyPair><Name>region</Name><Value>global-region</Value><IsSensitive>false</IsSensitive></PropertyPair>" +
                "<PropertyPair><Name>unq_key</Name><Value>old-unq</Value><IsSensitive>false</IsSensitive></PropertyPair>" +
                "<PropertyPair><Name>Postgres:opaque_cred</Name><Value>old-s3cr3t</Value><IsSensitive>true</IsSensitive></PropertyPair>" +
                "<PropertyPair><Name>Redis:redis_cred</Name><Value>keep-s3cr3t</Value><IsSensitive>true</IsSensitive></PropertyPair>" +
                "<PropertyPair><Name>OldCatComp:cat_secret</Name><Value>renamed-s3cr3t</Value><IsSensitive>true</IsSensitive></PropertyPair>" +
                "</Properties></DeploymentRequestDetail>";
            requests.Single(r => r.Id == 503).Components = "Postgres";
            requests.Single(r => r.Id == 503).RequestDetails =
                "<DeploymentRequestDetail xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\"><Properties>" +
                "<PropertyPair><Name>EphemeralTargetState</Name><Value>Ready</Value><IsSensitive>false</IsSensitive></PropertyPair>" +
                "<PropertyPair><Name>Postgres:opaque_cred</Name><Value>s3cr3t</Value><IsSensitive>true</IsSensitive></PropertyPair>" +
                "<PropertyPair><Name>TrailingColon:</Name><Value>x</Value><IsSensitive>true</IsSensitive></PropertyPair>" +
                "</Properties></DeploymentRequestDetail>";
            outcomes.Add(new TerraformDeploymentOutcome { DeploymentResultId = 702, ApplyOutcome = "Succeeded" });
            outcomes.Add(new TerraformDeploymentOutcome { DeploymentResultId = 703, ApplyOutcome = "FailedOrUnknown" });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentResultId = 702,
                DeploymentRequestId = 502,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ProjectName = "Traveler",
                ComponentId = 8,
                ComponentName = "Redis",
                Operation = "Plan"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentResultId = 704,
                DeploymentRequestId = 502,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ProjectName = "Traveler",
                ComponentId = 17,
                ComponentName = "OldCatComp",
                Operation = "Plan"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentResultId = 705,
                DeploymentRequestId = 502,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ProjectName = "Traveler",
                ComponentId = 18,
                ComponentName = "",
                Operation = "Apply"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentResultId = 706,
                DeploymentRequestId = 502,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ProjectName = "Traveler",
                ComponentId = 19,
                ComponentName = "TombComp",
                Operation = "Apply"
            });
            receipts.Add(new TerraformDeploymentReceipt
            {
                DeploymentResultId = 703,
                DeploymentRequestId = 503,
                EnvironmentId = 50,
                EnvironmentName = "eph-50",
                ProjectName = "Traveler",
                ComponentId = 7,
                ComponentName = "Postgres",
                Operation = "Plan"
            });
            var redactedNames = RequestPropertyRedaction.GetSensitivePropertyNames(requests.Single(r => r.Id == 503).RequestDetails);
            CollectionAssert.Contains(redactedNames.ToArray(), "Postgres:opaque_cred");
            CollectionAssert.Contains(redactedNames.ToArray(), "opaque_cred");
            CollectionAssert.Contains(redactedNames.ToArray(), "TrailingColon:");

            var provPropsForProject = sut.GetProvisionedRequestPropertiesForEnvironment(50, "Traveler");
            Assert.IsTrue(provPropsForProject.Any(p => p.PropertyName == "Postgres:opaque_cred" && p.PropertyValue == "s3cr3t" && p.IsSensitive));
            Assert.IsTrue(provPropsForProject.Any(p => p.PropertyName == "Redis:redis_cred" && p.PropertyValue == "keep-s3cr3t" && p.IsSensitive));
            Assert.IsTrue(provPropsForProject.Any(p => p.PropertyName == "Redis:region" && p.PropertyValue == "eu-west-1"));
            Assert.IsTrue(provPropsForProject.Any(p => p.PropertyName == "ActiveCatComp:cat_secret" && p.PropertyValue == "renamed-s3cr3t" && p.IsSensitive));
            Assert.IsTrue(provPropsForProject.Any(p => p.PropertyName == "OldCatComp:cat_secret" && p.PropertyValue == "renamed-s3cr3t" && p.IsSensitive));
            Assert.IsFalse(provPropsForProject.Any(p => p.PropertyName.StartsWith("TombComp (deleted-19):", StringComparison.Ordinal)));
            Assert.IsTrue(provPropsForProject.Any(p => p.PropertyName == "Redis:unq_key" && p.PropertyValue == "old-unq"));
            Assert.IsFalse(provPropsForProject.Any(p => p.PropertyName == "Postgres:unq_key"));
            Assert.IsTrue(provPropsForProject.Any(p => p.PropertyName == "unq_key" && p.PropertyValue == "old-unq"));
            Assert.IsFalse(provPropsForProject.Any(p => p.PropertyName == "EphemeralTargetState"));
            Assert.IsTrue(TerraformDestroyOperationConstants.IsReservedLifecycleProperty("Postgres:DOrcIsEphemeral"));
            Assert.IsFalse(TerraformDestroyOperationConstants.IsReservedLifecycleProperty("   "));
            var provPropsAllProjects = sut.GetProvisionedRequestPropertiesForEnvironment(50, null);
            Assert.IsTrue(provPropsAllProjects.Any(p => p.PropertyName == "Postgres:opaque_cred"));
            receipts.RemoveAll(r => r.EnvironmentId == 50);
            var provPropsNoReceipts = sut.GetProvisionedRequestPropertiesForEnvironment(50, "Traveler");
            Assert.IsTrue(provPropsNoReceipts.Any(p => p.PropertyName == "Postgres:opaque_cred"));

            // 10. Atomic DetachAndDeleteIfOrphaned and DetachAndDeleteDatabaseIfOrphaned coverage
            var cloudResources = new List<CloudResource>();
            var cloudResourcesSet = CreateMockDbSet(cloudResources);
            cloudResourcesSet.When(s => s.Remove(Arg.Any<CloudResource>())).Do(c => cloudResources.Remove(c.Arg<CloudResource>()));
            context.CloudResources.Returns(_ => cloudResourcesSet);

            var databases = new List<Dorc.PersistentData.Model.Database>();
            var databasesSet = CreateMockDbSet(databases);
            databasesSet.When(s => s.Remove(Arg.Any<Dorc.PersistentData.Model.Database>())).Do(c => databases.Remove(c.Arg<Dorc.PersistentData.Model.Database>()));
            context.Databases.Returns(_ => databasesSet);

            var roleChecker = Substitute.For<IRolePrivilegesChecker>();
            var claimsReader = Substitute.For<IClaimsPrincipalReader>();
            var crSource = new CloudResourcesPersistentSource(factory);
            var dbSource = new DatabasesPersistentSource(factory, roleChecker, claimsReader);

            // Missing resource/database returns false
            Assert.IsFalse(crSource.DetachAndDeleteIfOrphaned(99999, 50));
            Assert.IsFalse(dbSource.DetachAndDeleteDatabaseIfOrphaned(50, 99999));

            // Null-context-collection branch in HasRemainingSameEnvironmentProvenance
            var bareContextFactory = Substitute.For<IDeploymentContextFactory>();
            var bareContext = Substitute.For<IDeploymentContext>();
            bareContextFactory.GetContext().Returns(_ => bareContext);
            bareContext.Environments.Returns(_ => (DbSet<Dorc.PersistentData.Model.Environment>)null!);
            bareContext.TerraformInventoryProvenance.Returns(_ => (DbSet<TerraformInventoryProvenance>)null!);
            Assert.IsFalse(SharedResourceMutation.HasRemainingSameEnvironmentProvenance(
                bareContext, 50, 100, p => p.CloudResourceId == 1));
            var bareCrList = new List<CloudResource>
            {
                new() { Id = 801, Name = "bare-cr", Provider = "Azure", ResourceType = "rg", ResourceIdentifier = "id-801", Environments = new List<Dorc.PersistentData.Model.Environment>() }
            };
            var bareCrSet = CreateMockDbSet(bareCrList);
            bareCrSet.When(s => s.Remove(Arg.Any<CloudResource>())).Do(c => bareCrList.Remove(c.Arg<CloudResource>()));
            bareContext.CloudResources.Returns(_ => bareCrSet);
            Assert.IsTrue(new CloudResourcesPersistentSource(bareContextFactory).DetachAndDeleteIfOrphaned(801, 50));

            var bareDbList = new List<Dorc.PersistentData.Model.Database>
            {
                new() { Id = 901, Name = "bare-db", ServerName = "srv", Environments = new List<Dorc.PersistentData.Model.Environment>() }
            };
            var bareDbSet = CreateMockDbSet(bareDbList);
            bareDbSet.When(s => s.Remove(Arg.Any<Dorc.PersistentData.Model.Database>())).Do(c => bareDbList.Remove(c.Arg<Dorc.PersistentData.Model.Database>()));
            bareContext.Databases.Returns(_ => bareDbSet);
            bareContext.Projects.Returns(_ => (DbSet<Project>)null!);
            bareContext.EnvironmentUsers.Returns(_ => (DbSet<EnvironmentUser>)null!);
            Assert.IsTrue(new DatabasesPersistentSource(bareContextFactory, roleChecker, claimsReader)
                .DetachAndDeleteDatabaseIfOrphaned(50, 901));

            // Component-scoped teardown preserves shared CloudResource and Database when another component in the same environment still owns them
            var env50 = envEntities.Single(e => e.Id == 50);
            var envOther = envEntities.First(e => e.Id != 50);
            var sharedCr = new CloudResource
            {
                Id = 810,
                Name = "shared-cr",
                Provider = "Azure",
                ResourceType = "rg",
                ResourceIdentifier = "id-810",
                Environments = new List<Dorc.PersistentData.Model.Environment> { env50 }
            };
            var envLinkedCr = new CloudResource
            {
                Id = 811,
                Name = "env-linked-cr",
                Provider = "Azure",
                ResourceType = "rg",
                ResourceIdentifier = "id-811",
                Environments = new List<Dorc.PersistentData.Model.Environment> { env50, envOther }
            };
            var envGraphLinkedCr = new CloudResource
            {
                Id = 812,
                Name = "env-graph-cr",
                Provider = "Azure",
                ResourceType = "rg",
                ResourceIdentifier = "id-812",
                Environments = new List<Dorc.PersistentData.Model.Environment>()
            };
            envOther.CloudResources.Add(envGraphLinkedCr);
            var provLinkedCr = new CloudResource
            {
                Id = 813,
                Name = "prov-linked-cr",
                Provider = "Azure",
                ResourceType = "rg",
                ResourceIdentifier = "id-813",
                Environments = new List<Dorc.PersistentData.Model.Environment> { env50 }
            };
            var orphanCr = new CloudResource
            {
                Id = 814,
                Name = "orphan-cr",
                Provider = "Azure",
                ResourceType = "rg",
                ResourceIdentifier = "id-814",
                Environments = new List<Dorc.PersistentData.Model.Environment> { env50 }
            };
            cloudResources.AddRange(new[] { sharedCr, envLinkedCr, envGraphLinkedCr, provLinkedCr, orphanCr });

            var sharedDb = new Dorc.PersistentData.Model.Database
            {
                Id = 910,
                Name = "shared-db",
                ServerName = "srv",
                Environments = new List<Dorc.PersistentData.Model.Environment> { env50 }
            };
            var envLinkedDb = new Dorc.PersistentData.Model.Database
            {
                Id = 911,
                Name = "env-linked-db",
                ServerName = "srv",
                Environments = new List<Dorc.PersistentData.Model.Environment> { env50, envOther }
            };
            var envGraphLinkedDb = new Dorc.PersistentData.Model.Database
            {
                Id = 912,
                Name = "env-graph-db",
                ServerName = "srv",
                Environments = new List<Dorc.PersistentData.Model.Environment>()
            };
            envOther.Databases.Add(envGraphLinkedDb);
            var projLinkedDb = new Dorc.PersistentData.Model.Database
            {
                Id = 913,
                Name = "proj-linked-db",
                ServerName = "srv",
                Environments = new List<Dorc.PersistentData.Model.Environment> { env50 }
            };
            travelerProjEntity.SourceDatabaseId = 913;
            var userLinkedDb = new Dorc.PersistentData.Model.Database
            {
                Id = 914,
                Name = "user-linked-db",
                ServerName = "srv",
                Environments = new List<Dorc.PersistentData.Model.Environment> { env50 }
            };
            var envUsersSet = CreateMockDbSet(new List<EnvironmentUser> { new() { DbId = 914 } });
            context.EnvironmentUsers.Returns(_ => envUsersSet);
            var provLinkedDb = new Dorc.PersistentData.Model.Database
            {
                Id = 915,
                Name = "prov-linked-db",
                ServerName = "srv",
                Environments = new List<Dorc.PersistentData.Model.Environment> { env50 }
            };
            var orphanDb = new Dorc.PersistentData.Model.Database
            {
                Id = 916,
                Name = "orphan-db",
                ServerName = "srv",
                Environments = new List<Dorc.PersistentData.Model.Environment> { env50 }
            };
            databases.AddRange(new[] { sharedDb, envLinkedDb, envGraphLinkedDb, projLinkedDb, userLinkedDb, provLinkedDb, orphanDb });

            provenance.Clear();
            provenance.AddRange(new[]
            {
                new TerraformInventoryProvenance { ComponentId = 7, EnvironmentId = 50, CloudResourceId = 810, DatabaseId = 910, FirstSeenResultId = 100, LastSeenResultId = 100 },
                new TerraformInventoryProvenance { ComponentId = 8, EnvironmentId = 50, CloudResourceId = 810, DatabaseId = 910, FirstSeenResultId = 200, LastSeenResultId = 200 },
                new TerraformInventoryProvenance { ComponentId = 7, EnvironmentId = 99, CloudResourceId = 813, DatabaseId = 915, FirstSeenResultId = 300, LastSeenResultId = 300 }
            });

            // Component 7 teardown (resultId = 100) must NOT detach or delete 810 / 910 because Component 8 still owns them in environment 50
            Assert.IsFalse(crSource.DetachAndDeleteIfOrphaned(810, 50, 100));
            Assert.AreEqual(1, sharedCr.Environments.Count);
            Assert.IsFalse(dbSource.DetachAndDeleteDatabaseIfOrphaned(50, 910, 100));
            Assert.AreEqual(1, sharedDb.Environments.Count);

            // FilterInventoryByDeploymentResult with empty DeploymentResults / Receipts DbSets
            bareContext.TerraformInventoryProvenance.Returns(_ => provenanceSet);
            var emptyResultsSet = CreateMockDbSet(new List<DeploymentResult>());
            var emptyReceiptsSet = CreateMockDbSet(new List<TerraformDeploymentReceipt>());
            bareContext.DeploymentResults.Returns(_ => emptyResultsSet);
            bareContext.TerraformDeploymentReceipts.Returns(_ => emptyReceiptsSet);
            Assert.IsTrue(SharedResourceMutation.HasRemainingSameEnvironmentProvenance(
                bareContext, 50, 100, p => p.CloudResourceId == 810));

            // Remove Component 8's provenance; now Component 7 is the sole owner in environment 50, so 810 and 910 are detached and deleted
            provenance.RemoveAll(p => p.ComponentId == 8 && p.EnvironmentId == 50);
            Assert.IsTrue(crSource.DetachAndDeleteIfOrphaned(810, 50, 100));
            Assert.IsFalse(cloudResources.Any(c => c.Id == 810));
            Assert.IsTrue(dbSource.DetachAndDeleteDatabaseIfOrphaned(50, 910, 100));
            Assert.IsFalse(databases.Any(d => d.Id == 910));

            // Resources/databases referenced by another environment, Project.SourceDatabaseId, EnvironmentUsers, or another environment's provenance are detached from env 50 but preserved
            Assert.IsFalse(crSource.DetachAndDeleteIfOrphaned(811, 50));
            Assert.IsTrue(cloudResources.Any(c => c.Id == 811));
            Assert.IsFalse(crSource.DetachAndDeleteIfOrphaned(812, 50));
            Assert.IsTrue(cloudResources.Any(c => c.Id == 812));
            Assert.IsFalse(crSource.DetachAndDeleteIfOrphaned(813, 50));
            Assert.IsTrue(cloudResources.Any(c => c.Id == 813));
            Assert.IsTrue(crSource.DetachAndDeleteIfOrphaned(814, 50));
            Assert.IsFalse(cloudResources.Any(c => c.Id == 814));

            Assert.IsFalse(dbSource.DetachAndDeleteDatabaseIfOrphaned(50, 911));
            Assert.IsTrue(databases.Any(d => d.Id == 911));
            Assert.IsFalse(dbSource.DetachAndDeleteDatabaseIfOrphaned(50, 912));
            Assert.IsTrue(databases.Any(d => d.Id == 912));
            Assert.IsFalse(dbSource.DetachAndDeleteDatabaseIfOrphaned(50, 913));
            Assert.IsTrue(databases.Any(d => d.Id == 913));
            Assert.IsFalse(dbSource.DetachAndDeleteDatabaseIfOrphaned(50, 914));
            Assert.IsTrue(databases.Any(d => d.Id == 914));
            Assert.IsFalse(dbSource.DetachAndDeleteDatabaseIfOrphaned(50, 915));
            Assert.IsTrue(databases.Any(d => d.Id == 915));
            Assert.IsTrue(dbSource.DetachAndDeleteDatabaseIfOrphaned(50, 916));
            Assert.IsFalse(databases.Any(d => d.Id == 916));
        }

        [TestMethod]
        public void PrepareProjectTemplatesForDeletion_AndDeleteProject_CoverAllTemplateBranches()
        {
            var factory = Substitute.For<IDeploymentContextFactory>();
            var context = Substitute.For<IDeploymentContext>();
            factory.GetContext().Returns(_ => context);
            context.Environments.Returns(_ => (DbSet<Dorc.PersistentData.Model.Environment>)null!);
            context.TerraformDeploymentReceipts.Returns(_ => (DbSet<TerraformDeploymentReceipt>)null!);

            // 1. Null EnvironmentTemplates DbSet exits safely
            context.EnvironmentTemplates.Returns(_ => (DbSet<EnvironmentTemplate>)null!);
            EnvironmentTemplatesPersistentSource.PrepareProjectTemplatesForDeletion(context, 77, "Proj77");

            // 2. Empty templates for project exits safely
            var templates = new List<EnvironmentTemplate>
            {
                new() { Id = 1, ProjectId = 999, Name = "OtherProjTemplate", CreatedBy = "tester" }
            };
            var templatesSet = CreateMockDbSet(templates);
            templatesSet
                .When(s => s.RemoveRange(Arg.Any<IEnumerable<EnvironmentTemplate>>()))
                .Do(c =>
                {
                    foreach (var item in c.Arg<IEnumerable<EnvironmentTemplate>>().ToList())
                        templates.Remove(item);
                });
            context.EnvironmentTemplates.Returns(_ => templatesSet);
            EnvironmentTemplatesPersistentSource.PrepareProjectTemplatesForDeletion(context, 77, "Proj77");
            Assert.AreEqual(1, templates.Count);

            // 3. Matching template with null Environments DbSet removes templates safely
            templates.Add(new EnvironmentTemplate { Id = 2, ProjectId = 77, Name = "NullEnvSetTemplate", CreatedBy = "tester" });
            context.Environments.Returns(_ => (DbSet<Dorc.PersistentData.Model.Environment>)null!);
            EnvironmentTemplatesPersistentSource.PrepareProjectTemplatesForDeletion(context, 77, "Proj77");
            Assert.IsFalse(templates.Any(t => t.ProjectId == 77));

            // 4. Active ephemeral environments referencing project templates block ProjectsPersistentSource.DeleteProject
            var proj77 = new Project
            {
                Id = 77,
                Name = "Proj77",
                Components = new List<Component> { new() { Id = 10, Name = "Comp10" } },
                Environments = new List<Dorc.PersistentData.Model.Environment>()
            };
            var projects = new List<Project> { proj77 };
            var projectsSet = CreateMockDbSet(projects);
            projectsSet.When(s => s.Remove(Arg.Any<Project>())).Do(c => projects.Remove(c.Arg<Project>()));
            context.Projects.Returns(_ => projectsSet);

            templates.Add(new EnvironmentTemplate { Id = 3, ProjectId = 77, Name = "ActiveTemplate", CreatedBy = "tester" });
            templates.Add(new EnvironmentTemplate { Id = 4, ProjectId = 77, Name = "UnusedTemplate", CreatedBy = "tester" });
            var activeEnvB = new Dorc.PersistentData.Model.Environment
            {
                Id = 301,
                Name = "eph-zeta",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Ready,
                TemplateId = 3
            };
            var activeEnvA = new Dorc.PersistentData.Model.Environment
            {
                Id = 302,
                Name = "eph-alpha",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Provisioning,
                TemplateId = 3
            };
            var tornDownEnv = new Dorc.PersistentData.Model.Environment
            {
                Id = 303,
                Name = "eph-history",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.TornDown,
                TemplateId = 3
            };
            var nonEphemeralLinkedEnv = new Dorc.PersistentData.Model.Environment
            {
                Id = 304,
                Name = "static-linked",
                IsEphemeral = false,
                TemplateId = 4
            };
            var unrelatedEnv = new Dorc.PersistentData.Model.Environment
            {
                Id = 305,
                Name = "other-env",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Ready,
                TemplateId = 1
            };
            proj77.Environments.Add(tornDownEnv);
            var envs = new List<Dorc.PersistentData.Model.Environment>
            {
                activeEnvB, activeEnvA, tornDownEnv, nonEphemeralLinkedEnv, unrelatedEnv
            };
            var envsSet = CreateMockDbSet(envs);
            context.Environments.Returns(_ => envsSet);
            var accessControlsSet = CreateMockDbSet(new List<AccessControl>());
            context.AccessControls.Returns(_ => accessControlsSet);
            using var txDummy = CreateContextWithoutEnsureCreated();
            var txFacade = new TestDatabaseFacade(txDummy);
            context.ChangeTracker.Returns(txDummy.ChangeTracker);
            context.Database.Returns(txFacade);

            var projectsSource = new ProjectsPersistentSource(
                factory,
                Substitute.For<IEnvironmentsPersistentSource>(),
                Substitute.For<Microsoft.Extensions.Logging.ILogger<ProjectsPersistentSource>>(),
                Substitute.For<IClaimsPrincipalReader>(),
                Substitute.For<Dorc.PersistentData.Security.ISourceHostAllowList>());
            Assert.Throws<ArgumentException>(() => projectsSource.DeleteProject(404));

            var conflict = Assert.Throws<InvalidOperationException>(() => projectsSource.DeleteProject(77));
            StringAssert.Contains(conflict.Message, "eph-alpha, eph-zeta");
            Assert.AreEqual(2, templates.Count(t => t.ProjectId == 77));
            Assert.IsTrue(projects.Any(p => p.Id == 77));

            // 5. Once active ephemeral environments are torn down, DeleteProject detaches TemplateId, removes templates, and deletes the project
            activeEnvA.EphemeralState = EphemeralEnvironmentStates.TornDown;
            activeEnvB.EphemeralState = EphemeralEnvironmentStates.TornDown;
            projectsSource.DeleteProject(77);

            Assert.IsNull(activeEnvA.TemplateId);
            Assert.IsNull(activeEnvB.TemplateId);
            Assert.IsNull(tornDownEnv.TemplateId);
            Assert.IsNull(nonEphemeralLinkedEnv.TemplateId);
            Assert.AreEqual(1, unrelatedEnv.TemplateId);
            Assert.IsFalse(templates.Any(t => t.ProjectId == 77));
            Assert.IsFalse(projects.Any(p => p.Id == 77));

            // 6. Active ephemeral environments with persisted Terraform receipts block project deletion even with no project templates or null EnvironmentTemplates
            var templateLessEnv = new Dorc.PersistentData.Model.Environment
            {
                Id = 306,
                Name = "eph-no-template",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Ready,
                TemplateId = null
            };
            envs.Add(templateLessEnv);
            var projectReceipts = new List<TerraformDeploymentReceipt>
            {
                new() { DeploymentResultId = 9001, ProjectId = 999, ProjectName = "OtherProj", EnvironmentId = 305, EnvironmentName = "other-env", Operation = "Plan" },
                new() { DeploymentResultId = 9002, ProjectId = 77, ProjectName = "Proj77", EnvironmentId = 305, EnvironmentName = "other-env", Operation = "Destroy" },
                new() { DeploymentResultId = 9003, ProjectId = 77, ProjectName = "", EnvironmentId = 305, EnvironmentName = "other-env", Operation = "Plan" },
                new() { DeploymentResultId = 9004, ProjectId = null, ProjectName = "Proj77", EnvironmentId = null, EnvironmentName = "eph-no-template", Operation = "Plan" }
            };
            var projectReceiptsSet = CreateMockDbSet(projectReceipts);
            context.TerraformDeploymentReceipts.Returns(_ => projectReceiptsSet);

            // Blocked when project has 0 templates (templates.Count == 0)
            var receiptConflict = Assert.Throws<InvalidOperationException>(() =>
                EnvironmentTemplatesPersistentSource.PrepareProjectTemplatesForDeletion(context, 77, "Proj77"));
            StringAssert.Contains(receiptConflict.Message, "eph-no-template, other-env");

            // Also blocked when EnvironmentTemplates DbSet is null
            context.EnvironmentTemplates.Returns(_ => (DbSet<EnvironmentTemplate>)null!);
            var nullTemplatesReceiptConflict = Assert.Throws<InvalidOperationException>(() =>
                EnvironmentTemplatesPersistentSource.PrepareProjectTemplatesForDeletion(context, 77, "Proj77"));
            StringAssert.Contains(nullTemplatesReceiptConflict.Message, "eph-no-template, other-env");

            // Once those active environments are torn down (or only other projects' receipts remain), deletion succeeds
            projectReceipts.RemoveAll(r => r.DeploymentResultId is 9003 or 9004);
            EnvironmentTemplatesPersistentSource.PrepareProjectTemplatesForDeletion(context, 77, "Proj77");
        }

        [TestMethod]
        public void GetCompletedDestroyRequestIdsByCorrelation_MatchesOnlyExactCompletedNonProdDestroyRequests()
        {
            const string corrA = "batch-corr-aaa";
            const string corrB = "batch-corr-bbb";
            string destroyDetailsA = $"<DeploymentRequestDetail><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair><PropertyPair><Name>DOrcDestroyBatchCorrelationId</Name><Value>{corrA}</Value></PropertyPair></Properties></DeploymentRequestDetail>";
            string destroyDetailsB = $"<DeploymentRequestDetail><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair><PropertyPair><Name>DOrcDestroyBatchCorrelationId</Name><Value>{corrB}</Value></PropertyPair></Properties></DeploymentRequestDetail>";
            string nonDestroyWithCorrA = $"<DeploymentRequestDetail><Properties><PropertyPair><Name>DOrcDestroyBatchCorrelationId</Name><Value>{corrA}</Value></PropertyPair></Properties></DeploymentRequestDetail>";
            string destroyWithUnrelatedPropContainingCorrA = $"<DeploymentRequestDetail><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair><PropertyPair><Name>DOrcDestroyBatchCorrelationId</Name><Value>{corrA}-extra</Value></PropertyPair><PropertyPair><Name>Notes</Name><Value>{corrA}</Value></PropertyPair></Properties></DeploymentRequestDetail>";

            var requests = new List<DeploymentRequest>
            {
                new() { Id = 1001, Environment = "eph-r2", IsProd = false, Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = destroyDetailsA },
                new() { Id = 1002, Environment = "eph-r2", IsProd = false, Status = DeploymentRequestStatus.Running.ToString(), RequestDetails = destroyDetailsA },
                new() { Id = 1003, Environment = "other-env", IsProd = false, Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = destroyDetailsA },
                new() { Id = 1004, Environment = "eph-r2", IsProd = false, Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = destroyDetailsB },
                new() { Id = 1005, Environment = "eph-r2", IsProd = false, Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = nonDestroyWithCorrA },
                new() { Id = 1006, Environment = "eph-r2", IsProd = false, Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = destroyWithUnrelatedPropContainingCorrA },
                new() { Id = 1007, Environment = "eph-r2", IsProd = true, Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = destroyDetailsA }
            };

            var requestsSet = CreateMockDbSet(requests);
            var context = Substitute.For<IDeploymentContext>();
            context.DeploymentRequests.Returns(requestsSet);
            var factory = Substitute.For<IDeploymentContextFactory>();
            factory.GetContext().Returns(_ => context);

            var sut = new RequestsPersistentSource(factory, Substitute.For<IClaimsPrincipalReader>());

            Assert.IsEmpty(sut.GetCompletedDestroyRequestIdsByCorrelation("", corrA));
            Assert.IsEmpty(sut.GetCompletedDestroyRequestIdsByCorrelation("eph-r2", " "));
            var matched = sut.GetCompletedDestroyRequestIdsByCorrelation("eph-r2", corrA);
            CollectionAssert.AreEqual(new[] { 1001 }, matched.ToArray());
        }

        [TestMethod]
        public void DeleteTerraformInventoryProvenanceForComponent_RespectsComponentAndProjectScope()
        {
            var sharedComp = new Component { Id = 501, Name = "SharedComp" };
            var otherComp = new Component { Id = 502, Name = "OtherComp" };
            var reqProjA = new DeploymentRequest { Id = 101, Environment = "eph-r2", Project = "ProjectA" };
            var reqProjB = new DeploymentRequest { Id = 102, Environment = "eph-r2", Project = "ProjectB" };
            var results = new List<DeploymentResult>
            {
                new() { Id = 201, DeploymentRequest = reqProjA, Component = sharedComp },
                new() { Id = 202, DeploymentRequest = reqProjB, Component = sharedComp }
            };
            var receipts = new List<TerraformDeploymentReceipt>
            {
                new() { DeploymentResultId = 202, DeploymentRequestId = 102, EnvironmentId = 400, EnvironmentName = "eph-r2", ComponentId = 501, ProjectName = "ProjectB", Operation = "Plan" }
            };
            var provenance = new List<TerraformInventoryProvenance>
            {
                new() { EnvironmentId = 400, ComponentId = 501, CloudResourceId = 10, FirstSeenResultId = 201, LastSeenResultId = 201, ResourceIdentifier = "r-proja", ReconciliationState = "Observed", Revision = 1 },
                new() { EnvironmentId = 400, ComponentId = 501, CloudResourceId = 1, FirstSeenResultId = 202, LastSeenResultId = 202, ResourceIdentifier = "r-projb", ReconciliationState = "Observed", Revision = 1 },
                new() { EnvironmentId = 400, ComponentId = 501, CloudResourceId = 11, FirstSeenResultId = 999, LastSeenResultId = 999, ResourceIdentifier = "r-unattributed", ReconciliationState = "Observed", Revision = 1 },
                new() { EnvironmentId = 400, ComponentId = 502, CloudResourceId = 2, FirstSeenResultId = 203, LastSeenResultId = 203, ResourceIdentifier = "r-other", ReconciliationState = "Observed", Revision = 1 }
            };

            var resultsSet = CreateMockDbSet(results);
            var receiptsSet = CreateMockDbSet(receipts);
            var provenanceSet = CreateMockDbSet(provenance);
            var context = Substitute.For<IDeploymentContext>();
            context.DeploymentResults.Returns(resultsSet);
            context.TerraformDeploymentReceipts.Returns(receiptsSet);
            context.TerraformInventoryProvenance.Returns(provenanceSet);
            var factory = Substitute.For<IDeploymentContextFactory>();
            factory.GetContext().Returns(_ => context);

            var sut = new RequestsPersistentSource(factory, Substitute.For<IClaimsPrincipalReader>());

            // Null/whitespace projectName fails closed: returns 0 rows and deletes nothing
            Assert.IsEmpty(sut.GetTerraformInventoryProvenanceForComponent(400, 501, null));
            Assert.IsEmpty(sut.GetTerraformInventoryProvenanceForComponent(400, 501, "   "));
            sut.DeleteTerraformInventoryProvenanceForComponent(400, 501, null);
            sut.DeleteTerraformInventoryProvenanceForComponent(400, 501, "   ");
            Assert.HasCount(4, provenance);

            // ProjectA sees and deletes ONLY its positively attributed row; unattributed and ProjectB rows survive
            var projARows = sut.GetTerraformInventoryProvenanceForComponent(400, 501, "ProjectA");
            Assert.HasCount(1, projARows);
            Assert.AreEqual(10, projARows[0].CloudResourceId);
            sut.DeleteTerraformInventoryProvenanceForComponent(400, 501, "ProjectA");
            Assert.HasCount(3, provenance);
            Assert.IsTrue(provenance.Any(p => p.CloudResourceId == 1));
            Assert.IsTrue(provenance.Any(p => p.CloudResourceId == 11));
            Assert.IsTrue(provenance.Any(p => p.CloudResourceId == 2));

            // ProjectB's provenance is visible and deletable under ProjectB scope without touching unattributed or OtherComp
            Assert.HasCount(1, sut.GetTerraformInventoryProvenanceForComponent(400, 501, "ProjectB"));
            sut.DeleteTerraformInventoryProvenanceForComponent(0, 501, "ProjectB");
            sut.DeleteTerraformInventoryProvenanceForComponent(400, 0, "ProjectB");
            Assert.HasCount(3, provenance);
            sut.DeleteTerraformInventoryProvenanceForComponent(400, 501, "ProjectB");
            Assert.HasCount(2, provenance);
            Assert.IsTrue(provenance.Any(p => p.CloudResourceId == 11));
            Assert.IsTrue(provenance.Any(p => p.ComponentId == 502));
        }

        [TestMethod]
        public void LoadPriorTerraformDefinitions_PreservesNonDestroyApplyRequestsAndHandlesOver250Components()
        {
            const string applyDetails = "<DeploymentRequestDetail><Properties /></DeploymentRequestDetail>";
            const string applyWithUnrelatedDestroyValue = "<DeploymentRequestDetail><Properties><PropertyPair><Name>ActionLabel</Name><Value>Destroy</Value></PropertyPair></Properties></DeploymentRequestDetail>";
            const string applyWithIsDestroyFalse = "<DeploymentRequestDetail><Properties><PropertyPair><Name>IsDestroy</Name><Value>false</Value></PropertyPair></Properties></DeploymentRequestDetail>";
            const string actualDestroyDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair></Properties></DeploymentRequestDetail>";

            static string MakeSnapshotJson(int compId, string compName) =>
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    ComponentId = compId,
                    ComponentName = compName,
                    ComponentType = (int)ComponentType.Terraform,
                    TerraformSourceType = (int)TerraformSourceType.Catalog
                });

            var compCancelledApplied = new Component { Id = 503, Name = "CancelledAppliedComp" };

            var reqRetiredApply = new DeploymentRequest { Id = 1010, Environment = "eph-r2", Project = "ProjR2", Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = applyDetails };
            var reqChattyApply1 = new DeploymentRequest { Id = 1011, Environment = "eph-r2", Project = "ProjR2", Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = applyDetails };
            var reqChattyApply2 = new DeploymentRequest { Id = 1012, Environment = "eph-r2", Project = "ProjR2", Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = applyDetails };
            var reqCancelledWithResult = new DeploymentRequest { Id = 1013, Environment = "eph-r2", Project = "ProjR2", Status = DeploymentRequestStatus.Cancelled.ToString(), RequestDetails = applyDetails };
            var reqCancelledUnapplied = new DeploymentRequest { Id = 1014, Environment = "eph-r2", Project = "ProjR2", Status = DeploymentRequestStatus.Cancelled.ToString(), RequestDetails = applyDetails };
            var reqDestroy = new DeploymentRequest { Id = 1015, Environment = "eph-r2", Project = "ProjR2", Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = actualDestroyDetails };
            var reqUnrelatedDestroyValue = new DeploymentRequest { Id = 1016, Environment = "eph-r2", Project = "ProjR2", Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = applyWithUnrelatedDestroyValue };
            var reqIsDestroyFalse = new DeploymentRequest { Id = 1017, Environment = "eph-r2", Project = "ProjR2", Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = applyWithIsDestroyFalse };

            var requests = new List<DeploymentRequest>
            {
                reqRetiredApply,
                reqChattyApply1,
                reqChattyApply2,
                reqCancelledWithResult,
                reqCancelledUnapplied,
                reqDestroy,
                reqUnrelatedDestroyValue,
                reqIsDestroyFalse
            };

            var definitions = new List<DeploymentRequestDefinition>
            {
                new() { DeploymentRequestId = 1010, ProjectId = 77, ComponentId = 501, ComponentName = "RetiredComp", DefinitionJson = MakeSnapshotJson(501, "RetiredComp") },
                new() { DeploymentRequestId = 1011, ProjectId = 77, ComponentId = 502, ComponentName = "ChattyComp", DefinitionJson = MakeSnapshotJson(502, "ChattyComp") },
                new() { DeploymentRequestId = 1012, ProjectId = 77, ComponentId = 502, ComponentName = "ChattyComp", DefinitionJson = MakeSnapshotJson(502, "ChattyComp") },
                new() { DeploymentRequestId = 1013, ProjectId = 77, ComponentId = 503, ComponentName = "CancelledAppliedComp", DefinitionJson = MakeSnapshotJson(503, "CancelledAppliedComp") },
                new() { DeploymentRequestId = 1014, ProjectId = 77, ComponentId = 504, ComponentName = "CancelledUnappliedComp", DefinitionJson = MakeSnapshotJson(504, "CancelledUnappliedComp") },
                new() { DeploymentRequestId = 1015, ProjectId = 77, ComponentId = 505, ComponentName = "DestroyExcludedComp", DefinitionJson = MakeSnapshotJson(505, "DestroyExcludedComp") },
                new() { DeploymentRequestId = 1016, ProjectId = 77, ComponentId = 506, ComponentName = "UnrelatedDestroyValueComp", DefinitionJson = MakeSnapshotJson(506, "UnrelatedDestroyValueComp") },
                new() { DeploymentRequestId = 1017, ProjectId = 77, ComponentId = 507, ComponentName = "IsDestroyFalseComp", DefinitionJson = MakeSnapshotJson(507, "IsDestroyFalseComp") }
            };

            var receipts = new List<TerraformDeploymentReceipt>
            {
                new() { DeploymentResultId = 2010, DeploymentRequestId = 1010, EnvironmentId = 400, EnvironmentName = "eph-r2", ComponentId = 501, Operation = "Plan" }
            };

            var results = new List<DeploymentResult>
            {
                new() { Id = 2013, DeploymentRequest = reqCancelledWithResult, Component = compCancelledApplied, Status = DeploymentResultStatus.Complete.ToString() }
            };

            var requestsSet = CreateMockDbSet(requests);
            var definitionsSet = CreateMockDbSet(definitions);
            var receiptsSet = CreateMockDbSet(receipts);
            var resultsSet = CreateMockDbSet(results);
            var context = Substitute.For<IDeploymentContext>();
            context.DeploymentRequests.Returns(requestsSet);
            context.DeploymentRequestDefinitions.Returns(definitionsSet);
            context.TerraformDeploymentReceipts.Returns(receiptsSet);
            context.DeploymentResults.Returns(resultsSet);

            var loaded = RequestsPersistentSource.LoadPriorTerraformDefinitions(
                context,
                new DeploymentRequest { Environment = "eph-r2", Project = "ProjR2" },
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                new HashSet<int>());

            CollectionAssert.AreEqual(new[] { 501, 502, 503, 506, 507 }, loaded.Keys.OrderBy(id => id).ToArray());
            Assert.AreEqual(1012, loaded[502].DeploymentRequestId);

            // 251 distinct historical components are all resolved without 250-item truncation
            var bulkRequests = new List<DeploymentRequest>();
            var bulkDefinitions = new List<DeploymentRequestDefinition>();
            var explicitIds = new HashSet<int>();
            for (var i = 1; i <= 251; i++)
            {
                var reqId = 5000 + i;
                var compId = 7000 + i;
                var compName = $"BulkComp{i}";
                explicitIds.Add(compId);
                bulkRequests.Add(new DeploymentRequest
                {
                    Id = reqId,
                    Environment = "eph-bulk",
                    Project = "ProjBulk",
                    Status = DeploymentRequestStatus.Completed.ToString(),
                    RequestDetails = applyDetails
                });
                bulkDefinitions.Add(new DeploymentRequestDefinition
                {
                    DeploymentRequestId = reqId,
                    ProjectId = 77,
                    ComponentId = compId,
                    ComponentName = compName,
                    DefinitionJson = MakeSnapshotJson(compId, compName)
                });
            }

            var bulkRequestsSet = CreateMockDbSet(bulkRequests);
            var bulkDefinitionsSet = CreateMockDbSet(bulkDefinitions);
            var bulkReceiptsSet = CreateMockDbSet(new List<TerraformDeploymentReceipt>());
            var bulkResultsSet = CreateMockDbSet(new List<DeploymentResult>());
            var bulkContext = Substitute.For<IDeploymentContext>();
            bulkContext.DeploymentRequests.Returns(bulkRequestsSet);
            bulkContext.DeploymentRequestDefinitions.Returns(bulkDefinitionsSet);
            bulkContext.TerraformDeploymentReceipts.Returns(bulkReceiptsSet);
            bulkContext.DeploymentResults.Returns(bulkResultsSet);

            var bulkLoaded = RequestsPersistentSource.LoadPriorTerraformDefinitions(
                bulkContext,
                new DeploymentRequest { Environment = "eph-bulk", Project = "ProjBulk" },
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                explicitIds);

            Assert.HasCount(251, bulkLoaded);
            Assert.IsTrue(explicitIds.All(id => bulkLoaded.ContainsKey(id)));
        }

        [TestMethod]
        public void DeleteProject_ExecutesInsideSerializableTransaction()
        {
            var proj = new Project { Id = 88, Name = "Proj88", Environments = new List<Environment>(), Components = new List<Component>() };
            var projects = new List<Project> { proj };
            var projectsSet = CreateMockDbSet(projects);
            var envsSet = CreateMockDbSet(new List<Environment>());
            var templatesSet = CreateMockDbSet(new List<EnvironmentTemplate>());
            var accessControlsSet = CreateMockDbSet(new List<AccessControl>());
            var receiptsSet = CreateMockDbSet(new List<TerraformDeploymentReceipt>());
            var context = Substitute.For<IDeploymentContext>();
            context.Projects.Returns(projectsSet);
            context.Environments.Returns(envsSet);
            context.EnvironmentTemplates.Returns(templatesSet);
            context.AccessControls.Returns(accessControlsSet);
            context.TerraformDeploymentReceipts.Returns(receiptsSet);

            using var txDummy = CreateContextWithoutEnsureCreated();
            var txFacade = new TestDatabaseFacade(txDummy);
            context.ChangeTracker.Returns(txDummy.ChangeTracker);
            context.Database.Returns(txFacade);

            var factory = Substitute.For<IDeploymentContextFactory>();
            factory.GetContext().Returns(_ => context);

            var projectsSource = new ProjectsPersistentSource(
                factory,
                Substitute.For<IEnvironmentsPersistentSource>(),
                Substitute.For<ILogger<ProjectsPersistentSource>>(),
                Substitute.For<IClaimsPrincipalReader>(),
                Substitute.For<Dorc.PersistentData.Security.ISourceHostAllowList>());
            projectsSource.DeleteProject(88);

            Assert.IsEmpty(projects);
        }

        [TestMethod]
        public void EphemeralTeardownSentinels_AndRequestsEnvironmentQueries_CoverAllThreeSentinelsAndExactPropertyLookup()
        {
            Assert.AreEqual(
                EphemeralTeardownSentinels.DeleteMetadataExpiryUtc,
                EphemeralTeardownSentinels.GetDeferredTeardownSentinel(retainMetadata: false, forceDeleteOnNoComponents: false));
            Assert.AreEqual(
                EphemeralTeardownSentinels.DeleteMetadataExpiryUtc,
                EphemeralTeardownSentinels.GetDeferredTeardownSentinel(retainMetadata: false, forceDeleteOnNoComponents: true));
            Assert.AreEqual(
                EphemeralTeardownSentinels.RetainMetadataExpiryUtc,
                EphemeralTeardownSentinels.GetDeferredTeardownSentinel(retainMetadata: true, forceDeleteOnNoComponents: false));
            Assert.AreEqual(
                EphemeralTeardownSentinels.RetainWithForceDeleteNoComponentsExpiryUtc,
                EphemeralTeardownSentinels.GetDeferredTeardownSentinel(retainMetadata: true, forceDeleteOnNoComponents: true));

            Assert.IsTrue(EphemeralTeardownSentinels.IsDeferredTeardownSentinel(EphemeralTeardownSentinels.RetainMetadataExpiryUtc));
            Assert.IsTrue(EphemeralTeardownSentinels.IsDeferredTeardownSentinel(EphemeralTeardownSentinels.DeleteMetadataExpiryUtc));
            Assert.IsTrue(EphemeralTeardownSentinels.IsDeferredTeardownSentinel(EphemeralTeardownSentinels.RetainWithForceDeleteNoComponentsExpiryUtc));
            Assert.IsFalse(EphemeralTeardownSentinels.IsDeferredTeardownSentinel(DateTime.UtcNow));

            Assert.IsTrue(EphemeralTeardownSentinels.ShouldRetainMetadataForDeferredTeardown(EphemeralTeardownSentinels.RetainMetadataExpiryUtc));
            Assert.IsTrue(EphemeralTeardownSentinels.ShouldRetainMetadataForDeferredTeardown(EphemeralTeardownSentinels.RetainWithForceDeleteNoComponentsExpiryUtc));
            Assert.IsFalse(EphemeralTeardownSentinels.ShouldRetainMetadataForDeferredTeardown(EphemeralTeardownSentinels.DeleteMetadataExpiryUtc));

            Assert.IsTrue(EphemeralTeardownSentinels.ShouldForceDeleteOnNoComponentsForDeferredTeardown(EphemeralTeardownSentinels.RetainWithForceDeleteNoComponentsExpiryUtc));
            Assert.IsFalse(EphemeralTeardownSentinels.ShouldForceDeleteOnNoComponentsForDeferredTeardown(EphemeralTeardownSentinels.RetainMetadataExpiryUtc));
            Assert.IsFalse(EphemeralTeardownSentinels.ShouldForceDeleteOnNoComponentsForDeferredTeardown(EphemeralTeardownSentinels.DeleteMetadataExpiryUtc));

            Assert.IsTrue(TerraformDestroyOperationConstants.IsReservedLifecycleProperty(
                TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName));

            var childXml = $"<DeploymentRequestDetail><Properties><PropertyPair><Name>{TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName}</Name><Value>42</Value></PropertyPair></Properties></DeploymentRequestDetail>";
            var substringXml = $"<DeploymentRequestDetail><Properties><PropertyPair><Name>{TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName}</Name><Value>420</Value></PropertyPair></Properties></DeploymentRequestDetail>";

            Assert.IsTrue(TerraformDestroyOperationConstants.IsReservedLifecycleProperty(
                TerraformDestroyOperationConstants.ValidationParentAttemptKeyPropertyName));
            Assert.IsTrue(CatalogSentinels.TryParseBuildIdFromUri("vstfs:///Build/Build/12345", out var vstsBuildId));
            Assert.AreEqual(12345, vstsBuildId);
            Assert.IsTrue(CatalogSentinels.TryParseBuildIdFromUri("https://dev.azure.com/org/proj/_apis/build/Builds/12345?api-version=7.0", out var parsedBuildId));
            Assert.AreEqual(12345, parsedBuildId);
            Assert.IsTrue(CatalogSentinels.TryParseBuildIdFromUri("https://dev.azure.com/org/proj/_build/results?buildId=67890&view=results", out var webBuildId));
            Assert.AreEqual(67890, webBuildId);
            Assert.IsTrue(CatalogSentinels.TryParseBuildIdFromUri("https://dev.azure.com/org/proj/_build/results?view=logs&buildId=54321", out var querySecondBuildId));
            Assert.AreEqual(54321, querySecondBuildId);
            Assert.IsFalse(CatalogSentinels.TryParseBuildIdFromUri("https://files.example.com/builds/12345/app.zip", out _));
            Assert.IsFalse(CatalogSentinels.TryParseBuildIdFromUri("https://example.com/page?buildId=12345", out _));
            Assert.IsFalse(CatalogSentinels.TryParseBuildIdFromUri("catalog://bundled", out _));
            Assert.IsTrue(TerraformRequestXmlInspector.HasExactPropertyValue(
                childXml,
                TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName,
                "42"));
            Assert.IsFalse(TerraformRequestXmlInspector.HasExactPropertyValue("<broken", "X", "1"));

            var requests = new List<DeploymentRequest>
            {
                new() { Id = 1, Environment = "eph-q", IsProd = false, Status = DeploymentRequestStatus.Restarting.ToString(), RequestDetails = childXml },
                new() { Id = 2, Environment = "eph-q", IsProd = true, Status = DeploymentRequestStatus.Running.ToString(), RequestDetails = childXml },
                new() { Id = 3, Environment = "eph-q", IsProd = false, Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = childXml },
                new() { Id = 4, Environment = "eph-q", IsProd = false, Status = DeploymentRequestStatus.Failed.ToString(), RequestDetails = substringXml },
                new() { Id = 5, Environment = "other", IsProd = false, Status = DeploymentRequestStatus.Running.ToString(), RequestDetails = childXml }
            };
            var requestsSet = CreateMockDbSet(requests);
            var context = Substitute.For<IDeploymentContext>();
            context.DeploymentRequests.Returns(requestsSet);
            var factory = Substitute.For<IDeploymentContextFactory>();
            factory.GetContext().Returns(_ => context);

            var sut = new RequestsPersistentSource(factory, Substitute.For<IClaimsPrincipalReader>());

            var nonProdActive = sut.GetRequestsForEnvironmentWithStatuses(
                "eph-q",
                Dorc.Core.Terraform.EphemeralRequestActivityReader.NonTerminalRequestStatuses,
                nonProdOnly: true).ToList();
            Assert.HasCount(1, nonProdActive);
            Assert.AreEqual(1, nonProdActive[0].Id);

            var allActive = sut.GetRequestsForEnvironmentWithStatuses(
                "eph-q",
                Dorc.Core.Terraform.EphemeralRequestActivityReader.NonTerminalRequestStatuses,
                nonProdOnly: false).ToList();
            Assert.HasCount(2, allActive);

            Assert.IsTrue(sut.HasRequestWithProperty("eph-q", TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName, "42"));
            Assert.IsTrue(sut.HasRequestWithProperty("eph-q", TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName, "420"));
            Assert.IsFalse(sut.HasRequestWithProperty("eph-q", TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName, "420", excludeFailedAndCancelled: true));
            Assert.IsTrue(sut.HasRequestWithProperty("eph-q", TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName, "42", excludeFailedAndCancelled: true));
            Assert.IsFalse(sut.HasRequestWithProperty("eph-q", TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName, "4"));
            Assert.IsFalse(sut.HasRequestWithProperty(" ", TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName, "42"));

            // Production requests are always excluded from HasRequestWithProperty
            var prodOnlyXml = $"<DeploymentRequestDetail><Properties><PropertyPair><Name>{TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName}</Name><Value>999</Value></PropertyPair></Properties></DeploymentRequestDetail>";
            requests.Add(new DeploymentRequest
            {
                Id = 6,
                Environment = "eph-q",
                IsProd = true,
                Status = DeploymentRequestStatus.Completed.ToString(),
                RequestDetails = prodOnlyXml
            });
            Assert.IsFalse(sut.HasRequestWithProperty("eph-q", TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName, "999"));
        }

        [TestMethod]
        public void FilterInventoryByDeploymentResult_PositiveOwnershipExcludesOtherProjectUnattributedAndMixedRows()
        {
            var sharedComponent = new Component { Id = 70, Name = "Shared-Infra" };
            var reqProjA = new DeploymentRequest { Id = 7001, Project = "ProjectA", Environment = "eph-70", RequestDetails = "<DeploymentRequestDetail />" };
            var reqProjB = new DeploymentRequest { Id = 7002, Project = "ProjectB", Environment = "eph-70", RequestDetails = "<DeploymentRequestDetail />" };
            var reqNoProject = new DeploymentRequest { Id = 7003, Project = "", Environment = "eph-70", RequestDetails = "<DeploymentRequestDetail />" };

            var results = new List<DeploymentResult>
            {
                new() { Id = 710, Component = sharedComponent, DeploymentRequest = reqProjA },
                new() { Id = 711, Component = sharedComponent, DeploymentRequest = reqProjA },
                new() { Id = 720, Component = sharedComponent, DeploymentRequest = reqProjB },
                new() { Id = 730, Component = sharedComponent, DeploymentRequest = reqNoProject }
            };

            var provenance = new List<TerraformInventoryProvenance>
            {
                // Project A row (exact resultId 710)
                new() { EnvironmentId = 700, ComponentId = 70, CloudResourceId = 801, FirstSeenResultId = 710, LastSeenResultId = 710 },
                // Project A row from earlier Project A result 711 on same component
                new() { EnvironmentId = 700, ComponentId = 70, CloudResourceId = 802, FirstSeenResultId = 711, LastSeenResultId = 711 },
                // Project B row
                new() { EnvironmentId = 700, ComponentId = 70, CloudResourceId = 803, FirstSeenResultId = 720, LastSeenResultId = 720 },
                // Unattributed row (resultId 999 not in DeploymentResults or Receipts)
                new() { EnvironmentId = 700, ComponentId = 70, CloudResourceId = 804, FirstSeenResultId = 999, LastSeenResultId = 999 },
                // Mixed-ownership row (firstSeen=Project A resultId 710, lastSeen=Project B resultId 720)
                new() { EnvironmentId = 700, ComponentId = 70, CloudResourceId = 805, FirstSeenResultId = 710, LastSeenResultId = 720 }
            };

            var resultsSet = CreateMockDbSet(results);
            var receiptsSet = CreateMockDbSet(new List<TerraformDeploymentReceipt>());
            var provenanceSet = CreateMockDbSet(provenance);
            var context = Substitute.For<IDeploymentContext>();
            context.DeploymentResults.Returns(resultsSet);
            context.TerraformDeploymentReceipts.Returns(receiptsSet);
            context.TerraformInventoryProvenance.Returns(provenanceSet);

            var factory = Substitute.For<IDeploymentContextFactory>();
            factory.GetContext().Returns(_ => context);
            var sut = new RequestsPersistentSource(factory, Substitute.For<IClaimsPrincipalReader>());

            // GetTerraformInventoryForEnvironment for Project A result 710 returns ONLY Project A rows (801, 802)
            var projARows = sut.GetTerraformInventoryForEnvironment(700, 710);
            CollectionAssert.AreEquivalent(new[] { 801, 802 }, projARows.Select(r => r.CloudResourceId).ToArray());

            // DeleteTerraformInventoryProvenance for Project A result 710 deletes ONLY Project A rows; Project B (803), unattributed (804), and mixed (805) survive
            sut.DeleteTerraformInventoryProvenance(700, 710);
            CollectionAssert.AreEquivalent(new[] { 803, 804, 805 }, provenance.Select(r => r.CloudResourceId).ToArray());

            // When projectName is null/whitespace (result 730), ONLY exact resultId row matches (unattributed 804 survives)
            provenance.Add(new TerraformInventoryProvenance
            {
                EnvironmentId = 700,
                ComponentId = 70,
                CloudResourceId = 806,
                FirstSeenResultId = 730,
                LastSeenResultId = 730
            });
            var noProjectRows = sut.GetTerraformInventoryForEnvironment(700, 730);
            CollectionAssert.AreEquivalent(new[] { 806 }, noProjectRows.Select(r => r.CloudResourceId).ToArray());
        }

        [TestMethod]
        public void TryClaimEphemeralEnvironmentForTeardown_WithClaimExpiresAtUtc_AtomicallyPersistsPolicySentinel()
        {
            var nowUtc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
            var env = new Environment
            {
                Id = 901,
                Name = "eph-sentinel-claim",
                IsEphemeral = true,
                IsProd = false,
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = nowUtc.AddHours(2),
                LastUpdate = nowUtc.AddMinutes(-10)
            };

            var envs = new List<Environment> { env };
            var envsSet = CreateMockDbSet(envs);
            var reqsSet = CreateMockDbSet(new List<DeploymentRequest>());
            using var dummyContext = CreateContextWithoutEnsureCreated();
            var dbFacade = new TestDatabaseFacade(dummyContext);
            var context = Substitute.For<IDeploymentContext>();
            context.Environments.Returns(envsSet);
            context.DeploymentRequests.Returns(reqsSet);
            context.Database.Returns(dbFacade);
            context.ChangeTracker.Returns(dummyContext.ChangeTracker);

            var factory = Substitute.For<IDeploymentContextFactory>();
            factory.GetContext().Returns(_ => context);

            var sut = new EnvironmentsPersistentSource(
                factory,
                Substitute.For<ISecurityObjectFilter>(),
                Substitute.For<IRolePrivilegesChecker>(),
                Substitute.For<IPropertyValuesPersistentSource>(),
                Substitute.For<ILogger<EnvironmentsPersistentSource>>(),
                Substitute.For<IClaimsPrincipalReader>(),
                Substitute.For<IAccessControlPersistentSource>());

            var claimed = sut.TryClaimEphemeralEnvironmentForTeardown(
                901,
                requireExpired: false,
                nowUtc,
                out var previousState,
                allowReclaimStrandedTearingDown: false,
                claimExpiresAtUtc: EphemeralTeardownSentinels.RetainMetadataExpiryUtc);

            Assert.IsTrue(claimed);
            Assert.AreEqual(EphemeralEnvironmentStates.Ready, previousState);
            Assert.AreEqual(EphemeralEnvironmentStates.TearingDown, env.EphemeralState);
            Assert.AreEqual(EphemeralTeardownSentinels.RetainMetadataExpiryUtc, env.ExpiresAtUtc);
            Assert.AreEqual(nowUtc, env.LastUpdate);
        }

        [TestMethod]
        public void EphemeralLifecycleConstants_AllNewDOrcEphemeralProperties_AreRegisteredAsReserved()
        {
            var newPropertyConstants = new[]
            {
                TerraformDestroyOperationConstants.EphemeralOperationPropertyName,
                TerraformDestroyOperationConstants.EphemeralEnvironmentNamePropertyName,
                TerraformDestroyOperationConstants.EphemeralEnvironmentSlugPropertyName,
                TerraformDestroyOperationConstants.EphemeralEnvironmentTierPropertyName,
                TerraformDestroyOperationConstants.EphemeralBaseEnvironmentNamePropertyName,
                TerraformDestroyOperationConstants.EphemeralExpiresAtUtcPropertyName
            };

            foreach (var constant in newPropertyConstants)
            {
                Assert.Contains(constant, TerraformDestroyOperationConstants.ReservedLifecycleProperties);
                Assert.IsTrue(TerraformDestroyOperationConstants.IsReservedLifecycleProperty(constant));
                Assert.IsTrue(TerraformDestroyOperationConstants.IsReservedLifecycleProperty($"SqlComp:{constant}"));
            }
        }

        [TestMethod]
        public void EnvironmentTemplatesPersistentSource_TeardownComponentIds_RoundTripsOnCreateAndUpdate()
        {
            var projects = new List<Project> { new() { Id = 1, Name = "OnPremProj" } };
            var environments = new List<Environment>();
            var templates = new List<EnvironmentTemplate>();

            var projectsSet = CreateMockDbSet(projects);
            var environmentsSet = CreateMockDbSet(environments);
            var templatesSet = CreateMockDbSet(templates);

            var context = Substitute.For<IDeploymentContext>();
            context.Projects.Returns(projectsSet);
            context.Environments.Returns(environmentsSet);
            context.EnvironmentTemplates.Returns(templatesSet);

            var factory = Substitute.For<IDeploymentContextFactory>();
            factory.GetContext().Returns(_ => context);

            var sut = new EnvironmentTemplatesPersistentSource(factory);

            var created = sut.CreateTemplate(new EnvironmentTemplateApiModel
            {
                ProjectId = 1,
                Name = "OnPrem-SQL-VM-Argo",
                DefaultTier = "ephemeral",
                DefaultTtlMinutes = 120,
                MaxTtlMinutes = 480,
                ProvisionComponentIds = new List<int> { 101, 102, 103 },
                ValidationComponentIds = new List<int> { 104 },
                TeardownComponentIds = new List<int> { 203, 202, 201 }
            }, "alice");

            CollectionAssert.AreEqual(new[] { 203, 202, 201 }, created.TeardownComponentIds.ToArray());

            created.TeardownComponentIds = new List<int> { 201, 202 };
            var updated = sut.UpdateTemplate(created, "bob");
            CollectionAssert.AreEqual(new[] { 201, 202 }, updated.TeardownComponentIds.ToArray());

            var blueprintDef = new EnvironmentBlueprintDefinitionApiModel
            {
                TeardownComponentNames = new List<string> { "Remove-EphemeralArgoCdApp", "Drop-EphemeralSqlDb" }
            };
            CollectionAssert.AreEqual(
                new[] { "Remove-EphemeralArgoCdApp", "Drop-EphemeralSqlDb" },
                blueprintDef.TeardownComponentNames);
        }

        [TestMethod]
        public void GetProvisionedPowerShellComponents_IncludesProvisionedAndExcludesDestroyAndValidationOnlyRequests()
        {
            var env = new Environment { Id = 700, Name = "eph-ps-700", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Ready };
            var projJson = System.Text.Json.JsonSerializer.Serialize(new ProjectApiModel { ProjectId = 1, ProjectName = "OnPremProj" });
            static string MakePsDef(int id, string name) => System.Text.Json.JsonSerializer.Serialize(new ComponentApiModel
            {
                ComponentId = id,
                ComponentName = name,
                ComponentType = ComponentType.PowerShell,
                IsEnabled = true
            });

            var provisionXml = $"<DeploymentRequestDetail><Properties><PropertyPair><Name>{TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName}</Name><Value>700</Value></PropertyPair></Properties></DeploymentRequestDetail>";
            var validationOnlyXml = $"<DeploymentRequestDetail><Properties><PropertyPair><Name>{TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName}</Name><Value>700</Value></PropertyPair><PropertyPair><Name>{TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName}</Name><Value>1001</Value></PropertyPair></Properties></DeploymentRequestDetail>";
            var destroyXml = $"<DeploymentRequestDetail><Properties><PropertyPair><Name>{TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName}</Name><Value>700</Value></PropertyPair><PropertyPair><Name>{TerraformDestroyOperationConstants.EphemeralOperationPropertyName}</Name><Value>{TerraformDestroyOperationConstants.EphemeralOperationDestroyValue}</Value></PropertyPair></Properties></DeploymentRequestDetail>";

            var requests = new List<DeploymentRequest>
            {
                new() { Id = 1001, Environment = "eph-ps-700", Project = "OnPremProj", Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = provisionXml },
                new() { Id = 1002, Environment = "eph-ps-700", Project = "OnPremProj", Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = validationOnlyXml },
                new() { Id = 1003, Environment = "eph-ps-700", Project = "OnPremProj", Status = DeploymentRequestStatus.Completed.ToString(), RequestDetails = destroyXml }
            };
            var definitions = new List<DeploymentRequestDefinition>
            {
                new() { DeploymentRequestId = 1001, Ordinal = 0, ProjectId = 1, ComponentId = 101, ComponentName = "Create-EphemeralSqlDb", ProjectJson = projJson, DefinitionJson = MakePsDef(101, "Create-EphemeralSqlDb") },
                new() { DeploymentRequestId = 1001, Ordinal = 1, ProjectId = 1, ComponentId = 102, ComponentName = "Provision-EphemeralWindowsVm", ProjectJson = projJson, DefinitionJson = MakePsDef(102, "Provision-EphemeralWindowsVm") },
                new() { DeploymentRequestId = 1002, Ordinal = 0, ProjectId = 1, ComponentId = 103, ComponentName = "SmokeTest-ValidationOnly", ProjectJson = projJson, DefinitionJson = MakePsDef(103, "SmokeTest-ValidationOnly") },
                new() { DeploymentRequestId = 1003, Ordinal = 0, ProjectId = 1, ComponentId = 104, ComponentName = "Drop-EphemeralSqlDb", ProjectJson = projJson, DefinitionJson = MakePsDef(104, "Drop-EphemeralSqlDb") }
            };

            var envsSet = CreateMockDbSet(new List<Environment> { env });
            var requestsSet = CreateMockDbSet(requests);
            var definitionsSet = CreateMockDbSet(definitions);
            var receiptsSet = CreateMockDbSet(new List<TerraformDeploymentReceipt>());
            var provenanceSet = CreateMockDbSet(new List<TerraformInventoryProvenance>());
            var resultsSet = CreateMockDbSet(new List<DeploymentResult>());

            var context = Substitute.For<IDeploymentContext>();
            context.Environments.Returns(envsSet);
            context.DeploymentRequests.Returns(requestsSet);
            context.DeploymentRequestDefinitions.Returns(definitionsSet);
            context.TerraformDeploymentReceipts.Returns(receiptsSet);
            context.TerraformInventoryProvenance.Returns(provenanceSet);
            context.DeploymentResults.Returns(resultsSet);

            var factory = Substitute.For<IDeploymentContextFactory>();
            factory.GetContext().Returns(_ => context);

            var sut = new RequestsPersistentSource(factory, Substitute.For<IClaimsPrincipalReader>());

            var provisionedIds = sut.GetProvisionedComponentIdsForEnvironment(700);
            CollectionAssert.AreEqual(new[] { 101, 102 }, provisionedIds.ToArray());

            var provisionedProjects = sut.GetProvisionedProjectsForComponent(700, 101);
            CollectionAssert.AreEqual(new[] { "OnPremProj" }, provisionedProjects.ToArray());

            var provisionedDefs = sut.GetProvisionedComponentDefinitionsForEnvironment(700);
            Assert.HasCount(2, provisionedDefs);
            CollectionAssert.AreEqual(
                new[] { 101, 102 },
                provisionedDefs.Select(d => d.Component.ComponentId).ToArray());
        }

        [TestMethod]
        public void EphemeralEnvironmentPolicy_FormatSlug_NormalizesAndPreventsTruncationCollisions()
        {
            var slugRegex = new System.Text.RegularExpressions.Regex("^[a-z0-9][a-z0-9-]{0,47}$");

            Assert.AreEqual("ephemeral", EphemeralEnvironmentPolicy.FormatSlug(null));
            Assert.AreEqual("ephemeral", EphemeralEnvironmentPolicy.FormatSlug("   "));
            Assert.AreEqual("ephemeral", EphemeralEnvironmentPolicy.FormatSlug("___---!!!"));
            Assert.AreEqual("pr-123-feature-sql-vm", EphemeralEnvironmentPolicy.FormatSlug("  PR_123 Feature/SQL+VM!  "));
            Assert.IsTrue(slugRegex.IsMatch(EphemeralEnvironmentPolicy.FormatSlug("PR_123 Feature/SQL+VM!")));

            var longA = "ephemeral-environment-with-a-very-long-shared-prefix-alpha-1";
            var longB = "ephemeral-environment-with-a-very-long-shared-prefix-alpha-2";
            var slugA = EphemeralEnvironmentPolicy.FormatSlug(longA);
            var slugB = EphemeralEnvironmentPolicy.FormatSlug(longB);

            Assert.IsLessThanOrEqualTo(48, slugA.Length);
            Assert.IsLessThanOrEqualTo(48, slugB.Length);
            Assert.IsTrue(slugRegex.IsMatch(slugA));
            Assert.IsTrue(slugRegex.IsMatch(slugB));
            Assert.AreNotEqual(slugA, slugB);
            Assert.AreEqual(slugA, EphemeralEnvironmentPolicy.FormatSlug(longA.ToUpperInvariant()));
        }

        [TestMethod]
        public void EphemeralEnvironmentPolicy_HostIdentityMatchingAndLoopback_HandlesAllFormats()
        {
            Assert.AreEqual("sql01", EphemeralEnvironmentPolicy.NormalizeHostIdentity("SQL01\\SQLEXPRESS,1433"));
            Assert.AreEqual("sql01.corp.local", EphemeralEnvironmentPolicy.NormalizeHostIdentity("https://SQL01.corp.local:8443/argocd?a=1"));
            Assert.AreEqual("sql01.corp.local", EphemeralEnvironmentPolicy.NormalizeHostIdentity("tcp:sql01.corp.local,1433"));
            Assert.AreEqual("sql01.corp.local", EphemeralEnvironmentPolicy.NormalizeHostIdentity("SQL01.corp.local."));
            Assert.AreEqual("::1", EphemeralEnvironmentPolicy.NormalizeHostIdentity("[::1]:8443"));
            Assert.AreEqual(".", EphemeralEnvironmentPolicy.NormalizeHostIdentity("."));

            var sharedHosts = new[] { "sql01.corp.local", "argo01", "10.0.1.5" };
            Assert.IsTrue(EphemeralEnvironmentPolicy.MatchesInheritedSharedHost("sql01", sharedHosts));
            Assert.IsTrue(EphemeralEnvironmentPolicy.MatchesInheritedSharedHost("SQL01\\INST01,1433", sharedHosts));
            Assert.IsTrue(EphemeralEnvironmentPolicy.MatchesInheritedSharedHost("https://argo01.corp.local:8443/apps", sharedHosts));
            Assert.IsTrue(EphemeralEnvironmentPolicy.MatchesInheritedSharedHost("safe-host; sql01.corp.local,1433", sharedHosts));
            Assert.IsFalse(EphemeralEnvironmentPolicy.MatchesInheritedSharedHost("sql02.corp.local", sharedHosts));
            Assert.IsFalse(EphemeralEnvironmentPolicy.MatchesInheritedSharedHost("sql01.other.local", new[] { "sql01.corp.local" }));
            Assert.IsFalse(EphemeralEnvironmentPolicy.MatchesInheritedSharedHost("10.0.2.9", sharedHosts));

            Assert.IsTrue(EphemeralEnvironmentPolicy.IsLoopbackHost("localhost"));
            Assert.IsTrue(EphemeralEnvironmentPolicy.IsLoopbackHost("https://localhost:5000/api"));
            Assert.IsTrue(EphemeralEnvironmentPolicy.IsLoopbackHost("127.0.0.1:1433"));
            Assert.IsTrue(EphemeralEnvironmentPolicy.IsLoopbackHost("::1"));
            Assert.IsTrue(EphemeralEnvironmentPolicy.IsLoopbackHost("."));
            Assert.IsTrue(EphemeralEnvironmentPolicy.IsLoopbackHost("(local)"));
            Assert.IsFalse(EphemeralEnvironmentPolicy.IsLoopbackHost("sql01.corp.local"));
        }

        [TestMethod]
        public void GetProvisionedPowerShellComponentsAndProperties_EnforcesIncarnationGuardStatusFilterMalformedJsonAndUnscopedOverrides()
        {
            var env = new Environment { Id = 710, Name = "eph-mixed-710", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Ready };
            var projJson = System.Text.Json.JsonSerializer.Serialize(new ProjectApiModel { ProjectId = 1, ProjectName = "HybridProj" });
            static string MakeDef(int id, string name, ComponentType type) => System.Text.Json.JsonSerializer.Serialize(new ComponentApiModel
            {
                ComponentId = id,
                ComponentName = name,
                ComponentType = type,
                IsEnabled = true
            });

            string MakeXml(int envId, string buildUri, string dropLocation, params (string Name, string Value)[] props)
            {
                var pairs = string.Join("", props.Select(p => $"<PropertyPair><Name>{p.Name}</Name><Value>{p.Value}</Value></PropertyPair>"));
                return $"<DeploymentRequestDetail><BuildDetail><Uri>{buildUri}</Uri><DropLocation>{dropLocation}</DropLocation></BuildDetail><Properties><PropertyPair><Name>{TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName}</Name><Value>{envId}</Value></PropertyPair>{pairs}</Properties></DeploymentRequestDetail>";
            }

            var requests = new List<DeploymentRequest>
            {
                // Prior incarnation (envId 709) - must be excluded everywhere
                new() { Id = 2000, Environment = "eph-mixed-710", Project = "HybridProj", Status = DeploymentRequestStatus.Completed.ToString(), BuildNumber = "2026.0", RequestDetails = MakeXml(709, "vstfs:///Build/Build/10", "", ("DbName", "stale-db")) },
                // Executed PS provision (Req 2001)
                new() { Id = 2001, Environment = "eph-mixed-710", Project = "HybridProj", Status = DeploymentRequestStatus.Completed.ToString(), BuildNumber = "2026.1", Components = "Ps-Init", RequestDetails = MakeXml(710, "vstfs:///Build/Build/11", "\\\\drop\\11", ("DbName", "eph-db-1"), ("Ps-Init:ScopedKey", "ps-val")) },
                // Executed TF provision (Req 2002)
                new() { Id = 2002, Environment = "eph-mixed-710", Project = "HybridProj", Status = DeploymentRequestStatus.Completed.ToString(), BuildNumber = "", Components = "Tf-Vnet", RequestDetails = MakeXml(710, "catalog://", "", ("Tf-Vnet:cidr", "10.1.0.0/16")) },
                // Executed PS post-provision (Req 2003)
                new() { Id = 2003, Environment = "eph-mixed-710", Project = "HybridProj", Status = DeploymentRequestStatus.Failed.ToString(), BuildNumber = "2026.2", Components = "Ps-Post", RequestDetails = MakeXml(710, "vstfs:///Build/Build/12", "\\\\drop\\12", ("ArgoApp", "eph-app-710")) },
                // Pending & Cancelling & Cancelled requests - must be excluded
                new() { Id = 2004, Environment = "eph-mixed-710", Project = "HybridProj", Status = DeploymentRequestStatus.Pending.ToString(), BuildNumber = "2026.3", RequestDetails = MakeXml(710, "vstfs:///Build/Build/13", "", ("DbName", "pending-db")) },
                new() { Id = 2005, Environment = "eph-mixed-710", Project = "HybridProj", Status = DeploymentRequestStatus.Cancelling.ToString(), BuildNumber = "2026.4", RequestDetails = MakeXml(710, "vstfs:///Build/Build/14", "", ("DbName", "cancelling-db")) },
                new() { Id = 2006, Environment = "eph-mixed-710", Project = "HybridProj", Status = DeploymentRequestStatus.Cancelled.ToString(), BuildNumber = "2026.5", RequestDetails = MakeXml(710, "vstfs:///Build/Build/15", "", ("DbName", "cancelled-db")) }
            };
            var definitions = new List<DeploymentRequestDefinition>
            {
                new() { DeploymentRequestId = 2000, Ordinal = 0, ProjectId = 1, ComponentId = 199, ComponentName = "Stale-Comp", ProjectJson = projJson, DefinitionJson = MakeDef(199, "Stale-Comp", ComponentType.PowerShell) },
                new() { DeploymentRequestId = 2001, Ordinal = 0, ProjectId = 1, ComponentId = 201, ComponentName = "Ps-Init", ProjectJson = projJson, DefinitionJson = MakeDef(201, "Ps-Init", ComponentType.PowerShell) },
                new() { DeploymentRequestId = 2001, Ordinal = 1, ProjectId = 1, ComponentId = 299, ComponentName = "Malformed-Json", ProjectJson = projJson, DefinitionJson = "{not-valid-json" },
                new() { DeploymentRequestId = 2002, Ordinal = 0, ProjectId = 1, ComponentId = 202, ComponentName = "Tf-Vnet", ProjectJson = projJson, DefinitionJson = MakeDef(202, "Tf-Vnet", ComponentType.Terraform) },
                new() { DeploymentRequestId = 2003, Ordinal = 0, ProjectId = 1, ComponentId = 203, ComponentName = "Ps-Post", ProjectJson = projJson, DefinitionJson = MakeDef(203, "Ps-Post", ComponentType.PowerShell) },
                new() { DeploymentRequestId = 2004, Ordinal = 0, ProjectId = 1, ComponentId = 204, ComponentName = "Pending-Comp", ProjectJson = projJson, DefinitionJson = MakeDef(204, "Pending-Comp", ComponentType.PowerShell) },
                new() { DeploymentRequestId = 2005, Ordinal = 0, ProjectId = 1, ComponentId = 205, ComponentName = "Cancelling-Comp", ProjectJson = projJson, DefinitionJson = MakeDef(205, "Cancelling-Comp", ComponentType.PowerShell) }
            };
            var receipts = new List<TerraformDeploymentReceipt>
            {
                new() { DeploymentResultId = 500, DeploymentRequestId = 2002, EnvironmentId = 710, EnvironmentName = "eph-mixed-710", ProjectName = "HybridProj", ComponentId = 202, ComponentName = "Tf-Vnet", Operation = "Apply" }
            };
            var components = new List<Component>
            {
                new() { Id = 201, Name = "Ps-Init" },
                new() { Id = 202, Name = "Tf-Vnet" },
                new() { Id = 203, Name = "Ps-Post" }
            };

            var envsSet = CreateMockDbSet(new List<Environment> { env });
            var requestsSet = CreateMockDbSet(requests);
            var definitionsSet = CreateMockDbSet(definitions);
            var receiptsSet = CreateMockDbSet(receipts);
            var outcomesSet = CreateMockDbSet(new List<TerraformDeploymentOutcome>());
            var provenanceSet = CreateMockDbSet(new List<TerraformInventoryProvenance>());
            var resultsSet = CreateMockDbSet(new List<DeploymentResult>());
            var componentsSet = CreateMockDbSet(components);

            var context = Substitute.For<IDeploymentContext>();
            context.Environments.Returns(envsSet);
            context.DeploymentRequests.Returns(requestsSet);
            context.DeploymentRequestDefinitions.Returns(definitionsSet);
            context.TerraformDeploymentReceipts.Returns(receiptsSet);
            context.TerraformDeploymentOutcomes.Returns(outcomesSet);
            context.TerraformInventoryProvenance.Returns(provenanceSet);
            context.DeploymentResults.Returns(resultsSet);
            context.Components.Returns(componentsSet);

            var factory = Substitute.For<IDeploymentContextFactory>();
            factory.GetContext().Returns(_ => context);
            var sut = new RequestsPersistentSource(factory, Substitute.For<IClaimsPrincipalReader>());

            // True chronological provisioning order across mixed PS -> TF -> PS, excluding prior incarnation, pending/cancelling, and malformed JSON
            CollectionAssert.AreEqual(new[] { 201, 202, 203 }, sut.GetProvisionedComponentIdsForEnvironment(710).ToArray());

            var defs = sut.GetProvisionedComponentDefinitionsForEnvironment(710);
            CollectionAssert.AreEquivalent(new[] { 201, 202, 203 }, defs.Select(d => d.Component.ComponentId).ToArray());

            // Mixed properties: preserves TF scoped properties AND unscoped PS overrides (not mangled!)
            var props = sut.GetProvisionedRequestPropertiesForEnvironment(710, "HybridProj");
            Assert.IsTrue(props.Any(p => p.PropertyName == "Tf-Vnet:cidr" && p.PropertyValue == "10.1.0.0/16"));
            Assert.IsTrue(props.Any(p => p.PropertyName == "DbName" && p.PropertyValue == "eph-db-1"));
            Assert.IsTrue(props.Any(p => p.PropertyName == "Ps-Init:ScopedKey" && p.PropertyValue == "ps-val"));
            Assert.IsTrue(props.Any(p => p.PropertyName == "ArgoApp" && p.PropertyValue == "eph-app-710"));
            Assert.IsFalse(props.Any(p => p.PropertyName == "Ps-Init:DbName"));

            // FindLatestNonDestroyPowerShellProvisionRequest prefers Completed Req 2001 over Failed Req 2003 (and skips Pending/Cancelling/Cancelled and catalog://)
            var latestPs = sut.FindLatestNonDestroyPowerShellProvisionRequest("eph-mixed-710", "HybridProj", 710);
            Assert.IsNotNull(latestPs);
            Assert.AreEqual(2001, latestPs.Id);
            Assert.AreEqual("2026.1", latestPs.BuildNumber);
        }

        [TestMethod]
        public void FindLatestNonDestroyPowerShellProvisionRequest_RequiresExactIncarnationPowerShellDefAndPrefersCompleted_AndRetainsReceiptBackedCancelledTerraformDefs()
        {
            var env = new Environment { Id = 720, Name = "eph-b4-720", IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Ready };
            var projJson = System.Text.Json.JsonSerializer.Serialize(new ProjectApiModel { ProjectId = 1, ProjectName = "HybridProj" });
            static string MakeDef(int id, string name, ComponentType type) => System.Text.Json.JsonSerializer.Serialize(new ComponentApiModel
            {
                ComponentId = id,
                ComponentName = name,
                ComponentType = type,
                IsEnabled = true
            });

            string MakeXml(int? envId, string buildUri, string dropLocation)
            {
                var envProp = envId.HasValue
                    ? $"<PropertyPair><Name>{TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName}</Name><Value>{envId.Value}</Value></PropertyPair>"
                    : string.Empty;
                return $"<DeploymentRequestDetail><BuildDetail><Uri>{buildUri}</Uri><DropLocation>{dropLocation}</DropLocation></BuildDetail><Properties>{envProp}</Properties></DeploymentRequestDetail>";
            }

            var requests = new List<DeploymentRequest>
            {
                // Un-stamped Completed PS request - must NOT match when ephemeralEnvironmentId=720 is requested
                new() { Id = 3001, Environment = "eph-b4-720", Project = "HybridProj", Status = DeploymentRequestStatus.Completed.ToString(), BuildNumber = "2026.0", RequestDetails = MakeXml(null, "vstfs:///Build/Build/1", "\\\\drop\\1") },
                // Stamped Completed TF-only request - must NOT match because it has no PowerShell definition
                new() { Id = 3002, Environment = "eph-b4-720", Project = "HybridProj", Status = DeploymentRequestStatus.Completed.ToString(), BuildNumber = "2026.1", RequestDetails = MakeXml(720, "vstfs:///Build/Build/2", "\\\\drop\\2") },
                // Stamped Completed PS request - MUST be preferred over newer Failed PS request
                new() { Id = 3003, Environment = "eph-b4-720", Project = "HybridProj", Status = DeploymentRequestStatus.Completed.ToString(), BuildNumber = "2026.2", RequestDetails = MakeXml(720, "vstfs:///Build/Build/3", "\\\\drop\\3") },
                // Stamped newer Failed PS request
                new() { Id = 3004, Environment = "eph-b4-720", Project = "HybridProj", Status = DeploymentRequestStatus.Failed.ToString(), BuildNumber = "2026.3", RequestDetails = MakeXml(720, "vstfs:///Build/Build/4", "\\\\drop\\4") },
                // Later-cancelled request where TF component 305 already produced a durable receipt, while PS component 306 did not
                new() { Id = 3005, Environment = "eph-b4-720", Project = "HybridProj", Status = DeploymentRequestStatus.Cancelled.ToString(), BuildNumber = "2026.4", RequestDetails = MakeXml(720, "vstfs:///Build/Build/5", "\\\\drop\\5") }
            };
            var definitions = new List<DeploymentRequestDefinition>
            {
                new() { DeploymentRequestId = 3001, Ordinal = 0, ProjectId = 1, ComponentId = 301, ComponentName = "Unstamped-Ps", ProjectJson = projJson, DefinitionJson = MakeDef(301, "Unstamped-Ps", ComponentType.PowerShell) },
                new() { DeploymentRequestId = 3002, Ordinal = 0, ProjectId = 1, ComponentId = 302, ComponentName = "Tf-Only", ProjectJson = projJson, DefinitionJson = MakeDef(302, "Tf-Only", ComponentType.Terraform) },
                new() { DeploymentRequestId = 3003, Ordinal = 0, ProjectId = 1, ComponentId = 303, ComponentName = "Completed-Ps", ProjectJson = projJson, DefinitionJson = MakeDef(303, "Completed-Ps", ComponentType.PowerShell) },
                new() { DeploymentRequestId = 3004, Ordinal = 0, ProjectId = 1, ComponentId = 304, ComponentName = "Failed-Ps", ProjectJson = projJson, DefinitionJson = MakeDef(304, "Failed-Ps", ComponentType.PowerShell) },
                new() { DeploymentRequestId = 3005, Ordinal = 0, ProjectId = 1, ComponentId = 305, ComponentName = "Receipted-Cancelled-Tf", ProjectJson = projJson, DefinitionJson = MakeDef(305, "Receipted-Cancelled-Tf", ComponentType.Terraform) },
                new() { DeploymentRequestId = 3005, Ordinal = 1, ProjectId = 1, ComponentId = 306, ComponentName = "Cancelled-Ps", ProjectJson = projJson, DefinitionJson = MakeDef(306, "Cancelled-Ps", ComponentType.PowerShell) }
            };
            var receipts = new List<TerraformDeploymentReceipt>
            {
                new() { DeploymentResultId = 605, DeploymentRequestId = 3005, EnvironmentId = 720, EnvironmentName = "eph-b4-720", ProjectName = "HybridProj", ComponentId = 305, ComponentName = "Receipted-Cancelled-Tf", Operation = "Apply" }
            };

            var envsSet = CreateMockDbSet(new List<Environment> { env });
            var requestsSet = CreateMockDbSet(requests);
            var definitionsSet = CreateMockDbSet(definitions);
            var receiptsSet = CreateMockDbSet(receipts);
            var outcomesSet = CreateMockDbSet(new List<TerraformDeploymentOutcome>());
            var provenanceSet = CreateMockDbSet(new List<TerraformInventoryProvenance>());
            var resultsSet = CreateMockDbSet(new List<DeploymentResult>());
            var componentsSet = CreateMockDbSet(new List<Component>());

            var context = Substitute.For<IDeploymentContext>();
            context.Environments.Returns(envsSet);
            context.DeploymentRequests.Returns(requestsSet);
            context.DeploymentRequestDefinitions.Returns(definitionsSet);
            context.TerraformDeploymentReceipts.Returns(receiptsSet);
            context.TerraformDeploymentOutcomes.Returns(outcomesSet);
            context.TerraformInventoryProvenance.Returns(provenanceSet);
            context.DeploymentResults.Returns(resultsSet);
            context.Components.Returns(componentsSet);

            var factory = Substitute.For<IDeploymentContextFactory>();
            factory.GetContext().Returns(_ => context);
            var sut = new RequestsPersistentSource(factory, Substitute.For<IClaimsPrincipalReader>());

            // 1. Prefers Completed PS request 3003 over Failed PS request 3004, ignores TF-only 3002 and un-stamped 3001
            var selected = sut.FindLatestNonDestroyPowerShellProvisionRequest("eph-b4-720", "HybridProj", 720);
            Assert.IsNotNull(selected);
            Assert.AreEqual(3003, selected.Id);

            // 2. When no stamped request exists for incarnation 721, must NOT fall back to un-stamped row 3001
            var noFallback = sut.FindLatestNonDestroyPowerShellProvisionRequest("eph-b4-720", "HybridProj", 721);
            Assert.IsNull(noFallback);

            // 3. Receipt-backed Terraform component 305 from cancelled request 3005 IS retained, while un-receipted PS 306 is NOT
            var defs = sut.GetProvisionedComponentDefinitionsForEnvironment(720);
            Assert.IsTrue(defs.Any(d => d.Component.ComponentId == 305));
            Assert.IsFalse(defs.Any(d => d.Component.ComponentId == 306));
        }
    }
}
