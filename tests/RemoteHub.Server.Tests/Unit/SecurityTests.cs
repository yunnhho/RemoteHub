using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Tests.Unit;

public class TotpTests
{
    private static readonly byte[] RfcSecret = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59L, "94287082")]
    [InlineData(1111111109L, "07081804")]
    [InlineData(1111111111L, "14050471")]
    [InlineData(1234567890L, "89005924")]
    [InlineData(2000000000L, "69279037")]
    [InlineData(20000000000L, "65353130")]
    public void Code_MatchesRfc6238Sha1Vectors(long unixSeconds, string expected)
    {
        var step = Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(unixSeconds));
        Totp.Code(RfcSecret, step, digits: 8).Should().Be(expected);
    }

    [Fact]
    public void Verify_AcceptsAdjacentStep_AndRejectsReplayAndFarSteps()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var step = Totp.StepAt(now);
        Totp.Verify(RfcSecret, Totp.Code(RfcSecret, step - 1), now, 0).Should().Be(step - 1);
        Totp.Verify(RfcSecret, Totp.Code(RfcSecret, step + 1), now, 0).Should().Be(step + 1);
        Totp.Verify(RfcSecret, Totp.Code(RfcSecret, step - 2), now, 0).Should().BeNull();
        Totp.Verify(RfcSecret, Totp.Code(RfcSecret, step), now, lastUsedStep: step).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("abcdef")]
    public void Verify_RejectsMalformedCodes(string? code) =>
        Totp.Verify(RfcSecret, code, DateTimeOffset.UtcNow, 0).Should().BeNull();

    [Fact]
    public void Base32_EncodesRfc4648Vector() => Totp.Base32(Encoding.ASCII.GetBytes("foobar")).Should().Be("MZXW6YTBOI");

    [Fact]
    public void SetupUri_ContainsSecretAndIssuer() =>
        Totp.SetupUri("RemoteHub", "kim", Encoding.ASCII.GetBytes("foobar"))
            .Should().StartWith("otpauth://totp/RemoteHub:kim?secret=MZXW6YTBOI&issuer=RemoteHub");
}

public class PasswordTests
{
    [Fact]
    public void Hash_UsesDocumentedFormat_AndVerifies()
    {
        var hash = Passwords.Hash("correct horse battery");
        hash.Should().StartWith("pbkdf2-sha256$210000$");
        hash.Split('$').Should().HaveCount(4);
        Passwords.Verify("correct horse battery", hash).Should().BeTrue();
        Passwords.Verify("wrong", hash).Should().BeFalse();
    }

    [Fact]
    public void Hash_IsSalted() => Passwords.Hash("same-password", 1000).Should().NotBe(Passwords.Hash("same-password", 1000));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bcrypt$1$a$b")]
    [InlineData("pbkdf2-sha256$x$a$b")]
    [InlineData("pbkdf2-sha256$1000$!!notbase64$b")]
    public void Verify_RejectsMalformed(string? stored) => Passwords.Verify("pw", stored).Should().BeFalse();

    [Theory]
    [InlineData(null, "weak_password")]
    [InlineData("short", "weak_password")]
    [InlineData("long-enough-pw", null)]
    public void Validate_EnforcesMinimumLength(string? pw, string? expected) => Passwords.Validate(pw).Should().Be(expected);
}

public class TokenTests
{
    [Fact]
    public void New_Is32BytesBase64Url()
    {
        var t = Tokens.New();
        t.Should().HaveLength(43).And.NotContainAny("+", "/", "=");
    }

    [Theory]
    [InlineData("Bearer abc", "Bearer", "abc")]
    [InlineData("bearer abc", "Bearer", "abc")]
    [InlineData("Device abc", "Bearer", null)]
    [InlineData(null, "Bearer", null)]
    [InlineData("Bearer ", "Bearer", null)]
    public void FromHeader_ParsesScheme(string? header, string scheme, string? expected) =>
        Tokens.FromHeader(header, scheme).Should().Be(expected);

    [Fact]
    public void OneTimeTokens_AreSingleUse_AndExpire()
    {
        var clock = new FakeTimeProvider();
        var store = new OneTimeTokens<string>(clock, TimeSpan.FromSeconds(60));
        var a = store.Issue("A");
        store.Peek(a).Should().Be("A");
        store.Take(a).Should().Be("A");
        store.Take(a).Should().BeNull();

        var b = store.Issue("B");
        clock.Advance(TimeSpan.FromSeconds(61));
        store.Take(b).Should().BeNull();

        var c = store.Issue("C");
        store.RemoveWhere(v => v == "C");
        store.Peek(c).Should().BeNull();
        store.Take(null).Should().BeNull();
    }
}

public class AdminTokenStoreTests
{
    [Fact]
    public void UnusedTimeout_SlidesOnUse()
    {
        var clock = new FakeTimeProvider();
        var store = new AdminTokenStore(clock);
        var t = store.Issue(7);
        clock.Advance(TimeSpan.FromMinutes(9));
        store.Validate(t).Should().Be(7);
        clock.Advance(TimeSpan.FromMinutes(9));
        store.Validate(t).Should().Be(7);
        clock.Advance(TimeSpan.FromMinutes(10));
        store.Validate(t).Should().BeNull();
    }

    [Fact]
    public void ValidateWithoutTouch_DoesNotSlide()
    {
        var clock = new FakeTimeProvider();
        var store = new AdminTokenStore(clock);
        var t = store.Issue(1);
        clock.Advance(TimeSpan.FromMinutes(6));
        store.Validate(t, touch: false).Should().Be(1);
        clock.Advance(TimeSpan.FromMinutes(5));
        store.Validate(t).Should().BeNull();
    }

    [Fact]
    public void TokenInUse_NeverExpires()
    {
        // Logged in until logout or the console stops using the token (no absolute lifetime).
        var clock = new FakeTimeProvider();
        var store = new AdminTokenStore(clock);
        var t = store.Issue(1);
        for (var i = 0; i < 24 * 7; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(9));
            store.Validate(t).Should().Be(1);
        }
    }

    [Fact]
    public void RevokeUser_RemovesAllTokensOfThatUser()
    {
        var store = new AdminTokenStore(new FakeTimeProvider());
        var a = store.Issue(1);
        var b = store.Issue(1);
        var c = store.Issue(2);
        store.RevokeUser(1);
        store.Validate(a).Should().BeNull();
        store.Validate(b).Should().BeNull();
        store.Validate(c).Should().Be(2);
        store.Revoke(c);
        store.Validate(c).Should().BeNull();
        store.Validate(null).Should().BeNull();
    }

    [Fact]
    public void Sweep_DropsExpired()
    {
        var clock = new FakeTimeProvider();
        var store = new AdminTokenStore(clock);
        var t = store.Issue(1);
        clock.Advance(TimeSpan.FromHours(1));
        store.Sweep();
        store.Validate(t).Should().BeNull();
    }
}

public class RbacTests
{
    private const int Site = 10, Customer = 1;

    [Fact]
    public void Admin_AlwaysControl() => Rbac.Resolve(true, [], Site, Customer).Should().Be(AccessLevel.Control);

    [Fact]
    public void NoMatchingGrant_IsNone() =>
        Rbac.Resolve(false, [new Grant("site", 99, "control"), new Grant("customer", 2, "control")], Site, Customer)
            .Should().Be(AccessLevel.None);

    [Fact]
    public void HighestMatchingGrantWins() =>
        Rbac.Resolve(false, [new Grant("customer", Customer, "view"), new Grant("site", Site, "control")], Site, Customer)
            .Should().Be(AccessLevel.Control);

    [Fact]
    public void CustomerGrant_CoversItsSites() =>
        Rbac.Resolve(false, [new Grant("customer", Customer, "view")], Site, Customer).Should().Be(AccessLevel.View);

    [Fact]
    public void SiteIdIsNotConfusedWithCustomerId() =>
        Rbac.Resolve(false, [new Grant("site", Customer, "control")], Site, Customer).Should().Be(AccessLevel.None);

    [Theory]
    [InlineData("site", 1, "view", true)]
    [InlineData("customer", 1, "control", true)]
    [InlineData("line", 1, "view", false)]
    [InlineData("site", 0, "view", false)]
    [InlineData("site", 1, "admin", false)]
    public void IsValidGrant(string scope, int id, string level, bool ok) =>
        Rbac.IsValidGrant(new Grant(scope, id, level)).Should().Be(ok);
}
