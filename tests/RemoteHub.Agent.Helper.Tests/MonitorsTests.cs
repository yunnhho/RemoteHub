using System.Linq;
using RemoteHub.Protocol;
using Xunit;

namespace RemoteHub.Agent.Helper.Tests
{
    public class MonitorsTests
    {
        private static MonitorInfo M(string name, int x, int y, bool primary = false)
        {
            return new MonitorInfo { Name = name, X = x, Y = y, Width = 100, Height = 100, Primary = primary };
        }

        [Fact]
        public void OrdersPrimaryFirstThenByXThenYAndAssignsIndices()
        {
            var ordered = Monitors.Order(new[] { M("C", 1920, 0), M("B", -1920, 500), M("P", 0, 0, true), M("A", -1920, -500) });
            Assert.Equal(new[] { "P", "A", "B", "C" }, ordered.Select(m => m.Name));
            Assert.Equal(new[] { 0, 1, 2, 3 }, ordered.Select(m => m.Index));
        }

        [Fact]
        public void MirroredMonitorsTieBreakByNameOrdinal()
        {
            var ordered = Monitors.Order(new[] { M("b", 0, 0), M("B", 0, 0), M("a", 0, 0) });
            Assert.Equal(new[] { "B", "a", "b" }, ordered.Select(m => m.Name));
        }

        [Fact]
        public void EnumeratesAtLeastThePrimaryScreen()
        {
            var list = Monitors.Enumerate();
            Assert.NotEmpty(list);
            Assert.True(list[0].Primary);
        }
    }
}
