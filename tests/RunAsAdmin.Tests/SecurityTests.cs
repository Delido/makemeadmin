using System.Security.Principal;
using RunAsAdmin.Service.Elevation;
using RunAsAdmin.Shared;
using Xunit;

namespace RunAsAdmin.Tests;

public sealed class SecurityTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("raa").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void AChangedFileIsNoLongerSigned()
    {
        var signed = Path.Combine(_dir, "signed.exe");
        File.Copy(Environment.ProcessPath!, signed);   // dotnet.exe bzw. testhost.exe, von Microsoft signiert
        if (!FileVerifier.AuthenticodePublisher(signed).Ok)
            File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"), signed, true);
        Assert.True(FileVerifier.AuthenticodePublisher(signed).Ok);

        var bytes = File.ReadAllBytes(signed);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(signed, bytes);
        Assert.False(FileVerifier.AuthenticodePublisher(signed).Ok);
        Assert.False(FileVerifier.Verify(new AllowedApp { Path = signed, ExpectedPublisher = "Microsoft" }).Ok);
    }

    [Fact]
    public void OnlyTheServiceMayReadTheConfiguration()
    {
        var path = Path.Combine(_dir, "config.json");
        File.WriteAllText(path, "{}");
        Assert.False(ConfigAcl.IsPrivate(path));
        Assert.True(ConfigAcl.MakePrivate(path));
        Assert.True(ConfigAcl.IsPrivate(path));
        Assert.False(ConfigAcl.MakePrivate(path));
        using var me = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator))
            Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(path));
    }

    [Fact]
    public void GuessingThePinTakesTooLong()
    {
        var now = DateTimeOffset.UnixEpoch;
        var guard = new PinGuard(() => now);
        var hash = Secret.HashPin("4711");
        void Wrong(int n) { for (var i = 0; i < n; i++) Assert.False(guard.Check("0000", hash, out _)); }

        Wrong(4);
        Assert.False(guard.Check("", hash, out _));        // kein Rateversuch
        Assert.True(guard.Check("4711", hash, out _));     // zählt von vorn
        Wrong(5);
        Assert.False(guard.Check("4711", hash, out var why));
        Assert.Contains("5 Min", why);
        now += TimeSpan.FromMinutes(5);
        Wrong(5);
        now += TimeSpan.FromMinutes(6);
        Assert.False(guard.Check("4711", hash, out _));    // jetzt doppelt so lang
        now += TimeSpan.FromMinutes(4);
        Assert.True(guard.Check("4711", hash, out _));
    }

    private const string Game = @"C:\Games\Game.exe";

    [Fact]
    public void OnlyTheAppAndWhatItStartsMayBeElevated()
    {
        var g = new LaunchGuard();
        g.Expect(Game);
        Assert.Equal(Verdict.Dangerous, g.Judge(1, 9, "cmd.exe", @"C:\Windows\System32\cmd.exe", true, true));
        Assert.Equal(Verdict.Foreign, g.Judge(2, 9, "Game.exe", @"C:\Users\Kind\Game.exe", true, true));
        Assert.Equal(Verdict.Foreign, g.Judge(3, 9, "Game.exe", null, true, true));
        Assert.Equal(Verdict.Ignore, g.Judge(4, 9, "cmd.exe", @"C:\Windows\System32\cmd.exe", false, true));
        Assert.Equal(Verdict.Ignore, g.Judge(5, 9, "sc.exe", @"C:\Windows\System32\sc.exe", true, false)); // SYSTEM
        Assert.Equal(Verdict.AppRunning, g.Judge(6, 9, "Game.exe", Game.ToUpperInvariant(), true, true));
        Assert.Equal(Verdict.FromApp, g.Judge(7, 6, "cmd.exe", @"C:\Windows\System32\cmd.exe", true, true));
        Assert.Equal(Verdict.FromApp, g.Judge(8, 7, "sc.exe", @"C:\Windows\System32\sc.exe", true, true));
    }

    [Fact]
    public void AStarterMayAskForRightsForItsHelper()
    {
        var g = new LaunchGuard();
        g.Expect(Game);
        Assert.Equal(Verdict.Ignore, g.Judge(1, 9, "Game.exe", Game, false, true));
        Assert.Equal(Verdict.FromApp, g.Judge(2, 1, "AntiCheat.exe", @"C:\Games\AntiCheat.exe", true, true));
        Assert.Equal(Verdict.Foreign, g.Judge(3, 9, "Other.exe", @"C:\Games\Other.exe", true, true));
        g.Expect(@"C:\Games\Other.exe");
        Assert.Equal(Verdict.AppRunning, g.Judge(4, 9, "Other.exe", @"C:\Games\Other.exe", true, true));
    }

    [Fact]
    public void AdministratorsCanBeListed()
    {
        var members = Elevator.AdministratorMembers();
        Assert.NotNull(members);
        // Das eingebaute Konto ist immer dabei und endet auf 500.
        Assert.Contains(members, s => s.Value.EndsWith("-500"));
    }
}
