using Dorc.ApiModel;
using Dorc.PersistentData.Sources;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class RequestsStatusFilterTests
    {
        private static IQueryable<DeploymentRequestApiModel> SampleRequests() =>
            new[]
            {
                new DeploymentRequestApiModel
                {
                    Id = 1,
                    Project = "Alpha.Trading.Core",
                    EnvironmentName = "SEFE-DV-01",
                    BuildNumber = "2026.12.1",
                    UserName = "alice"
                },
                new DeploymentRequestApiModel
                {
                    Id = 2,
                    Project = "Beta.Settlement",
                    EnvironmentName = "SEFE-QA-02",
                    BuildNumber = "2026.12.2-hotfix",
                    UserName = "bob"
                },
                new DeploymentRequestApiModel
                {
                    Id = 3,
                    Project = "Gamma.Trading.Web",
                    EnvironmentName = "SEFE-PR-01",
                    BuildNumber = "2026.11.9",
                    UserName = "charlie"
                }
            }.AsQueryable();

        [TestMethod]
        public void ProjectFilter_MatchesSubstringNotJustPrefix()
        {
            var filters = new List<PagedDataFilter>
            {
                new() { Path = "Project", FilterValue = "Trading" }
            };

            var ids = RequestsStatusPersistentSource
                .ApplyFilters(SampleRequests(), filters)
                .Select(r => r.Id)
                .ToArray();

            CollectionAssert.AreEqual(new[] { 1, 3 }, ids);
        }

        [TestMethod]
        public void EnvironmentNameFilter_MatchesSubstringNotJustPrefix()
        {
            var filters = new List<PagedDataFilter>
            {
                new() { Path = "EnvironmentName", FilterValue = "QA-02" }
            };

            var ids = RequestsStatusPersistentSource
                .ApplyFilters(SampleRequests(), filters)
                .Select(r => r.Id)
                .ToArray();

            CollectionAssert.AreEqual(new[] { 2 }, ids);
        }

        [TestMethod]
        public void BuildNumberFilter_MatchesSubstring()
        {
            var filters = new List<PagedDataFilter>
            {
                new() { Path = "BuildNumber", FilterValue = "hotfix" }
            };

            var ids = RequestsStatusPersistentSource
                .ApplyFilters(SampleRequests(), filters)
                .Select(r => r.Id)
                .ToArray();

            CollectionAssert.AreEqual(new[] { 2 }, ids);
        }

        [TestMethod]
        public void EnvironmentNameExactFilter_RequiresExactEquality()
        {
            var partialMatch = RequestsStatusPersistentSource
                .ApplyFilters(SampleRequests(), new List<PagedDataFilter>
                {
                    new() { Path = "EnvironmentNameExact", FilterValue = "DV-01" }
                })
                .ToArray();

            Assert.IsEmpty(partialMatch);

            var exactMatch = RequestsStatusPersistentSource
                .ApplyFilters(SampleRequests(), new List<PagedDataFilter>
                {
                    new() { Path = "EnvironmentNameExact", FilterValue = "SEFE-DV-01" }
                })
                .Select(r => r.Id)
                .ToArray();

            CollectionAssert.AreEqual(new[] { 1 }, exactMatch);
        }

        [TestMethod]
        public void DistinctDetailFilters_CombineWithAndSemantics()
        {
            var filters = new List<PagedDataFilter>
            {
                new() { Path = "Project", FilterValue = "Trading" },
                new() { Path = "EnvironmentName", FilterValue = "PR-01" }
            };

            var ids = RequestsStatusPersistentSource
                .ApplyFilters(SampleRequests(), filters)
                .Select(r => r.Id)
                .ToArray();

            CollectionAssert.AreEqual(new[] { 3 }, ids);
        }

        [TestMethod]
        public void IdenticalDetailFilterValues_CombineWithOrSemantics()
        {
            var filters = new List<PagedDataFilter>
            {
                new() { Path = "Project", FilterValue = "Beta" },
                new() { Path = "EnvironmentName", FilterValue = "Beta" },
                new() { Path = "BuildNumber", FilterValue = "Beta" }
            };

            var sample = SampleRequests().Concat(new[]
            {
                new DeploymentRequestApiModel
                {
                    Id = 4,
                    Project = "Delta.Ops",
                    EnvironmentName = "SEFE-DV-Beta",
                    BuildNumber = "2026.12.4",
                    UserName = "dave"
                }
            });

            var ids = RequestsStatusPersistentSource
                .ApplyFilters(sample, filters)
                .Select(r => r.Id)
                .ToArray();

            CollectionAssert.AreEqual(new[] { 2, 4 }, ids);
        }

        [TestMethod]
        public void NullOrEmptyFiltersAndValues_LeaveQueryUnfiltered()
        {
            var fromNull = RequestsStatusPersistentSource
                .ApplyFilters(SampleRequests(), null)
                .Select(r => r.Id)
                .ToArray();
            CollectionAssert.AreEqual(new[] { 1, 2, 3 }, fromNull);

            var fromBlanks = RequestsStatusPersistentSource
                .ApplyFilters(SampleRequests(), new List<PagedDataFilter>
                {
                    null!,
                    new() { Path = "Project", FilterValue = "" },
                    new() { Path = "EnvironmentNameExact", FilterValue = "" },
                    new() { Path = "UserName", FilterValue = "" }
                })
                .Select(r => r.Id)
                .ToArray();
            CollectionAssert.AreEqual(new[] { 1, 2, 3 }, fromBlanks);
        }

        [TestMethod]
        public void GeneralFieldFilter_AppliesContains()
        {
            var filters = new List<PagedDataFilter>
            {
                new() { Path = "UserName", FilterValue = "arl" }
            };

            var ids = RequestsStatusPersistentSource
                .ApplyFilters(SampleRequests(), filters)
                .Select(r => r.Id)
                .ToArray();

            CollectionAssert.AreEqual(new[] { 3 }, ids);
        }
    }
}
