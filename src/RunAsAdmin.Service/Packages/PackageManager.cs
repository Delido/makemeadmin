using RunAsAdmin.Shared;

namespace RunAsAdmin.Service.Packages;

/// <summary>
/// Programme für das Kind, ohne dass es Administrator wird: Updates immer, neue Programme
/// nur mit Freigabe. Installiert wird ausschließlich aus der winget-Quelle, und was
/// installiert wird, bestimmt allein die Kennung.
/// </summary>
public sealed class PackageManager
{
    /// <summary>Ruft winget auf: Argumente, Zeitgrenze → Exitcode und Ausgabe.</summary>
    public delegate (int Code, string Output)? Runner(IEnumerable<string> args, TimeSpan limit);
    /// <summary>Fragt die Eltern: Anzeigetext → freigegeben? und die Begründung für das Kind.</summary>
    public delegate Task<(bool Ok, string Decision, string Message)> Asker(string text, string user, CancellationToken ct);

    /// <summary>So oft wird von selbst aktualisiert, wenn das Kind gerade nicht spielt.</summary>
    public static readonly TimeSpan Daily = TimeSpan.FromHours(20);
    /// <summary>Danach auch, wenn sich das Programm im Tray nicht meldet.</summary>
    public static readonly TimeSpan AtLatest = TimeSpan.FromDays(3);

    private static readonly TimeSpan Short = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan AskAgain = TimeSpan.FromMinutes(10);
    private static readonly string[] Quiet = ["--source", "winget", "--accept-source-agreements", "--disable-interactivity"];
    private static readonly string[] Install = ["--exact", "--silent", "--accept-package-agreements"];

    private readonly Runner _winget;
    private readonly Asker _ask;
    private readonly AuditLog _log;
    private readonly string _dir;
    private readonly Func<DateTimeOffset> _now;
    // Windows installiert ohnehin nur eins nach dem anderen.
    private readonly SemaphoreSlim _turn = new(1);
    private readonly SemaphoreSlim _asking = new(1);
    private readonly Dictionary<string, DateTimeOffset> _denied = new(StringComparer.OrdinalIgnoreCase);

    public PackageManager(Runner winget, Asker ask, AuditLog log, string dataDir, Func<DateTimeOffset>? now = null)
    {
        (_winget, _ask, _log, _dir, _now) = (winget, ask, log, dataDir, now ?? (() => DateTimeOffset.Now));
        // Beim allerersten Mal soll zuerst das Tray Gelegenheit haben, einen guten Moment zu wählen.
        if (LastRun() is null) SaveLastRun(_now() - AtLatest + TimeSpan.FromDays(1));
    }

    /// <summary>Darf ohne Zutun aktualisiert werden?</summary>
    public bool AutoUpdate { get; init; } = true;

    private string LastRunFile => Path.Combine(_dir, "programs.last");

    private DateTimeOffset? LastRun()
    {
        try { return DateTimeOffset.Parse(File.ReadAllText(LastRunFile)); } catch { return null; }
    }
    private void SaveLastRun(DateTimeOffset t)
    {
        try { File.WriteAllText(LastRunFile, t.ToString("o")); } catch { }
    }
    public bool IsDue(TimeSpan after) => LastRun() is not { } last || _now() - last >= after;

    /// <summary>Alle Programme aktualisieren, die für den ganzen PC installiert sind.</summary>
    public ElevationResponse UpdateAll(string user, bool auto)
    {
        if (!_turn.Wait(0))
            return Answer(RequestState.Denied, "Busy", "Es wird gerade schon etwas installiert.");
        try
        {
            if (auto && !AutoUpdate) return Answer(RequestState.Denied, "Policy", "Automatische Updates sind abgeschaltet.");
            if (auto && !IsDue(Daily)) return Answer(RequestState.Approved, "NotDue", "Heute schon aktualisiert.");

            var before = Export();
            if (before is null) return Unavailable();
            var end = _winget(["upgrade", "--all", "--scope", "machine", .. Install[1..], .. Quiet], Long);
            SaveLastRun(_now());
            var changed = WingetText.Changes(before, Export() ?? before);
            var text = string.Join(", ", changed);
            _log.Write("packages.updated", new { user, auto, count = changed.Count, Name = text, code = Code(end?.Code) });

            // „Nichts zu tun" ist kein Fehler, ein einzelnes gescheitertes Update auch nicht.
            if (changed.Count > 0)
                return Answer(RequestState.Approved, "Done", $"Aktualisiert: {text}");
            return end?.Code is 0 or WingetText.NoUpdate or WingetText.NoPackage
                ? Answer(RequestState.Approved, "Done", "Alle Programme sind aktuell.")
                : Answer(RequestState.Error, "Failed", $"Das Aktualisieren hat nicht geklappt ({Code(end?.Code)}).");
        }
        finally { _turn.Release(); }
    }

    /// <summary>
    /// Ein einzelnes Programm aktualisieren. „NotInstalled" heißt: nicht für den ganzen PC
    /// installiert, das Kind kann es selbst.
    /// </summary>
    public ElevationResponse Update(string id, string user)
    {
        if (!WingetText.IsSound(id)) return Answer(RequestState.Denied, "Policy", "Ungültige Kennung.");
        _turn.Wait();
        try
        {
            var end = _winget(["upgrade", "--id", id, "--scope", "machine", .. Install, .. Quiet], Long);
            if (end is null) return Unavailable();
            if (end.Value.Code is WingetText.NoPackage or WingetText.NoUpdate)
                return Answer(RequestState.Denied, "NotInstalled", "Dafür gibt es kein Update für den ganzen PC.");
            return Finished("packages.updated", id, id, user, end.Value.Code);
        }
        finally { _turn.Release(); }
    }

    /// <summary>
    /// Ein neues Programm installieren, nach Freigabe durch die Eltern. „UserScope" heißt:
    /// dafür braucht es keine Adminrechte, das Kind kann es selbst.
    /// </summary>
    /// <param name="progress">Meldet „Asking" und „Installing".</param>
    public async Task<ElevationResponse> InstallAsync(string id, string user, Func<string, Task> progress, CancellationToken ct)
    {
        if (!WingetText.IsSound(id)) return Answer(RequestState.Denied, "Policy", "Ungültige Kennung.");

        var machine = Show(id, "machine");
        if (machine is null) return Unavailable();
        if (machine.Value.Code != 0)
            return Answer(RequestState.Denied, "Unknown", "Dieses Programm gibt es bei winget nicht.");
        var forAll = WingetText.InstallerHash(machine.Value.Output);
        var forOne = WingetText.InstallerHash(Show(id, "user")?.Output ?? "");
        // Derselbe Installer für beides sagt nicht, ob er Adminrechte will. Dann lieber fragen.
        if (forOne is not null && forOne != forAll)
            return Answer(RequestState.Approved, "UserScope", "Dafür braucht es keine Adminrechte.");
        if (forAll is null)
            return Answer(RequestState.Denied, "Unknown", "Für diesen PC gibt es keinen passenden Installer.");

        var name = WingetText.Name(machine.Value.Output, id);
        if (!_asking.Wait(0, CancellationToken.None))
            return Answer(RequestState.Denied, "RateLimited", "Es läuft bereits eine Anfrage. Bitte warte auf die Antwort.");
        try
        {
            if (_denied.TryGetValue(id, out var no) && _now() - no < AskAgain)
                return Answer(RequestState.Denied, "RateLimited", "Das wurde gerade erst abgelehnt.");
            await progress("Asking");
            _log.Write("packages.requested", new { id, Name = name, user });
            var (ok, decision, message) = await _ask($"Programm installieren: {name} ({id})", user, ct);
            if (!ok)
            {
                if (decision != "Policy") _denied[id] = _now();
                _log.Write("request.denied", new { Name = name, id, decision });
                return Answer(RequestState.Denied, decision, message);
            }
        }
        finally { _asking.Release(); }

        // Freigegeben ist freigegeben: auch wenn das Kind inzwischen nicht mehr wartet.
        await _turn.WaitAsync(CancellationToken.None);
        try
        {
            try { await progress("Installing"); } catch (IOException) { }
            var end = _winget(["install", "--id", id, "--scope", "machine", .. Install, .. Quiet], Long);
            return end is null ? Unavailable() : Finished("packages.installed", id, name, user, end.Value.Code);
        }
        finally { _turn.Release(); }
    }

    private (int Code, string Output)? Show(string id, string scope) =>
        _winget(["show", "--id", id, "--exact", "--scope", scope, .. Quiet], Short);

    private Dictionary<string, string>? Export()
    {
        var file = Path.Combine(_dir, "programs.json");
        try
        {
            if (_winget(["export", "-o", file, "--include-versions", .. Quiet], Short) is null) return null;
            return WingetText.Installed(File.ReadAllText(file));
        }
        catch (Exception ex)
        {
            _log.Write("packages.export_failed", new { error = ex.Message });
            return null;
        }
        finally { try { File.Delete(file); } catch { } }
    }

    private ElevationResponse Finished(string what, string id, string name, string user, int code)
    {
        var restart = WingetText.Restart.Contains(code);
        if (code != 0 && !restart)
        {
            _log.Write("packages.failed", new { id, Name = name, user, code = Code(code) });
            return Answer(RequestState.Error, "Failed", $"Das hat nicht geklappt ({Code(code)}).");
        }
        _log.Write(what, new { id, Name = name, user, restart });
        return Answer(RequestState.Approved, restart ? "Restart" : "Done", restart ? "Zum Abschließen Windows neu starten." : $"{name} ist fertig.");
    }

    private ElevationResponse Unavailable()
    {
        _log.Write("packages.unavailable", new { });
        return Answer(RequestState.Error, "Unavailable", "Der Dienst kann winget nicht benutzen.");
    }
    private static string Code(int? code) => code is { } c ? $"0x{c:X8}" : "keine Antwort";
    private static ElevationResponse Answer(RequestState s, string decision, string message) =>
        new() { State = s, Decision = decision, Message = message };
}
