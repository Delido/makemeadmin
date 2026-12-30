using RunAsAdmin.Service.Packages;
using RunAsAdmin.Shared;
using Xunit;

namespace RunAsAdmin.Tests;

public sealed class PackageTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("raa").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private readonly List<string> _ran = new();
    private readonly List<string> _asked = new();
    private readonly List<string> _steps = new();
    private string _machine = A, _user = "";
    private (bool, string, string) _answer = (true, "Server", "");
    private int _end;
    private string _version = "2.1";
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddYears(50);

    private PackageManager Manager() => new(Fake, (text, _, _) => { _asked.Add(text); return Task.FromResult(_answer); },
        new AuditLog(_dir), _dir, () => _now);

    private (int, string)? Fake(IEnumerable<string> args, TimeSpan limit)
    {
        var a = args.ToList();
        Assert.Contains("--disable-interactivity", a);
        Assert.Equal("winget", a[a.IndexOf("--source") + 1]);
        switch (a[0])
        {
            case "show":
                return (0, $"\r   - \rGefunden VLC media player [{a[2]}]\r\n Sha: {(a.Contains("machine") ? _machine : _user)}\r\n");
            case "export":
                File.WriteAllText(a[2], $$"""{"Sources":[{"Packages":[{"PackageIdentifier":"Git.Git","Version":"{{_version}}"},{"PackageIdentifier":"7zip.7zip","Version":"1"}]}]}""");
                return (0, "");
            default:
                _ran.Add(string.Join(' ', a));
                if (_end == 0) _version = "2.2";
                return (_end, "");
        }
    }
    private Task<ElevationResponse> Install(PackageManager m, string id = "VideoLAN.VLC") =>
        m.InstallAsync(id, "kind", s => { _steps.Add(s); return Task.CompletedTask; }, default);

    [Fact]
    public async Task ParentsDecideAboutNewPrograms()
    {
        var r = await Install(Manager());
        Assert.Equal((RequestState.Approved, "Done"), (r.State, r.Decision));
        Assert.Equal(["Programm installieren: VLC media player (VideoLAN.VLC)"], _asked);
        Assert.Equal(["Asking", "Installing"], _steps);
        Assert.StartsWith("install --id VideoLAN.VLC --scope machine --exact --silent", Assert.Single(_ran));
    }

    [Fact]
    public async Task NoMeansNoForAWhile()
    {
        var m = Manager();
        _answer = (false, "Server", "Nein");
        Assert.Equal(RequestState.Denied, (await Install(m)).State);
        Assert.Equal("RateLimited", (await Install(m)).Decision);
        Assert.Single(_asked);
        _now += TimeSpan.FromMinutes(11);
        await Install(m);
        Assert.Equal(2, _asked.Count);
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task WhoeverDidNotAnswerCanBeAskedAgain()
    {
        var m = Manager();
        _answer = (false, "Policy", "Keine Antwort");
        await Install(m);
        await Install(m);
        Assert.Equal(2, _asked.Count);
    }

    [Theory]
    [InlineData(A, B, "UserScope")]   // eigener Installer für ein Konto
    [InlineData("", B, "UserScope")]
    [InlineData(A, A, "Done")]        // derselbe: könnte Adminrechte wollen, also fragen
    [InlineData("", "", "Unknown")]
    public async Task OnlyWhatNeedsRightsIsAskedFor(string machine, string user, string decision)
    {
        (_machine, _user) = (machine, user);
        Assert.Equal(decision, (await Install(Manager())).Decision);
        Assert.Equal(decision == "Done" ? 1 : 0, _asked.Count);
    }

    [Theory]
    [InlineData("--all")]
    [InlineData("a b")]
    [InlineData("a\" --manifest x")]
    [InlineData("Git.Git\n")]
    [InlineData("")]
    public async Task NothingOddReachesWinget(string id)
    {
        var m = Manager();
        Assert.Equal("Policy", (await Install(m, id)).Decision);
        Assert.Equal("Policy", m.Update(id, "kind").Decision);
        Assert.Empty(_ran);
    }

    [Fact]
    public void UpdatesNeedNobody()
    {
        var m = Manager();
        var r = m.UpdateAll("kind", auto: false);
        Assert.Equal("Aktualisiert: Git.Git 2.1 → 2.2", r.Message);
        Assert.Equal("Alle Programme sind aktuell.", m.UpdateAll("kind", auto: false).Message);
        Assert.Equal("Done", m.Update("Git.Git", "kind").Decision);
        Assert.Empty(_asked);
        Assert.All(_ran, x => Assert.StartsWith("upgrade ", x));
        _end = WingetText.NoPackage;
        Assert.Equal("NotInstalled", m.Update("Discord.Discord", "kind").Decision);
        _end = WingetText.Restart[0];
        Assert.Equal("Restart", m.Update("Git.Git", "kind").Decision);
        _end = 5;
        Assert.Equal(RequestState.Error, m.UpdateAll("kind", auto: false).State);
    }

    [Fact]
    public void OnceADayByItself()
    {
        var m = Manager();
        // Neu eingerichtet: das Tray darf sofort, der Dienst wartet noch.
        Assert.True(m.IsDue(PackageManager.Daily));
        Assert.False(m.IsDue(PackageManager.AtLatest));
        m.UpdateAll("kind", auto: true);
        Assert.Equal("NotDue", m.UpdateAll("kind", auto: true).Decision);
        Assert.Single(_ran);
        _now += TimeSpan.FromHours(21);
        Assert.NotEqual("NotDue", Manager().UpdateAll("kind", auto: true).Decision);
        _now += TimeSpan.FromDays(3);
        Assert.True(m.IsDue(PackageManager.AtLatest));
    }

    [Fact]
    public async Task WithoutWingetNobodyIsAsked()
    {
        var m = new PackageManager((_, _) => null, (_, _, _) => throw new InvalidOperationException(), new AuditLog(_dir), _dir);
        Assert.Equal("Unavailable", (await Install(m)).Decision);
        Assert.Equal("Unavailable", m.UpdateAll("kind", auto: false).Decision);
        Assert.Equal("Unavailable", m.Update("Git.Git", "kind").Decision);
    }

    /// <summary>Die Zeilen, die Smooth schickt und erwartet (crates/core/src/parents.rs).</summary>
    [Fact]
    public async Task SmoothIsUnderstood()
    {
        var cfg = new AppConfig { PipeName = "raa-test-" + Guid.NewGuid().ToString("N") };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _ = new Service.PipeServer(cfg, new AuditLog(_dir), null!, Manager()).RunAsync(stop.Token);

        async Task<string[]> Say(string line)
        {
            await using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", cfg.PipeName,
                System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous,
                System.Security.Principal.TokenImpersonationLevel.Impersonation);
            await pipe.ConnectAsync(5000, stop.Token);
            await pipe.WriteAsync(System.Text.Encoding.UTF8.GetBytes(line + "\n"), stop.Token);
            using var r = new StreamReader(pipe);
            return (await r.ReadToEndAsync(stop.Token)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        var lines = await Say("""{"PackageId":"VideoLAN.VLC","Verb":"InstallPackage"}""");
        Assert.Equal(3, lines.Length);
        Assert.Contains("\"Decision\":\"Asking\"", lines[0]);
        Assert.Contains("\"Decision\":\"Installing\"", lines[1]);
        Assert.Contains("\"State\":\"Approved\"", lines[2]);
        Assert.Contains("\"Decision\":\"Done\"", lines[2]);

        _end = WingetText.NoPackage;
        Assert.Contains("\"Decision\":\"NotInstalled\"", Assert.Single(await Say("""{"PackageId":"Git.Git","Verb":"UpdatePackages"}""")));
        // So antwortet eine ältere Version auf Smooth: gar nicht.
        Assert.Empty(await Say("""{"Verb":"GibtEsNicht"}"""));
        stop.Cancel();
    }
}
