using Dorc.Api.Tests.Mocks;
using Dorc.ApiModel;
using Dorc.PersistentData;
using Dorc.PersistentData.Contexts;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources;
using Dorc.PersistentData.Repositories;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Environment = Dorc.PersistentData.Model.Environment;

namespace Dorc.Api.Tests.Sources
{
    /// <summary>
    /// Characterization of the tag consumers in the persistent sources. Values that
    /// used to miss because they carried several tags now assert tag-membership
    /// semantics; the shared-tag throw and the permissions filter's
    /// omitted-means-no-filter behaviour are kept behaviour and must survive.
    /// </summary>
    [TestClass]
    public class DatabaseTagSourceCharacterizationTests
    {

        /// <summary>Tag rows for a Database fixture — tags are stored as rows now.</summary>
        private static List<DatabaseTag> DbTags(params string[] tags) =>
            tags.Select(t => new DatabaseTag { Tag = t }).ToList();
        private static IDeploymentContextFactory FactoryFor(IDeploymentContext context)
        {
            var factory = Substitute.For<IDeploymentContextFactory>();
            factory.GetContext().Returns(context);
            return factory;
        }

        private static DatabasesPersistentSource DatabasesSource(IDeploymentContext context) =>
            new(FactoryFor(context),
                Substitute.For<IRolePrivilegesChecker>(),
                Substitute.For<IClaimsPrincipalReader>());

        // ---- Sites 1 & 4: the two GetDatabaseByTag overloads ----

        private static IDeploymentContext ContextWithEnvironmentDatabases(params Database[] databases)
        {
            var context = Substitute.For<IDeploymentContext>();
            var env = new Environment { Id = 42, Name = "Endur DV 10", Databases = databases.ToList() };
            foreach (var db in databases)
                db.Environments = new List<Environment> { env };
            var envSet = DbContextMock.GetQueryableMockDbSet(new List<Environment> { env });
            var dbSet = DbContextMock.GetQueryableMockDbSet(databases.ToList());
            context.Environments.Returns(envSet);
            context.Databases.Returns(dbSet);
            return context;
        }

        [TestMethod]
        public void UpdateDatabase_OmittedOrNullType_PreservesStoredEngine()
        {
            foreach (var payload in new[]
            {
                """{"Id":1,"Name":"analytics","ServerName":"project/service"}""",
                """{"Id":1,"Name":"analytics","ServerName":"project/service","DatabaseType":null}"""
            })
            {
                var existing = new Database
                {
                    Id = 1, Name = "analytics", ServerName = "project/service",
                    DatabaseType = DatabaseType.ClickHouse
                };
                var context = ContextWithEnvironmentDatabases(existing);
                var groups = DbContextMock.GetQueryableMockDbSet(new List<AdGroup>());
                context.AdGroups.Returns(groups);
                var input = System.Text.Json.JsonSerializer.Deserialize<DatabaseApiModel>(payload)!;

                var result = DatabasesSource(context).UpdateDatabase(1, input, new System.Security.Claims.ClaimsPrincipal());

                Assert.AreEqual(DatabaseType.ClickHouse, existing.DatabaseType);
                Assert.AreEqual(DatabaseType.ClickHouse, result!.DatabaseType);
                context.Received(1).SaveChanges();
            }
        }

        [TestMethod]
        public void UpdateDatabase_ExplicitSqlServer_ReplacesStoredEngine()
        {
            var existing = new Database
            {
                Id = 1, Name = "analytics", ServerName = "project/service",
                DatabaseType = DatabaseType.ClickHouse
            };
            var context = ContextWithEnvironmentDatabases(existing);
            var groups = DbContextMock.GetQueryableMockDbSet(new List<AdGroup>());
            context.AdGroups.Returns(groups);

            DatabasesSource(context).UpdateDatabase(1, new DatabaseApiModel
            {
                Id = 1, Name = existing.Name, ServerName = existing.ServerName,
                DatabaseType = DatabaseType.SqlServer
            }, new System.Security.Claims.ClaimsPrincipal());

            Assert.AreEqual(DatabaseType.SqlServer, existing.DatabaseType);
        }

        [TestMethod]
        public void AddDatabase_DefaultsToSqlServer_AndPersistsExplicitEngine()
        {
            foreach (var engine in new DatabaseType?[] { null, DatabaseType.CosmosDb })
            {
                var context = ContextWithEnvironmentDatabases();
                var added = new List<Database>();
                context.Databases.When(d => d.Add(Arg.Any<Database>())).Do(ci => added.Add(ci.Arg<Database>()));
                var groups = DbContextMock.GetQueryableMockDbSet(new List<AdGroup>());
                context.AdGroups.Returns(groups);

                DatabasesSource(context).AddDatabase(new DatabaseApiModel
                {
                    Name = "db", ServerName = "server", DatabaseType = engine
                });

                Assert.AreEqual(engine ?? DatabaseType.SqlServer, added.Single().DatabaseType);
            }
        }

        [TestMethod]
        public void GetDatabaseByTag_EnvironmentOverload_UsesTagMembership()
        {
            var context = ContextWithEnvironmentDatabases(
                new Database { Id = 1, Name = "END_DB_DV10", TagLinks = DbTags("Endur"), ServerName = "s1" },
                new Database { Id = 2, Name = "M1", TagLinks = DbTags("Endur", "Reporting"), ServerName = "s2" });
            var source = DatabasesSource(context);
            var env = new EnvironmentApiModel { EnvironmentId = 42, EnvironmentName = "Endur DV 10" };

            // FLIPPED by S-003: "Endur" now matches the multi-tag row too, so the
            // A shared tag throws; a unique tag resolves the multi-tag row.
            Assert.Throws<InvalidOperationException>(() => source.GetDatabaseByTag(env, "Endur"));
            Assert.AreEqual("M1", source.GetDatabaseByTag(env, "Reporting").Name);
        }

        [TestMethod]
        public void GetDatabaseByTag_EnvNameOverload_UsesTagMembership()
        {
            var context = ContextWithEnvironmentDatabases(
                new Database { Id = 1, Name = "END_DB_DV10", TagLinks = DbTags("Endur"), ServerName = "s1" },
                new Database { Id = 2, Name = "M1", TagLinks = DbTags("Endur", "Reporting"), ServerName = "s2" });
            var source = DatabasesSource(context);

            // FLIPPED by S-003: same tag-membership semantics as the EF overload.
            Assert.Throws<InvalidOperationException>(() => source.GetDatabaseByTag("Endur DV 10", "Endur"));
            Assert.AreEqual("M1", source.GetDatabaseByTag("Endur DV 10", "Reporting")!.Name);
        }

        [TestMethod]
        public void GetDatabaseByTag_BothOverloads_ThrowOnSharedTag()
        {
            // Kept behaviour — tag membership must NOT flip these, and the error
            // message must identify the environment, duplicate tag, and databases.
            var context = ContextWithEnvironmentDatabases(
                new Database { Id = 1, Name = "A", TagLinks = DbTags("Endur"), ServerName = "s1" },
                new Database { Id = 2, Name = "B", TagLinks = DbTags("Endur"), ServerName = null });
            var source = DatabasesSource(context);
            var env = new EnvironmentApiModel { EnvironmentId = 42, EnvironmentName = "Endur DV 10" };

            var envEx = Assert.Throws<InvalidOperationException>(() => source.GetDatabaseByTag(env, "Endur"));
            StringAssert.Contains(envEx.Message, "Endur DV 10");
            StringAssert.Contains(envEx.Message, "'Endur'");
            StringAssert.Contains(envEx.Message, "'A' on 's1'");
            StringAssert.Contains(envEx.Message, "'B'");

            var nameEx = Assert.Throws<InvalidOperationException>(() => source.GetDatabaseByTag("Endur DV 10", "Endur"));
            StringAssert.Contains(nameEx.Message, "Endur DV 10");
            StringAssert.Contains(nameEx.Message, "'Endur'");
            StringAssert.Contains(nameEx.Message, "'A' on 's1'");
            StringAssert.Contains(nameEx.Message, "'B'");
        }

        // ---- Site 2: Endur users join ----

        [TestMethod]
        public void GetEnvironmentUsers_MatchesEndurByTagMembership()
        {
            var context = Substitute.For<IDeploymentContext>();
            var env = new Environment { Id = 42, Name = "Endur DV 10" };
            var endurDb = new Database { Id = 10, Name = "D1", TagLinks = DbTags("Endur") };
            var multiTagDb = new Database { Id = 11, Name = "D2", TagLinks = DbTags("Endur", "Ops") };
            endurDb.Environments = new List<Environment> { env };
            multiTagDb.Environments = new List<Environment> { env };
            var envSet = DbContextMock.GetQueryableMockDbSet(new List<Environment> { env });
            var dbSet = DbContextMock.GetQueryableMockDbSet(new List<Database> { endurDb, multiTagDb });
            var userSet = DbContextMock.GetQueryableMockDbSet(new List<User>
            {
                new() { Id = 1, LanId = "endur.user", LoginId = "endur.user" },
                new() { Id = 2, LanId = "multi.user", LoginId = "multi.user" }
            });
            var envUserSet = DbContextMock.GetQueryableMockDbSet(new List<EnvironmentUser>
            {
                new() { DbId = 10, UserId = 1, PermissionId = 5 },
                new() { DbId = 11, UserId = 2, PermissionId = 5 }
            });
            context.Environments.Returns(envSet);
            context.Databases.Returns(dbSet);
            context.Users.Returns(userSet);
            context.EnvironmentUsers.Returns(envUserSet);
            var source = new UsersPersistentSource(FactoryFor(context), Substitute.For<IClaimsPrincipalReader>());

            var users = source.GetEnvironmentUsers(42, UserAccountType.Endur).ToList();

            // FLIPPED by S-003: the multi-tag database now carries the "Endur" tag,
            // so its user is visible alongside the single-value one.
            Assert.AreEqual(2, users.Count);
            CollectionAssert.AreEquivalent(new[] { "endur.user", "multi.user" },
                users.Select(u => u.LanId).ToArray());
        }

        // ---- Site 3: permissions tag filter ----

        private static UserPermsPersistentSource PermsSourceWithOneMultiTagDb(out IDeploymentContext context)
        {
            context = Substitute.For<IDeploymentContext>();
            var db = new Database { Id = 10, Name = "db1", ServerName = "s1", TagLinks = DbTags("Endur", "Ops") };
            var dbSet = DbContextMock.GetQueryableMockDbSet(new List<Database> { db });
            var userSet = DbContextMock.GetQueryableMockDbSet(new List<User>
            {
                new() { Id = 1, LoginId = "u1", LoginType = "Endur" }
            });
            var envUserSet = DbContextMock.GetQueryableMockDbSet(new List<EnvironmentUser>
            {
                new() { DbId = 10, UserId = 1, PermissionId = 5 }
            });
            var permSet = DbContextMock.GetQueryableMockDbSet(new List<Permission>
            {
                new() { Id = 5, Name = "dbo", DisplayName = "Owner" }
            });
            context.Databases.Returns(dbSet);
            context.Users.Returns(userSet);
            context.EnvironmentUsers.Returns(envUserSet);
            context.Permissions.Returns(permSet);
            return new UserPermsPersistentSource(FactoryFor(context));
        }

        [TestMethod]
        public void GetUserDbPermissions_OmittedTag_AppliesNoFilter()
        {
            // Kept behaviour: an omitted optional tag means "no filter".
            var source = PermsSourceWithOneMultiTagDb(out _);
            Assert.AreEqual(1, source.GetUserDbPermissions("s1", "db1").Count);
            Assert.AreEqual(1, source.GetUserDbPermissions("s1", "db1", null).Count);
        }

        [TestMethod]
        public void GetUserDbPermissions_FilterUsesTagMembership()
        {
            var source = PermsSourceWithOneMultiTagDb(out _);
            // FLIPPED by S-003: the filter is per-tag membership now.
            Assert.AreEqual(1, source.GetUserDbPermissions("s1", "db1", "Endur").Count);
            Assert.AreEqual(1, source.GetUserDbPermissions("s1", "db1", "Ops").Count);
            Assert.AreEqual(0, source.GetUserDbPermissions("s1", "db1", "Endu").Count);
        }

        // ---- Site 5: configuration file path ----

        private static PropertiesPersistentSource PropertiesSourceFor(params Database[] databases)
        {
            var context = Substitute.For<IDeploymentContext>();
            var env = new Environment { Id = 42, Name = "Endur DV 10", Databases = databases.ToList() };
            var envSet = DbContextMock.GetQueryableMockDbSet(new List<Environment> { env });
            context.Environments.Returns(envSet);
            return new PropertiesPersistentSource(FactoryFor(context),
                Substitute.For<ILogger<PropertiesPersistentSource>>());
        }

        [TestMethod]
        public void GetConfigurationFilePath_ResolvesFromEndurTagMembership()
        {
            var environment = new EnvironmentApiModel
            {
                EnvironmentId = 42,
                EnvironmentName = "Endur DV 10",
                Details = new EnvironmentDetailsApiModel { FileShare = @"\\share" }
            };

            var hit = PropertiesSourceFor(new Database { Id = 1, Name = "END_DV10_DB", TagLinks = DbTags("Endur") })
                .GetConfigurationFilePath(environment);
            StringAssert.Contains(hit, "ENDUR_END_DV10.cfg");

            // FLIPPED by S-003: a multi-tag row carrying "Endur" resolves the path.
            var multiTag = PropertiesSourceFor(new Database { Id = 1, Name = "END_DV10_DB", TagLinks = DbTags("Endur", "Ops") })
                .GetConfigurationFilePath(environment);
            StringAssert.Contains(multiTag, "ENDUR_END_DV10.cfg");
        }

        // ---- Null-Type rows are excluded everywhere (gate F-2) ----

        [TestMethod]
        public void NullTypeDatabases_AreExcludedFromTagLookups()
        {
            var context = ContextWithEnvironmentDatabases(
                new Database { Id = 1, Name = "N1", TagLinks = DbTags(), ServerName = "s1" },
                new Database { Id = 2, Name = "E1", TagLinks = DbTags("Endur"), ServerName = "s2" });
            var source = DatabasesSource(context);
            var env = new EnvironmentApiModel { EnvironmentId = 42, EnvironmentName = "Endur DV 10" };

            // Sites 1 & 4: the null-Type row neither matches nor causes a duplicate.
            Assert.AreEqual("E1", source.GetDatabaseByTag(env, "Endur").Name);
            Assert.AreEqual("E1", source.GetDatabaseByTag("Endur DV 10", "Endur")!.Name);
        }

        [TestMethod]
        public void GetConfigurationFilePath_NullTypeExcluded_AndSharedTagThrows()
        {
            var environment = new EnvironmentApiModel
            {
                EnvironmentId = 42,
                EnvironmentName = "Endur DV 10",
                Details = new EnvironmentDetailsApiModel { FileShare = @"\\share" }
            };

            // Site 5, null-Type row excluded (gate F-2).
            var hit = PropertiesSourceFor(
                    new Database { Id = 1, Name = "X1", Tags = null },
                    new Database { Id = 2, Name = "END_DV10_DB", TagLinks = DbTags("Endur") })
                .GetConfigurationFilePath(environment);
            StringAssert.Contains(hit, "ENDUR_END_DV10.cfg");

            // Collision-throw fixture: two databases carrying
            // the Endur tag still throw with an actionable message naming the environment,
            // tag, conflicting databases, and EndurConfigurationFile.
            var ex = Assert.Throws<InvalidOperationException>(() =>
                PropertiesSourceFor(
                        new Database { Id = 1, Name = "A_DB", ServerName = "srv1", TagLinks = DbTags("Endur", "Ops") },
                        new Database { Id = 2, Name = "B_DB", ServerName = null, TagLinks = DbTags("Endur") })
                    .GetConfigurationFilePath(environment));
            StringAssert.Contains(ex.Message, "Endur DV 10");
            StringAssert.Contains(ex.Message, "'Endur'");
            StringAssert.Contains(ex.Message, "'A_DB' on 'srv1'");
            StringAssert.Contains(ex.Message, "'B_DB'");
            StringAssert.Contains(ex.Message, "EndurConfigurationFile");
        }

        [TestMethod]
        public void NullTypeDatabases_AreInvisibleToUsersJoinAndPermsFilter()
        {
            // Sites 2 & 3 (gate F-2): a null-Type database matches no tag.
            var context = Substitute.For<IDeploymentContext>();
            var env = new Environment { Id = 42, Name = "Endur DV 10" };
            var nullDb = new Database { Id = 12, Name = "D3", ServerName = "s1", Tags = null };
            nullDb.Environments = new List<Environment> { env };
            var envSet = DbContextMock.GetQueryableMockDbSet(new List<Environment> { env });
            var dbSet = DbContextMock.GetQueryableMockDbSet(new List<Database> { nullDb });
            var userSet = DbContextMock.GetQueryableMockDbSet(new List<User>
            {
                new() { Id = 3, LanId = "null.user", LoginId = "null.user" }
            });
            var envUserSet = DbContextMock.GetQueryableMockDbSet(new List<EnvironmentUser>
            {
                new() { DbId = 12, UserId = 3, PermissionId = 5 }
            });
            var permSet = DbContextMock.GetQueryableMockDbSet(new List<Permission>
            {
                new() { Id = 5, Name = "dbo", DisplayName = "Owner" }
            });
            context.Environments.Returns(envSet);
            context.Databases.Returns(dbSet);
            context.Users.Returns(userSet);
            context.EnvironmentUsers.Returns(envUserSet);
            context.Permissions.Returns(permSet);

            var usersSource = new UsersPersistentSource(FactoryFor(context), Substitute.For<IClaimsPrincipalReader>());
            Assert.AreEqual(0, usersSource.GetEnvironmentUsers(42, UserAccountType.Endur).Count());

            var permsSource = new UserPermsPersistentSource(FactoryFor(context));
            Assert.AreEqual(0, permsSource.GetUserDbPermissions("s1", "D3", "Endur").Count);
            Assert.AreEqual(1, permsSource.GetUserDbPermissions("s1", "D3").Count);
        }

        // ---- Padding can no longer make a row unmatchable ----

        [TestMethod]
        public void PaddedInput_IsTrimmedOnWrite_SoBothLookupsAgree()
        {
            // The old delimited column had an asymmetry worth a test: a padded entry
            // ("Endur ;Ops") missed at the EF sites, because the delimiter-wrap LIKE
            // was exact about whitespace, while in-memory sites trimmed and matched.
            // Rows remove the asymmetry at the source - every entry point trims, so a
            // padded tag never reaches storage and both lookups see the same thing.
            var context = ContextWithEnvironmentDatabases();
            var added = new List<Database>();
            context.Databases.When(d => d.Add(Arg.Any<Database>())).Do(ci => added.Add(ci.Arg<Database>()));
            var adGroupSet = DbContextMock.GetQueryableMockDbSet(new List<AdGroup>());
            context.AdGroups.Returns(adGroupSet);

            DatabasesSource(context).AddDatabase(new DatabaseApiModel
            {
                Name = "P1", ServerName = "s1", Tags = new[] { "  Endur  ", "Ops" }
            });

            CollectionAssert.AreEqual(new[] { "Endur", "Ops" },
                added.Single().TagLinks.Select(t => t.Tag).ToArray());
        }

        [TestMethod]
        public void WriteNormalization_TrimsDedupsAndPreservesOrder()
        {
            var context = ContextWithEnvironmentDatabases();
            var addedDatabases = new List<Database>();
            context.Databases.When(x => x.Add(Arg.Any<Database>()))
                .Do(call => addedDatabases.Add(call.Arg<Database>()));
            var adGroupSet = DbContextMock.GetQueryableMockDbSet(new List<AdGroup>());
            context.AdGroups.Returns(adGroupSet);
            var source = DatabasesSource(context);

            source.AddDatabase(new DatabaseApiModel
            { Name = "N1", ServerName = "s9", Tags = new[] { "Endur", "Ops", "", "Endur" } });

            // Rows are the source of truth; the deprecated column is dual-written
            // until the follow-up release drops it, so both must agree.
            CollectionAssert.AreEqual(new[] { "Endur", "Ops" },
                addedDatabases.Single().TagLinks.Select(t => t.Tag).ToArray());
            Assert.AreEqual("Endur;Ops", addedDatabases.Single().Tags);
        }

        [TestMethod]
        public void ServersPersistentSource_GetByIdUpdateDeleteAndByEnvId_IncludeEnvironmentNamesAndHandleMissingServerIds()
        {
            var context = Substitute.For<IDeploymentContext>();
            var envObjId = Guid.NewGuid();
            var env = new Environment { Id = 42, Name = "Endur DV 10", ObjectId = envObjId };
            var srv = new Server
            {
                Id = 10,
                Name = "SRV01",
                OsName = "Windows Server 2022",
                TagLinks = new List<ServerTag> { new() { Tag = "appserv" }, new() { Tag = "Patching" } },
                Environments = new List<Environment> { env }
            };
            env.Servers = new List<Server> { srv };

            var serverList = new List<Server> { srv };
            var envSet = DbContextMock.GetQueryableMockDbSet(new List<Environment> { env });
            var srvSet = DbContextMock.GetQueryableMockDbSet(serverList);
            var obsSet = DbContextMock.GetQueryableMockDbSet(new List<DaemonObservation>());
            var acSet = DbContextMock.GetQueryableMockDbSet(new List<AccessControl>
            {
                new() { Id = 1, ObjectId = envObjId, Sid = "sid-write", Allow = (int)AccessLevel.Write, Deny = 0 }
            });
            context.Environments.Returns(envSet);
            context.Servers.Returns(srvSet);
            context.DaemonObservations.Returns(obsSet);
            context.AccessControls.Returns(acSet);

            var roleChecker = Substitute.For<IRolePrivilegesChecker>();
            var claimsReader = Substitute.For<IClaimsPrincipalReader>();
            var user = new System.Security.Claims.ClaimsPrincipal();
            roleChecker.IsAdmin(user).Returns(false);
            claimsReader.GetIdentifiersForUser(user).Returns(new List<string> { "sid-write" });
            claimsReader.GetUserLogin(user).Returns("test.user");

            var source = new ServersPersistentSource(FactoryFor(context), roleChecker, claimsReader);

            // 1. GetServer(int, IPrincipal) includes EnvironmentNames and evaluates UserEditable against attached environments
            var byId = source.GetServer(10, user) ?? throw new InvalidOperationException("Expected GetServer(10) to return a server.");
            CollectionAssert.AreEqual(new[] { "Endur DV 10" }, byId.EnvironmentNames.ToArray());
            Assert.IsTrue(byId.UserEditable);

            // When user lacks Write privilege on the attached environment, UserEditable must be false (not vacuously true!)
            claimsReader.GetIdentifiersForUser(user).Returns(new List<string> { "sid-other" });
            var byIdUneditable = source.GetServer(10, user) ?? throw new InvalidOperationException("Expected GetServer(10) to return a server.");
            Assert.IsFalse(byIdUneditable.UserEditable);
            claimsReader.GetIdentifiersForUser(user).Returns(new List<string> { "sid-write" });

            // 2. GetServersForEnvId and GetEnvContentAppServersForEnvId populate EnvironmentNames and Tags
            var byEnvId = source.GetServersForEnvId(42).ToList();
            Assert.AreEqual(1, byEnvId.Count);
            CollectionAssert.AreEqual(new[] { "Endur DV 10" }, byEnvId[0].EnvironmentNames.ToArray());

            var appSrvs = source.GetEnvContentAppServersForEnvId(42).ToList();
            Assert.AreEqual(1, appSrvs.Count);
            CollectionAssert.AreEqual(new[] { "Endur DV 10" }, appSrvs[0].EnvironmentNames.ToArray());

            // 3. UpdateServer returns null when serverId does not exist, and preserves EnvironmentNames when found
            Assert.IsNull(source.UpdateServer(999, new ServerApiModel { Name = "Missing" }, user));

            var updated = source.UpdateServer(10, new ServerApiModel
            {
                ServerId = 10,
                Name = "SRV01",
                OsName = "Windows Server 2025",
                Tags = new[] { "appserv", "UpdatedTag" }
            }, user) ?? throw new InvalidOperationException("Expected UpdateServer(10) to return updated server.");
            Assert.AreEqual("Windows Server 2025", updated.OsName);
            CollectionAssert.AreEqual(new[] { "Endur DV 10" }, updated.EnvironmentNames.ToArray());
            CollectionAssert.AreEqual(new[] { "appserv", "UpdatedTag" }, updated.Tags.ToArray());

            // 4. DeleteServer returns false when serverId does not exist, and true when deleted
            Assert.IsFalse(source.DeleteServer(999));
            Assert.IsTrue(source.DeleteServer(10));
        }

        [TestMethod]
        public void DatabasesAndDaemonsPersistentSources_IncludeGroupAndEnvironmentNamesAcrossAllLookups()
        {
            var context = Substitute.For<IDeploymentContext>();
            var adGroup = new AdGroup { Id = 7, Name = "OTHER" };
            var env = new Environment { Id = 42, Name = "Endur DV 10", ObjectId = Guid.NewGuid(), ThinClientServer = "Endur" };
            var db = new Database
            {
                Id = 5,
                Name = "END_DB_DV10",
                ServerName = "SQL01",
                DatabaseType = DatabaseType.SqlServer,
                GroupId = 7,
                Group = adGroup,
                TagLinks = DbTags("Endur", "Reporting"),
                Environments = new List<Environment> { env }
            };
            env.Databases = new List<Database> { db };

            var srv = new Server
            {
                Id = 10,
                Name = "SRV01",
                OsName = "Windows",
                TagLinks = new List<ServerTag> { new() { Tag = "DaemonHost" } },
                Environments = new List<Environment> { env }
            };
            var daemon = new Daemon { Id = 3, Name = "EndurService", Server = new List<Server> { srv } };
            var envUser = new EnvironmentUser
            {
                Database = db,
                User = new User { LoginId = "endur_user", LoginType = "Endur" }
            };

            var envSet = DbContextMock.GetQueryableMockDbSet(new List<Environment> { env });
            var dbSet = DbContextMock.GetQueryableMockDbSet(new List<Database> { db });
            var adGroupSet = DbContextMock.GetQueryableMockDbSet(new List<AdGroup> { adGroup });
            var daemonSet = DbContextMock.GetQueryableMockDbSet(new List<Daemon> { daemon });
            var envUserSet = DbContextMock.GetQueryableMockDbSet(new List<EnvironmentUser> { envUser });
            var acSet = DbContextMock.GetQueryableMockDbSet(new List<AccessControl>());

            context.Environments.Returns(envSet);
            context.Databases.Returns(dbSet);
            context.AdGroups.Returns(adGroupSet);
            context.Daemons.Returns(daemonSet);
            context.EnvironmentUsers.Returns(envUserSet);
            context.AccessControls.Returns(acSet);

            var dbSource = DatabasesSource(context);
            var user = new System.Security.Claims.ClaimsPrincipal();

            // GetDatabase(int), GetDatabases(), GetDatabaseByTag(string, string), GetDatabasesForEnvironmentName(string),
            // GetApplicationDatabaseForEnvFilter, and UpdateDatabase must all preserve AdGroup ("OTHER") and EnvironmentNames ("Endur DV 10")
            var byId = dbSource.GetDatabase(5) ?? throw new InvalidOperationException("Expected GetDatabase(5) to return database.");
            Assert.AreEqual("OTHER", byId.AdGroup);
            CollectionAssert.AreEqual(new[] { "Endur DV 10" }, byId.EnvironmentNames.ToArray());

            var allDbs = dbSource.GetDatabases().ToList();
            Assert.AreEqual(1, allDbs.Count);
            Assert.AreEqual("OTHER", allDbs[0].AdGroup);
            CollectionAssert.AreEqual(new[] { "Endur DV 10" }, allDbs[0].EnvironmentNames.ToArray());

            var byTag = dbSource.GetDatabaseByTag("Endur DV 10", "Reporting") ?? throw new InvalidOperationException("Expected GetDatabaseByTag to return database.");
            Assert.AreEqual("OTHER", byTag.AdGroup);
            CollectionAssert.AreEqual(new[] { "Endur DV 10" }, byTag.EnvironmentNames.ToArray());

            var byEnvName = dbSource.GetDatabasesForEnvironmentName("Endur DV 10").ToList();
            Assert.AreEqual(1, byEnvName.Count);
            Assert.AreEqual("OTHER", byEnvName[0].AdGroup);
            CollectionAssert.AreEqual(new[] { "Endur DV 10" }, byEnvName[0].EnvironmentNames.ToArray());

            var byEnvFilter = dbSource.GetApplicationDatabaseForEnvFilter("endur_user", "Endur", "Endur DV 10")
                ?? throw new InvalidOperationException("Expected GetApplicationDatabaseForEnvFilter to return database.");
            Assert.AreEqual("OTHER", byEnvFilter.AdGroup);
            CollectionAssert.AreEqual(new[] { "Endur DV 10" }, byEnvFilter.EnvironmentNames.ToArray());

            var updated = dbSource.UpdateDatabase(5, new DatabaseApiModel
            {
                Id = 5,
                Name = "END_DB_DV10",
                ServerName = "SQL01",
                AdGroup = "OTHER",
                Tags = new[] { "Endur", "Reporting" }
            }, user) ?? throw new InvalidOperationException("Expected UpdateDatabase(5) to return database.");
            Assert.AreEqual("OTHER", updated.AdGroup);
            CollectionAssert.AreEqual(new[] { "Endur DV 10" }, updated.EnvironmentNames.ToArray());

            // DaemonsPersistentSource.GetServersForDaemon populates EnvironmentNames and Tags
            var daemonsSource = new DaemonsPersistentSource(
                FactoryFor(context),
                Substitute.For<Dorc.PersistentData.Sources.Interfaces.IDaemonObservationPersistentSource>());
            var daemonServers = daemonsSource.GetServersForDaemon(3).ToList();
            Assert.AreEqual(1, daemonServers.Count);
            CollectionAssert.AreEqual(new[] { "Endur DV 10" }, daemonServers[0].EnvironmentNames.ToArray());
            CollectionAssert.AreEqual(new[] { "DaemonHost" }, daemonServers[0].Tags.ToArray());
        }
    }
}
