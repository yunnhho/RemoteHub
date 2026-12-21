using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Tests.Unit;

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
        store.Take(a).Should().Be("A");
        store.Take(a).Should().BeNull();

        var b = store.Issue("B");
        clock.Advance(TimeSpan.FromSeconds(61));
        store.Take(b).Should().BeNull();

        var c = store.Issue("C");
        store.RemoveWhere(v => v == "C");
        store.Take(c).Should().BeNull();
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
    private const int Customer = 1;

    [Fact]
    public void Admin_AlwaysControl() => Rbac.Resolve(true, [], Customer).Should().Be(AccessLevel.Control);

    [Fact]
    public void NoMatchingGrant_MayStillView() =>
        Rbac.Resolve(false, [new Grant("customer", 2, "control"), new Grant("customer", Rbac.NoGroup, "control")], Customer).Should().Be(AccessLevel.View);

    [Fact]
    public void ControlGrant_CoversItsGroupOnly()
    {
        Rbac.Resolve(false, [new Grant("customer", Customer, "control")], Customer).Should().Be(AccessLevel.Control);
        Rbac.Resolve(false, [new Grant("customer", Customer, "control")], Rbac.NoGroup).Should().Be(AccessLevel.View);
        Rbac.Resolve(false, [new Grant("customer", Rbac.NoGroup, "control")], Rbac.NoGroup).Should().Be(AccessLevel.Control);
    }

    [Fact]
    public void OldGrants_GiveNoControl() =>
        Rbac.Resolve(false, [new Grant("site", Customer, "control"), new Grant("customer", Customer, "view")], Customer).Should().Be(AccessLevel.View);

    [Theory]
    [InlineData("customer", 1, "view", false)]
    [InlineData("customer", 1, "control", true)]
    [InlineData("site", 1, "control", false)]
    [InlineData("customer", 0, "control", true)]
    [InlineData("customer", -1, "control", false)]
    [InlineData("customer", 1, "admin", false)]
    public void IsValidGrant(string scope, int id, string level, bool ok) =>
        Rbac.IsValidGrant(new Grant(scope, id, level)).Should().Be(ok);
}
