using Cimian.CLI.managedsoftwareupdate.Services;
using Xunit;

namespace Cimian.Tests.Managedsoftwareupdate;

public class SessionSignOutTests
{
    private sealed class FakeSessions : IUserSessions
    {
        public List<UserSession> Sessions { get; } = new();
        public List<int> Warned { get; } = new();
        public List<int> SignedOut { get; } = new();
        public bool ListFails { get; set; }
        public bool SignOutFails { get; set; }

        public IReadOnlyList<UserSession> List() =>
            ListFails ? throw new InvalidOperationException("no access") : Sessions.ToList();

        public void Warn(int sessionId, string title, string message, int seconds) => Warned.Add(sessionId);

        public void SignOut(int sessionId)
        {
            if (SignOutFails)
                throw new InvalidOperationException("access denied");
            SignedOut.Add(sessionId);
        }
    }

    [Fact]
    public void WarnsActiveUsersWaitsThenSignsThemOut()
    {
        var fake = new FakeSessions();
        fake.Sessions.Add(new UserSession(1, "alex", Active: true));
        fake.Sessions.Add(new UserSession(2, "sam", Active: false));
        var waited = TimeSpan.Zero;

        var result = SessionSignOut.Run(fake, delay =>
        {
            Assert.Equal(new[] { 1 }, fake.Warned);
            Assert.Empty(fake.SignedOut);
            waited = delay;
        });

        Assert.Equal(SessionSignOut.Grace, waited);
        Assert.Equal(new[] { 1 }, fake.SignedOut);
        Assert.Equal("sam", Assert.Single(result.LeftSignedIn).User);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void WithNobodyActiveItNeitherWaitsNorSignsOut()
    {
        var fake = new FakeSessions();

        var result = SessionSignOut.Run(fake, _ => Assert.Fail("should not wait"));

        Assert.Empty(result.SignedOut);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void LeavesASessionThatChangedHandsDuringTheWait()
    {
        var fake = new FakeSessions();
        fake.Sessions.Add(new UserSession(1, "alex", Active: true));

        var result = SessionSignOut.Run(fake, _ => fake.Sessions[0] = new UserSession(1, "sam", Active: true));

        Assert.Empty(fake.SignedOut);
        Assert.Empty(result.SignedOut);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SaysWhenItCouldNot(bool listFails, bool signOutFails)
    {
        var fake = new FakeSessions { ListFails = listFails, SignOutFails = signOutFails };
        fake.Sessions.Add(new UserSession(1, "alex", Active: true));

        var result = SessionSignOut.Run(fake, _ => { });

        Assert.Empty(result.SignedOut);
        Assert.Contains("Could not", Assert.Single(result.Errors));
    }

    [Fact]
    public void ListsRealSessionsWithoutChangingThem()
    {
        var sessions = new WtsUserSessions().List();

        Assert.All(sessions, s => Assert.NotEmpty(s.User));
    }
}
