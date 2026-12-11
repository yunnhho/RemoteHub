using Xunit;

namespace RemoteHub.Agent.Service.Tests
{
    public class HardwareIdTests
    {
        [Fact]
        public void Compute_IsStable64Hex_CaseInsensitive_AndDiffersPerMachine()
        {
            var a = HardwareId.Compute("4C4C4544-0042-3510-8048-B4C04F4A3732", "ABC123");
            Assert.Equal(64, a.Length);
            Assert.Equal(a, HardwareId.Compute(" 4c4c4544-0042-3510-8048-b4c04f4a3732 ", "abc123"));
            Assert.NotEqual(a, HardwareId.Compute("4C4C4544-0042-3510-8048-B4C04F4A3732", "XYZ999"));
        }

        [Theory]
        [InlineData("00000000-0000-0000-0000-000000000000", "To be filled by O.E.M.")]
        [InlineData("FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF", "Default string")]
        [InlineData(null, "")]
        public void Compute_PlaceholdersOnly_IsNull(string uuid, string serial)
        {
            Assert.Null(HardwareId.Compute(uuid, serial));
        }

        [Fact]
        public void Compute_PlaceholderSerial_UsesUuidAlone()
        {
            Assert.Equal(HardwareId.Compute("1234-ABCD", ""), HardwareId.Compute("1234-ABCD", "System Serial Number"));
        }

        [Fact]
        public void Compute_SerialContainingShortPlaceholderWord_IsKept()
        {
            Assert.NotEqual(HardwareId.Compute("1234-ABCD", ""), HardwareId.Compute("1234-ABCD", "NONE42X"));
            Assert.Equal(HardwareId.Compute("1234-ABCD", ""), HardwareId.Compute("1234-ABCD", "None"));
        }

        [Fact]
        public void Value_ReadsThisMachine_WithoutThrowing()
        {
            var v = HardwareId.Value; // WMI on the build machine; null is allowed (VMs without SMBIOS data)
            Assert.True(v == null || v.Length == 64);
        }
    }
}
