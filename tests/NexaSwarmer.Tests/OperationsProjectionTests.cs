using System;
using System.Linq;
using NexaSwarmer.Desktop;
using Xunit;
namespace NexaSwarmer.Tests
{
    public class OperationsProjectionTests
    {
        static WorkflowNodeDraft Node(string id) => new WorkflowNodeDraft { Id=id, ProjectId="p", Goal="goal" };
        [Fact]
        public void CyclesAndUnknownDependencyReject()
        {
            var a=Node("a"); var b=Node("b");
            a.Dependencies.Add(new WorkflowDependencyDraft { NodeId="b", Kind="orderOnly" });
            b.Dependencies.Add(new WorkflowDependencyDraft { NodeId="a", Kind="orderOnly" });
            Assert.Contains("cycle", OperationsProjection.Validate(new [] {a,b}), StringComparison.OrdinalIgnoreCase);
            b.Dependencies.Clear(); Assert.Null(OperationsProjection.Validate(new [] {a,b}));
            b.Dependencies.Add(new WorkflowDependencyDraft { NodeId="missing", Kind="orderOnly" });
            Assert.NotNull(OperationsProjection.Validate(new [] {a,b}));
        }
        [Fact]
        public void DuplicateOrEmptyNodeReject()
        {
            Assert.NotNull(OperationsProjection.Validate(new [] {Node("a"),Node("a")}));
            Assert.NotNull(OperationsProjection.Validate(Array.Empty<WorkflowNodeDraft>()));
        }
        [Fact]
        public void SchedulePreviewRespectsFiniteCountAndUtc()
        {
            var start = new DateTimeOffset(2027,1,2,10,0,0,TimeSpan.FromHours(9));
            var rows = OperationsProjection.Preview(start, 30, 2).ToArray();
            Assert.Equal(2, rows.Length); Assert.Equal(TimeSpan.Zero,rows[0].Offset);
            Assert.Equal(start.ToUniversalTime().AddMinutes(30),rows[1]);
        }
        [Fact]
        public void OutcomeRatesNeverUseUnresolvedOrZeroDenominator()
        {
            Assert.Equal("Not measured",OperationsProjection.Rate(0,0));
            Assert.Equal("75.0% (3/4)",OperationsProjection.Rate(3,1));
        }
    }
}