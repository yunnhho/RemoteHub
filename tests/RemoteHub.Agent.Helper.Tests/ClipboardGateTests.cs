using Xunit;

namespace RemoteHub.Agent.Helper.Tests
{
    public class ClipboardGateTests
    {
        [Fact]
        public void DoesNotEchoAppliedTextOrResendSameText()
        {
            var gate = new ClipboardGate();
            gate.MarkApplied("from console");
            Assert.False(gate.ShouldSend("from console"));
            Assert.True(gate.ShouldSend("local"));
            Assert.False(gate.ShouldSend("local"));
            Assert.False(gate.ShouldSend(""));
            Assert.False(gate.ShouldSend(null));
            Assert.True(gate.ShouldSend("other"));
            Assert.True(gate.ShouldSend("local"));
        }
    }
}
