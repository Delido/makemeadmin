using System.Management;
using System.Runtime.Versioning;
using System.Security.Principal;
using RunAsAdmin.Service.Elevation;
using RunAsAdmin.Shared;

namespace RunAsAdmin.Service.Elevation;

/// <summary>
/// Verwaltet eine zeitlich befristete, volle Admin-Sitzung für den angemeldeten
/// Benutzer. Immer nur EINE aktive Sitzung gleichzeitig. Nach Ablauf werden die
/// Adminrechte automatisch entzogen. Während der Sitzung werden Prozessstarts
/// protokolliert.
///
/// Sicherheit: Diese Funktion darf laut Vorgabe nur nach ausdrücklicher Freigabe
/// (Home Assistant) ausgelöst werden – das stellt der Aufrufer sicher.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TimeAdminManager : IDisposable
{
    private readonly AuditLog _log;
    private readonly object _gate = new();

    private SecurityIdentifier? _activeSid;
    private string? _activeAccount;
    private DateTimeOffset _expiresAt;
    private Timer? _timer;
    private ManagementEventWatcher? _procWatcher;
    private int _processCount;
    private readonly List<string> _elevatedNames = new();

    // --- App-Start: Das Kind ist nur dafür kurz Administrator. _guard kennt die App und
    //     beurteilt, was in dieser Zeit erhöht startet. Bei der freigegebenen 15-Minuten-
    //     Zeit ist _guard null: da darf das Kind starten, was es will.
    private LaunchGuard? _guard;
    private Timer? _earlyRevokeTimer;
    // Ein laufendes Programm behält seine Rechte, auch wenn die Gruppe schon entzogen ist.
    private const int EarlyRevokeGraceSeconds = 5;

    // Wer vorher Administrator war. Wer danach dazugekommen ist, fliegt wieder raus.
    private HashSet<SecurityIdentifier>? _adminsBefore;

    /// <summary>
    /// Während eines App-Starts lief etwas anderes erhöht. Die Rechte sind dann schon
    /// entzogen. Argumente: (Prozessname, PID, wurde beendet).
    /// </summary>
    public Action<string, int, bool>? OnSuspiciousActivity { get; set; }

    // Persistenter Zustand, damit eine Admin-Zeit einen Dienst-Neustart überlebt
    // bzw. nach einem Absturz sicher beendet werden kann (kein Dauer-Admin).
    private static readonly string StateFile =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "RunAsAdmin", "timeadmin.state");

    public TimeAdminManager(AuditLog log)
    {
        _log = log;
        RecoverOnStartup();
    }

    /// <summary>
    /// Beim Dienststart: Falls eine frühere Admin-Zeit nicht sauber beendet wurde,
    /// wird sie je nach Restzeit fortgesetzt ODER das Konto wird sofort zurückgestuft.
    /// Verhindert, dass ein Kind durch Dienst-Kill dauerhaft Admin bleibt.
    /// </summary>
    private void RecoverOnStartup()
    {
        try
        {
            if (!File.Exists(StateFile)) return;
            var parts = File.ReadAllText(StateFile).Split('|');
            if (parts.Length < 2) { TryDeleteState(); return; }
            var sid = new SecurityIdentifier(parts[0]);
            var expires = DateTimeOffset.Parse(parts[1]);
            // Nur bei einem App-Start steht dahinter, wer vorher Administrator war.
            var before = parts.Length > 2 && parts[2].Length > 0
                ? parts[2].Split(',').Select(x => new SecurityIdentifier(x)).ToHashSet() : null;

            // Ein App-Start wird nicht fortgesetzt: seine Überwachung gibt es nicht mehr.
            if (before is not null) expires = DateTimeOffset.MinValue;

            if (expires <= DateTimeOffset.Now.AddSeconds(5))
            {
                // Abgelaufen (oder fast) -> sofort entziehen.
                Elevator.RemoveUserFromAdministrators(sid);
                RemoveNewAdministrators(before);
                _log.Write("timeadmin.recovered_revoke", new { sid = sid.Value, expires });
                TryDeleteState();
            }
            else
            {
                // Noch gültig -> Zeit fortsetzen, Timer neu setzen.
                lock (_gate)
                {
                    _activeSid = sid;
                    _activeAccount = TryResolveAccount(sid);
                    _expiresAt = expires;
                    _timer = new Timer(_ => Revoke("timeout"), null,
                        expires - DateTimeOffset.Now, Timeout.InfiniteTimeSpan);
                }
                _log.Write("timeadmin.recovered_resume", new { sid = sid.Value, expires });
            }
        }
        catch (Exception ex) { _log.Write("timeadmin.recover_failed", new { error = ex.Message }); TryDeleteState(); }
    }

    private static string? TryResolveAccount(SecurityIdentifier sid)
    {
        try { return (sid.Translate(typeof(NTAccount)) as NTAccount)?.Value; } catch { return null; }
    }

    private void WriteState()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!);
            var before = _guard is null || _adminsBefore is null ? "" : string.Join(',', _adminsBefore.Select(x => x.Value));
            File.WriteAllText(StateFile, $"{_activeSid?.Value}|{_expiresAt:o}|{before}");
        }
        catch { }
    }

    private static void TryDeleteState() { try { if (File.Exists(StateFile)) File.Delete(StateFile); } catch { } }

    public bool IsActive
    {
        get { lock (_gate) return _activeSid is not null; }
    }

    public int RemainingSeconds
    {
        get
        {
            lock (_gate)
            {
                if (_activeSid is null) return 0;
                var s = (int)(_expiresAt - DateTimeOffset.Now).TotalSeconds;
                return s < 0 ? 0 : s;
            }
        }
    }

    /// <summary>
    /// Gewährt dem Benutzer der aktiven Sitzung für <paramref name="minutes"/>
    /// Minuten volle Adminrechte. Gibt (ok, Nachricht) zurück.
    /// </summary>
    public (bool Ok, string Message) Grant(int minutes, string requestId, string? reason)
    {
        lock (_gate)
        {
            if (_activeSid is not null)
                return (false, $"Es läuft bereits eine Admin-Zeit (noch {RemainingSeconds / 60} Min).");

            _log.Write("timeadmin.grant_begin", new { requestId });
            var user = Elevator.GetActiveSessionUser(s => _log.Write("timeadmin.session_step", new { requestId, step = s }));
            if (user is null)
            {
                _log.Write("timeadmin.no_session", new { requestId });
                return (false, "Keine aktive Benutzersitzung gefunden.");
            }
            _log.Write("timeadmin.session_ok", new { requestId, user = user.Value.Full });

            if (!Elevator.AddUserToAdministrators(user.Value.Sid, out var detail))
            {
                _log.Write("timeadmin.already_admin", new { requestId });
                return (false, "Benutzer ist bereits Administrator – keine Zeit-Sitzung nötig.");
            }

            _activeSid = user.Value.Sid;
            _activeAccount = user.Value.Account;
            _expiresAt = DateTimeOffset.Now.AddMinutes(minutes);
            _processCount = 0;
            _elevatedNames.Clear();
            WriteState();   // persistieren, damit ein Neustart die Zeit sauber beendet

            _log.Write("timeadmin.granted", new
            {
                requestId, user = user.Value.Full, minutes, reason, detail,
            });

            StartProcessWatch(user.Value.Account);
            _timer = new Timer(_ => Revoke("timeout"), null,
                TimeSpan.FromMinutes(minutes), Timeout.InfiniteTimeSpan);

            return (true, $"Du bist jetzt {minutes} Minuten lang Administrator.");
        }
    }

    /// <summary>
    /// Kurz-Admin für den Start einer FREIGEGEBENEN App (ohne Eltern-Freigabe, da
    /// die App vorab dauerhaft erlaubt wurde), damit sie erhöht im echten Kind-Kontext
    /// startet (sichtbar, richtiges Profil). Sobald sie läuft, werden die Rechte wieder
    /// entzogen, spätestens nach <paramref name="minutes"/> Minuten. Startet das Kind in
    /// der Zeit etwas anderes erhöht, ist sofort Schluss.
    /// </summary>
    public (bool Ok, string Message) GrantForAppLaunch(int minutes, string appName, string appExePath)
    {
        lock (_gate)
        {
            if (_activeSid is not null && _guard is null)
                return (true, "Du bist gerade ohnehin Administrator.");
            if (_activeSid is not null)
            {
                // Gleich noch eine freigegebene App: auf sie warten, die Zeit beginnt neu.
                _guard!.Expect(appExePath);
                _earlyRevokeTimer?.Dispose(); _earlyRevokeTimer = null;
                _expiresAt = DateTimeOffset.Now.AddMinutes(minutes);
                _timer?.Change(TimeSpan.FromMinutes(minutes), Timeout.InfiniteTimeSpan);
                WriteState();
                _log.Write("applaunch.admin_extended", new { appName, minutes });
                return (true, "Adminrechte (kurz) verlängert.");
            }

            var user = Elevator.GetActiveSessionUser(x => _log.Write("applaunch.session_step", new { appName, step = x }));
            if (user is null)
                return (false, "Keine aktive Benutzersitzung gefunden.");

            var before = Elevator.AdministratorMembers();

            // Schon dauerhaft Admin? Dann ist nichts zu tun – App startet ohnehin erhöht.
            if (!Elevator.AddUserToAdministrators(user.Value.Sid, out var detail))
            {
                _log.Write("applaunch.already_admin", new { appName });
                return (true, "Konto ist bereits Administrator.");
            }

            _activeSid = user.Value.Sid;
            _activeAccount = user.Value.Account;
            _expiresAt = DateTimeOffset.Now.AddMinutes(minutes);
            _processCount = 0;
            _elevatedNames.Clear();
            _adminsBefore = before;
            _guard = new LaunchGuard();
            _guard.Expect(appExePath);
            WriteState();

            _log.Write("applaunch.admin_granted", new { appName, minutes, user = user.Value.Full, detail, path = appExePath });
            // Auch als echte Admin-Zeit melden, damit das Add-on-Dashboard eine Session
            // anlegt ("Admin-Zeiten pro Tag"). Beendet wird sie durch timeadmin.revoked
            // (mit der Liste der erhoeht gestarteten Programme -> "Meistgenutzte Admin-Programme").
            _log.Write("timeadmin.granted", new { user = user.Value.Full, minutes, reason = $"App-Start: {appName}" });
            _timer = new Timer(_ => Revoke("applaunch_timeout"), null,
                TimeSpan.FromMinutes(minutes), Timeout.InfiniteTimeSpan);

            // Ohne Überwachung keine Rechte: sonst wäre das Kind unbeobachtet Administrator.
            if (!StartProcessWatch(user.Value.Account))
            {
                Revoke("watch_failed");
                return (false, "Die Überwachung ließ sich nicht starten.");
            }
            return (true, $"Kurz-Admin für {minutes} Minuten gewährt.");
        }
    }

    /// <summary>Entzieht die Adminrechte sofort (Timeout oder Dienst-Stopp).</summary>
    public void Revoke(string why)
    {
        lock (_gate)
        {
            if (_activeSid is null) return;
            try { Elevator.RemoveUserFromAdministrators(_activeSid); }
            catch (Exception ex) { _log.Write("timeadmin.revoke_error", new { error = ex.Message }); }

            RemoveNewAdministrators(_guard is null ? null : _adminsBefore);
            StopProcessWatch();
            // Liste der Programme bereinigen (ohne .exe) für die HA-Zusammenfassung.
            var apps = _elevatedNames
                .Select(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n)
                .Distinct().ToArray();
            _log.Write("timeadmin.revoked", new
            {
                reason = why, account = _activeAccount,
                processesStarted = _processCount,
                apps,                               // Namen der erhöht gestarteten Programme
                appsText = string.Join(", ", apps), // kompakt für HA-Logbuch
            });

            _timer?.Dispose(); _timer = null;
            _earlyRevokeTimer?.Dispose(); _earlyRevokeTimer = null;
            _guard = null; _adminsBefore = null;
            _activeSid = null; _activeAccount = null;
            TryDeleteState();
        }
    }

    /// <summary>
    /// Entfernt, wer seit dem Beginn eines App-Starts Administrator geworden ist. Sonst
    /// könnte sich das Kind in diesen Sekunden ein zweites Konto anlegen.
    /// </summary>
    private void RemoveNewAdministrators(HashSet<SecurityIdentifier>? before)
    {
        if (before is null || Elevator.AdministratorMembers() is not { } now) return;
        foreach (var sid in now.Except(before))
        {
            try
            {
                Elevator.RemoveUserFromAdministrators(sid);
                _log.Write("admin.new_member_removed", new { sid = sid.Value, account = TryResolveAccount(sid) });
            }
            catch (Exception ex) { _log.Write("admin.new_member_remove_failed", new { sid = sid.Value, error = ex.Message }); }
        }
    }

    private bool StartProcessWatch(string account)
    {
        try
        {
            var query = new WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace");
            _procWatcher = new ManagementEventWatcher(query);
            _procWatcher.EventArrived += (_, e) =>
            {
                try
                {
                    int Number(string key) => Convert.ToInt32(e.NewEvent.Properties[key]?.Value ?? 0);
                    var name = e.NewEvent.Properties["ProcessName"]?.Value?.ToString() ?? "?";
                    OnProcessStarted(account, name, Number("ProcessID"), Number("ParentProcessID"));
                }
                catch { /* nie werfen */ }
            };
            _procWatcher.Start();
            return true;
        }
        catch (Exception ex)
        {
            _log.Write("timeadmin.watch_failed", new { error = ex.Message });
            return false;
        }
    }

    private void OnProcessStarted(string account, string name, int pid, int parentPid)
    {
        var (elevated, path, user) = Native.ProcessInfo.Describe(pid);
        var verdict = Verdict.Ignore;
        lock (_gate)
        {
            if (_activeSid is null) return;
            if (_guard is not null)
                verdict = _guard.Judge(pid, parentPid, name, path, elevated, user == _activeSid);

            // NUR Prozesse erfassen, die tatsächlich ERHÖHT (Admin) laufen –
            // das sind die interessanten. Normale Prozesse ignorieren.
            if (!elevated) return;
            _processCount++;
            if (!_elevatedNames.Contains(name)) _elevatedNames.Add(name);

            if (verdict == Verdict.AppRunning && _earlyRevokeTimer is null)
            {
                _earlyRevokeTimer = new Timer(_ => Revoke("app_running_early"), null,
                    TimeSpan.FromSeconds(EarlyRevokeGraceSeconds), Timeout.InfiniteTimeSpan);
                _log.Write("applaunch.app_detected", new { account, name, pid, revokeInSeconds = EarlyRevokeGraceSeconds });
            }
        }

        var stop = verdict is Verdict.Foreign or Verdict.Dangerous;
        // Was nur fremd ist, läuft weiter: es kann ein Spiel sein, das sein schon
        // laufender Starter öffnet. Die Rechte sind aber in jedem Fall weg.
        var killed = verdict == Verdict.Dangerous && TryKill(pid);
        // Nicht hier entziehen: Revoke beendet die Überwachung, die uns gerade aufruft.
        if (stop) Task.Run(() => Revoke("foreign_process"));

        _log.Write("timeadmin.process", new { account, name, path, pid, elevated = true, verdict = verdict.ToString() });
        if (!stop) return;
        _log.Write("admin.suspicious", new { account, name, path, pid, killed });
        try { OnSuspiciousActivity?.Invoke(name, pid, killed); } catch { }
    }

    private static bool TryKill(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            p.Kill(entireProcessTree: true);
            return true;
        }
        catch { return false; }
    }

    private void StopProcessWatch()
    {
        try { _procWatcher?.Stop(); _procWatcher?.Dispose(); }
        catch { }
        _procWatcher = null;
    }

    public void Dispose() => Revoke("service_stop");
}
