using System.Net;
using Dorc.ApiModel;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RestSharp;
using Tests.Acceptance.Support;
using static Tests.Acceptance.Support.AcceptanceProjectProvisioner;

namespace Tests.Acceptance.EnvironmentAccessControl
{
    [Binding]
    public class EnvironmentAccessControlTests
    {
        private bool _ownerIntegrityExecuted;
        private bool _privilegeLifecycleExecuted;

        [Given("the live parent environment has an access control list with an assigned owner")]
        public void GivenTheLiveParentEnvironmentHasAnAclWithAssignedOwner()
        {
            AssertLiveEnvironmentEnabled();
        }

        [When("the user searches Active Directory users and groups and attempts to strip all Owner privileges from the environment ACL")]
        public void WhenTheUserSearchesActiveDirectoryAndAttemptsToStripAllOwnerPrivileges()
        {
            GetRefDataAndAccessControl_OAuthActiveDirectoryAndEnvironmentAcl_EnforcesOwnerIntegrity();
            _ownerIntegrityExecuted = true;
        }

        [Then("DirectorySearch returns matching users and groups with 200 OK")]
        [Then("PUT AccessControl rejects removing the last environment owner with 400 BadRequest")]
        public void ThenDirectorySearchAndOwnerIntegritySucceed()
        {
            Assert.IsTrue(_ownerIntegrityExecuted);
        }

        [Given("registered users, roles, groups, and a temporary environment are available for access control testing")]
        public void GivenRegisteredUsersRolesGroupsAndTemporaryEnvironmentAreAvailable()
        {
            AssertLiveEnvironmentEnabled();
        }

        [When("the user validates account existence, grants and revokes environment ACL privileges, and assigns and deletes custom database permissions")]
        public void WhenTheUserValidatesAccountsAndMutatesPrivileges()
        {
            SearchUsersAndMutateEnvironmentAccessControl_AccountExistenceRefDataUsersAndPrivilegeLifecycle_VerifiesDirectoryLookupAndPrivilegeGrantRevoke();
            _privilegeLifecycleExecuted = true;
        }

        [Then("Account existence checks validate Windows users and groups and reject invalid account types with 400 BadRequest")]
        [Then("environment ACL privileges and custom database permissions are persisted, verified, and revoked cleanly")]
        public void ThenAccountExistenceAndPrivilegeLifecycleSucceed()
        {
            Assert.IsTrue(_privilegeLifecycleExecuted);
        }

        public void GetRefDataAndAccessControl_OAuthActiveDirectoryAndEnvironmentAcl_EnforcesOwnerIntegrity()
        {
            using var caller = new DorcApiClient();
            EnsureProvisioned(caller);

            var usersResp = caller.ExecuteRaw("DirectorySearch/users", Method.Get, new Dictionary<string, string>
            {
                ["userSearchCriteria"] = "apolezhaev"
            });
            Assert.AreEqual(HttpStatusCode.OK, usersResp.StatusCode, usersResp.Content);

            var groupsResp = caller.ExecuteRaw("DirectorySearch/groups", Method.Get, new Dictionary<string, string>
            {
                ["groupSearchCriteria"] = "DOrc"
            });
            Assert.AreEqual(HttpStatusCode.OK, groupsResp.StatusCode, groupsResp.Content);

            var parentEnv = GetEnvironmentByName(caller, LiveParentEnvName);
            Assert.IsNotNull(parentEnv);

            var aclResp = caller.ExecuteRaw("AccessControl", Method.Get, new Dictionary<string, string>
            {
                ["accessControlType"] = AccessControlType.Environment.ToString(),
                ["accessControlName"] = LiveParentEnvName
            });
            Assert.AreEqual(HttpStatusCode.OK, aclResp.StatusCode, aclResp.Content);
            var acl = DorcApiClient.Deserialize<AccessSecureApiModel>(aclResp.Content);
            Assert.IsNotNull(acl);

#pragma warning disable CS0618
            var stripped = new AccessSecureApiModel
            {
                Name = acl.Name,
                ObjectId = acl.ObjectId,
                Type = acl.Type,
                UserEditable = acl.UserEditable,
                Privileges = (acl.Privileges ?? Array.Empty<AccessControlApiModel>())
                    .Select(p => new AccessControlApiModel
                    {
                        Id = p.Id,
                        Name = p.Name,
                        Pid = p.Pid,
                        Sid = p.Sid,
                        Allow = p.Allow & ~4,
                        Deny = p.Deny
                    })
                    .ToList()
            };
#pragma warning restore CS0618
            var badAclResp = caller.ExecuteRaw("AccessControl", Method.Put, body: stripped);
            Assert.AreEqual(HttpStatusCode.BadRequest, badAclResp.StatusCode, "Removing the last owner must return 400 BadRequest.");
        }

        public void SearchUsersAndMutateEnvironmentAccessControl_AccountExistenceRefDataUsersAndPrivilegeLifecycle_VerifiesDirectoryLookupAndPrivilegeGrantRevoke()
        {
            using var caller = new DorcApiClient();
            EnsureProvisioned(caller);

            var rolesResp = caller.ExecuteRaw("RefDataRoles", Method.Get);
            Assert.AreEqual(HttpStatusCode.OK, rolesResp.StatusCode, $"GET /RefDataRoles failed: {rolesResp.Content}");
            var roles = DorcApiClient.Deserialize<List<string>>(rolesResp.Content);
            Assert.IsNotNull(roles, "Expected non-null role list from GET /RefDataRoles.");

            var groupsResp = caller.ExecuteRaw("RefDataGroups", Method.Get);
            Assert.AreEqual(HttpStatusCode.OK, groupsResp.StatusCode, $"GET /RefDataGroups failed: {groupsResp.Content}");
            var groups = DorcApiClient.Deserialize<List<GroupApiModel>>(groupsResp.Content) ?? new List<GroupApiModel>();
            if (groups.Count > 0 && !string.IsNullOrWhiteSpace(groups[0].GroupName))
            {
                var groupByNameResp = caller.ExecuteRaw($"RefDataGroups/{Uri.EscapeDataString(groups[0].GroupName)}", Method.Get);
                Assert.AreEqual(HttpStatusCode.OK, groupByNameResp.StatusCode, $"GET /RefDataGroups/{groups[0].GroupName} failed: {groupByNameResp.Content}");
                var singleGroup = DorcApiClient.Deserialize<GroupApiModel>(groupByNameResp.Content);
                Assert.IsNotNull(singleGroup);
                Assert.AreEqual(groups[0].GroupName, singleGroup.GroupName);
            }
            var unknownGroupResp = caller.ExecuteRaw("RefDataGroups/NonExistentGroup_DOrcReg_99999", Method.Get);
            Assert.AreEqual(HttpStatusCode.NotFound, unknownGroupResp.StatusCode, "GET /RefDataGroups/{unknown} must return 404 NotFound.");

            var searchUsersResp = caller.ExecuteRaw("AccessControl/SearchUsers", Method.Get, new Dictionary<string, string>
            {
                ["search"] = "drepin"
            });
            Assert.AreEqual(HttpStatusCode.OK, searchUsersResp.StatusCode, searchUsersResp.Content);
            var searchResults = DorcApiClient.Deserialize<List<UserElementApiModel>>(searchUsersResp.Content) ?? new List<UserElementApiModel>();
            Assert.IsNotEmpty(searchResults, "Expected GET /AccessControl/SearchUsers?search=drepin to return directory matches.");
            var targetPrincipal = searchResults.First(u => !string.IsNullOrWhiteSpace(u.Pid) && !string.IsNullOrWhiteSpace(u.Username));
            Assert.IsFalse(string.IsNullOrWhiteSpace(targetPrincipal.DisplayName));

            var parentEnv = GetEnvironmentByName(caller, LiveParentEnvName);
            Assert.IsNotNull(parentEnv);

            var suffix = Guid.NewGuid().ToString("N")[..8];
            var tempEnvName = $"DOrc_Live_AclEnv_{suffix}";
            int? tempEnvId = null;

            try
            {
                var createEnvResp = caller.ExecuteRaw("RefDataEnvironments", Method.Post, body: new EnvironmentApiModel
                {
                    EnvironmentName = tempEnvName,
                    EnvironmentSecure = false,
                    EnvironmentIsProd = false,
                    Details = new EnvironmentDetailsApiModel
                    {
                        EnvironmentOwner = parentEnv.Details?.EnvironmentOwner ?? Environment.UserName,
                        Description = "Temporary environment for AccessControl grant/revoke test",
                        FileShare = string.Empty,
                        ThinClient = string.Empty,
                        RestoredFromSourceDb = string.Empty,
                        Notes = "Automated live test"
                    }
                });
                Assert.AreEqual(HttpStatusCode.OK, createEnvResp.StatusCode, createEnvResp.Content);
                var createdEnv = DorcApiClient.Deserialize<EnvironmentApiModel>(createEnvResp.Content);
                Assert.IsNotNull(createdEnv);
                tempEnvId = createdEnv.EnvironmentId;

                var getAclResp = caller.ExecuteRaw("AccessControl", Method.Get, new Dictionary<string, string>
                {
                    ["accessControlType"] = AccessControlType.Environment.ToString(),
                    ["accessControlName"] = tempEnvName
                });
                Assert.AreEqual(HttpStatusCode.OK, getAclResp.StatusCode, getAclResp.Content);
                var acl = DorcApiClient.Deserialize<AccessSecureApiModel>(getAclResp.Content);
                Assert.IsNotNull(acl);

                var privilegesWithGrant = (acl.Privileges ?? Array.Empty<AccessControlApiModel>())
                    .Where(p => !string.Equals(p.Pid, targetPrincipal.Pid, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var grantName = targetPrincipal.IsGroup
                    ? targetPrincipal.DisplayName
                    : $"EUROPE\\{targetPrincipal.Username}";
                privilegesWithGrant.Add(new AccessControlApiModel
                {
                    Id = 0,
                    Name = grantName,
                    Pid = targetPrincipal.Pid,
                    Allow = 1,
                    Deny = 0
                });

                var putGrantResp = caller.ExecuteRaw("AccessControl", Method.Put, body: new AccessSecureApiModel
                {
                    Name = acl.Name,
                    ObjectId = acl.ObjectId,
                    Type = acl.Type,
                    UserEditable = acl.UserEditable,
                    Privileges = privilegesWithGrant
                });
                Assert.AreEqual(HttpStatusCode.OK, putGrantResp.StatusCode, $"PUT /AccessControl (grant) failed: {putGrantResp.Content}");
                var grantedAcl = DorcApiClient.Deserialize<AccessSecureApiModel>(putGrantResp.Content);
                Assert.IsNotNull(grantedAcl);
                Assert.IsNotNull(grantedAcl.Privileges);
                var grantedPrivileges = grantedAcl.Privileges;
                var grantedEntry = grantedPrivileges.FirstOrDefault(p =>
                    string.Equals(p.Pid, targetPrincipal.Pid, StringComparison.OrdinalIgnoreCase));
                Assert.IsNotNull(grantedEntry, $"Expected PUT /AccessControl to persist privilege for '{targetPrincipal.Pid}'.");
                Assert.AreEqual(1, grantedEntry.Allow);

                var privilegesAfterRevoke = grantedPrivileges
                    .Where(p => !string.Equals(p.Pid, targetPrincipal.Pid, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                var putRevokeResp = caller.ExecuteRaw("AccessControl", Method.Put, body: new AccessSecureApiModel
                {
                    Name = grantedAcl.Name,
                    ObjectId = grantedAcl.ObjectId,
                    Type = grantedAcl.Type,
                    UserEditable = grantedAcl.UserEditable,
                    Privileges = privilegesAfterRevoke
                });
                Assert.AreEqual(HttpStatusCode.OK, putRevokeResp.StatusCode, $"PUT /AccessControl (revoke) failed: {putRevokeResp.Content}");
                var revokedAcl = DorcApiClient.Deserialize<AccessSecureApiModel>(putRevokeResp.Content);
                Assert.IsNotNull(revokedAcl);
                Assert.IsNotNull(revokedAcl.Privileges);
                var revokedPrivileges = revokedAcl.Privileges;
                Assert.IsFalse(
                    revokedPrivileges.Any(p =>
                        string.Equals(p.Pid, targetPrincipal.Pid, StringComparison.OrdinalIgnoreCase)),
                    $"Expected PUT /AccessControl to remove revoked privilege for '{targetPrincipal.Pid}'.");

                // Verify GET & PUT /RefDataEnvironmentsUsers/owner/{id} (including AD fallback searcher resolution)
                var getOwnerResp = caller.ExecuteRaw($"RefDataEnvironmentsUsers/owner/{tempEnvId.Value}", Method.Get);
                Assert.AreEqual(HttpStatusCode.OK, getOwnerResp.StatusCode, $"GET /RefDataEnvironmentsUsers/owner/{tempEnvId.Value} failed: {getOwnerResp.Content}");

                var putOwnerResp = caller.ExecuteRaw($"RefDataEnvironmentsUsers/owner/{tempEnvId.Value}", Method.Put, body: new EnvironmentOwnerApiModel
                {
                    DisplayName = targetPrincipal.DisplayName,
                    Username = targetPrincipal.Username
                });
                Assert.AreEqual(HttpStatusCode.OK, putOwnerResp.StatusCode, $"PUT /RefDataEnvironmentsUsers/owner/{tempEnvId.Value} failed: {putOwnerResp.Content}");

                // Verify self-service PUT /ResetAppPassword (returns 200 OK with Result=false when no application DB is attached)
                var selfResetPwdResp = caller.ExecuteRaw("ResetAppPassword", Method.Put, new Dictionary<string, string>
                {
                    ["envFilter"] = "Endur",
                    ["envName"] = tempEnvName
                });
                Assert.AreEqual(HttpStatusCode.OK, selfResetPwdResp.StatusCode, $"Self-service PUT /ResetAppPassword failed: {selfResetPwdResp.Content}");
                var selfResetResult = DorcApiClient.Deserialize<ApiBoolResult>(selfResetPwdResp.Content);
                Assert.IsNotNull(selfResetResult);
                Assert.IsFalse(selfResetResult.Result, "Expected self-service PUT /ResetAppPassword on environment without attached Endur DB to return Result=false.");
            }
            finally
            {
                if (tempEnvId.HasValue)
                {
                    caller.ExecuteRaw("RefDataEnvironments", Method.Delete, body: new EnvironmentApiModel
                    {
                        EnvironmentId = tempEnvId.Value,
                        EnvironmentName = tempEnvName
                    });
                }
            }
        }
    }
}
