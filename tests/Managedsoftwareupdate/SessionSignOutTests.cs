using Cimian.CLI.managedsoftwareupdate.Services;
using Xunit;

namespace Cimian.Tests.Managedsoftwareupdate;

public class SessionSignOutTests
{
    private sealed class FakeSessions : IUserSessions
    {
        public FakeSessions(params UserSession[] sessions) => Sessions.AddRange(sessions);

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

    private static UserSession Session(
        int id, string user, bool? locked = false, int? idleMinutes = 30,
        SessionConnection connection = SessionConnection.Connected) =>
        new(id, user, connection, locked, idleMinutes is { } m ? TimeSpan.FromMinutes(m) : null);

    private static UserSession Working(int id, string user) => Session(id, user, idleMinutes: 0);

    private static UserSession Disconnected(int id, string user) =>
        Session(id, user, locked: null, idleMinutes: null, connection: SessionConnection.Disconnected);

    [Fact]
    public void AnActiveConsoleUserIsNeitherWarnedNorSignedOut()
    {
        var fake = new FakeSessions(Working(1, "alex"));

        var result = SessionSignOut.Run(fake, _ => Assert.Fail("should not wait"));

        Assert.Empty(fake.Warned);
        Assert.Empty(fake.SignedOut);
        Assert.Equal("alex", Assert.Single(result.LeftSignedIn).User);
        Assert.Contains("alex is working", SessionSignOut.WhyInUse(fake));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALockedOrUnusedSessionIsWarnedThenSignedOut(bool locked)
    {
        var fake = new FakeSessions(Session(1, "alex", locked, idleMinutes: locked ? null : 30));
        var waited = TimeSpan.Zero;

        var result = SessionSignOut.Run(fake, delay =>
        {
            Assert.Equal(new[] { 1 }, fake.Warned);
            Assert.Empty(fake.SignedOut);
            waited = delay;
        });

        Assert.Equal(SessionSignOut.Grace, waited);
        Assert.Equal(new[] { 1 }, fake.SignedOut);
        Assert.Empty(result.Errors);
        Assert.Null(SessionSignOut.WhyInUse(fake));
    }

    [Fact]
    public void ADisconnectedSessionIsNotActiveAndIsLeftSignedIn()
    {
        var fake = new FakeSessions(Disconnected(2, "sam"));

        var result = SessionSignOut.Run(fake, _ => Assert.Fail("should not wait"));

        Assert.Empty(fake.SignedOut);
        Assert.Equal("sam", Assert.Single(result.LeftSignedIn).User);
        Assert.Null(SessionSignOut.WhyInUse(fake));
    }

    [Fact]
    public void ARemoteDesktopUserIsJudgedLikeAConsoleUser()
    {
        // A remote desktop session has a high id and is otherwise no different.
        var working = new FakeSessions(Working(7, "rdp"));
        var away = new FakeSessions(Session(7, "rdp"));

        SessionSignOut.Run(working, _ => { });
        SessionSignOut.Run(away, _ => { });

        Assert.Empty(working.SignedOut);
        Assert.Equal(new[] { 7 }, away.SignedOut);
    }

    [Fact]
    public void WithTwoUsersOnlyTheOneWhoIsAwayIsSignedOut()
    {
        var fake = new FakeSessions(Working(1, "alex"), Session(3, "sam", locked: true));

        var result = SessionSignOut.Run(fake, _ => { });

        Assert.Equal(new[] { 3 }, fake.Warned);
        Assert.Equal(new[] { 3 }, fake.SignedOut);
        Assert.Equal("alex", Assert.Single(result.LeftSignedIn).User);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(null, false)]
    [InlineData(false, true)]
    public void WhenItCannotTellItDoesNotSignOutAndSaysSo(bool? locked, bool connectionUnknown)
    {
        // No idle time for a connected session, or a connection state Cimian does not know.
        var connection = connectionUnknown ? SessionConnection.Unknown : SessionConnection.Connected;
        int? idle = connectionUnknown ? 30 : null;
        var fake = new FakeSessions(Session(1, "alex", locked, idle, connection));

        var result = SessionSignOut.Run(fake, _ => Assert.Fail("should not wait"));

        Assert.Empty(fake.SignedOut);
        Assert.Equal(SessionActivity.Unknown, Assert.Single(result.LeftSignedIn).Activity);
        Assert.Contains("cannot tell", SessionSignOut.WhyInUse(fake));
    }

    [Fact]
    public void SomeoneWhoComesBackDuringTheWarningIsNotSignedOut()
    {
        var fake = new FakeSessions(Session(1, "alex", locked: true));

        var result = SessionSignOut.Run(fake, _ => fake.Sessions[0] = Working(1, "alex"));

        Assert.Empty(fake.SignedOut);
        Assert.Equal("alex", Assert.Single(result.LeftSignedIn).User);
    }

    [Fact]
    public void WithNobodySignedInItNeitherWaitsNorSignsOut()
    {
        var fake = new FakeSessions();

        var result = SessionSignOut.Run(fake, _ => Assert.Fail("should not wait"));

        Assert.Empty(result.SignedOut);
        Assert.Empty(result.Errors);
        Assert.Null(SessionSignOut.WhyInUse(fake));
    }

    [Fact]
    public void LeavesASessionThatChangedHandsDuringTheWait()
    {
        var fake = new FakeSessions(Session(1, "alex"));

        var result = SessionSignOut.Run(fake, _ => fake.Sessions[0] = Session(1, "sam"));

        Assert.Empty(fake.SignedOut);
        Assert.Empty(result.SignedOut);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SaysWhenItCouldNot(bool listFails, bool signOutFails)
    {
        var fake = new FakeSessions(Session(1, "alex")) { ListFails = listFails, SignOutFails = signOutFails };

        var result = SessionSignOut.Run(fake, _ => { });

        Assert.Empty(result.SignedOut);
        Assert.Contains("Could not", Assert.Single(result.Errors));
    }

    [Fact]
    public void AListThatFailsCountsAsInUse()
    {
        var fake = new FakeSessions { ListFails = true };

        Assert.Contains("could not list", SessionSignOut.WhyInUse(fake));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(301)]
    public void TheIdleAnswerSurvivesTheExitCode(int seconds)
    {
        var idle = TimeSpan.FromSeconds(seconds);

        Assert.Equal(idle, SessionIdle.Decode(SessionIdle.Encode(idle)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-532462766)]
    public void AnyOtherExitCodeIsNotAnAnswer(int exitCode)
    {
        Assert.Null(SessionIdle.Decode(exitCode));
    }

    [Fact]
    public void ListsRealSessionsWithoutChangingThem()
    {
        var sessions = new WtsUserSessions().List();

        Assert.All(sessions, s => Assert.NotEmpty(s.User));
    }
}
