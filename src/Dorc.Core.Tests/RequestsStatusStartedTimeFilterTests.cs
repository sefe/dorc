using Dorc.ApiModel;
using Dorc.PersistentData.Sources;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class RequestsStatusStartedTimeFilterTests
    {
        private static readonly DateTimeOffset T1 = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        private static readonly DateTimeOffset T2 = new(2026, 12, 8, 11, 0, 0, TimeSpan.Zero);
        private static readonly DateTimeOffset T3 = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        private static IQueryable<DeploymentRequestApiModel> SampleRequests() =>
            new[]
            {
                new DeploymentRequestApiModel { Id = 1, StartedTime = T1 },
                new DeploymentRequestApiModel { Id = 2, StartedTime = T2 },
                new DeploymentRequestApiModel { Id = 3, StartedTime = T3 },
                new DeploymentRequestApiModel { Id = 4, StartedTime = null }
            }.AsQueryable();

        [TestMethod]
        public void StartedTimeFrom_FiltersInclusivelyAndExcludesNull()
        {
            var results = RequestsStatusPersistentSource
                .ApplyStartedTimeFilter(SampleRequests(), "StartedTimeFrom", T2.ToString("O"))
                .Select(r => r.Id)
                .ToArray();

            CollectionAssert.AreEqual(new[] { 2, 3 }, results);
        }

        [TestMethod]
        public void StartedTimeBefore_FiltersExclusivelyAndExcludesNull()
        {
            var results = RequestsStatusPersistentSource
                .ApplyStartedTimeFilter(SampleRequests(), "StartedTimeBefore", T2.ToString("O"))
                .Select(r => r.Id)
                .ToArray();

            CollectionAssert.AreEqual(new[] { 1 }, results);
        }

        [TestMethod]
        public void CombinedStartedTimeRange_FiltersHalfOpenInterval()
        {
            var query = RequestsStatusPersistentSource
                .ApplyStartedTimeFilter(SampleRequests(), "StartedTimeFrom", T1.ToString("O"));
            query = RequestsStatusPersistentSource
                .ApplyStartedTimeFilter(query, "StartedTimeBefore", T3.ToString("O"));

            var results = query.Select(r => r.Id).ToArray();
            CollectionAssert.AreEqual(new[] { 1, 2 }, results);
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("   ")]
        public void BlankFilterValue_LeavesQueryUnfiltered(string? blank)
        {
            var results = RequestsStatusPersistentSource
                .ApplyStartedTimeFilter(SampleRequests(), "StartedTimeFrom", blank)
                .Select(r => r.Id)
                .ToArray();

            CollectionAssert.AreEqual(new[] { 1, 2, 3, 4 }, results);
        }

        [TestMethod]
        [DataRow("StartedTimeFrom")]
        [DataRow("StartedTimeBefore")]
        public void InvalidDateValue_ReturnsEmptyResultSetRatherThanUnfiltered(string filterPath)
        {
            var results = RequestsStatusPersistentSource
                .ApplyStartedTimeFilter(SampleRequests(), filterPath, "not-a-valid-date")
                .ToArray();

            Assert.IsEmpty(results);
        }
    }
}
