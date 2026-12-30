using System.Runtime.Versioning;
using RunAsAdmin.Service.Approval;
using RunAsAdmin.Service.Elevation;
using RunAsAdmin.Shared;

namespace RunAsAdmin.Service;

/// <summary>
/// Entscheidet über eine Anfrage und startet das Programm bei Freigabe.
/// Ablauf: App in Freigabeliste finden → Datei verifizieren → bei AutoApprove
/// sofort starten, sonst Home Assistant fragen → starten oder ablehnen.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RequestHandler
{
    private readonly AppConfig _cfg;
    private readonly AuditLog _log;
    private readonly IApprover _approver;
    private readonly Elevator _elevator = new();
    private readonly TimeAdminManager _timeAdmin;
    private readonly TaskLauncher _taskLauncher;
    private readonly PinGuard _pin = new();

    /// <summary>Feste Dauer der Admin-Zeit (laut Vorgabe 15 Minuten).</summary>
    public const int TimeAdminMinutes = 15;

    /// <summary>
    /// Kurze Admin-Dauer beim Start einer freigegebenen App. Lang genug, damit das
    /// Programm (inkl. Anti-Cheat-Treiber) hochkommt, danach automatischer Entzug.
    /// </summary>
    public const int AppAdminMinutes = 2;

    /// <summary>Ist der aktive Freigabe-Weg (HA-Webhook oder Server-Add-on) eingerichtet?</summary>
    private bool ApprovalConfigured => _cfg.Mode == ApprovalMode.Server
        ? !string.IsNullOrWhiteSpace(_cfg.Server.BaseUrl)
        : _cfg.HomeAssistant.Enabled;

    /// <summary>Name des aktiven Freigabe-Wegs fürs Protokoll/Entscheidungstext.</summary>
    private string ApprovalSource => _cfg.Mode == ApprovalMode.Server ? "Server" : "HomeAssistant";

    public RequestHandler(AppConfig cfg, AuditLog log, IApprover approver,
        TimeAdminManager timeAdmin)
    {
        _cfg = cfg;
        _log = log;
        _approver = approver;
        _timeAdmin = timeAdmin;
        _taskLauncher = new TaskLauncher(log);
    }

    /// <summary>Installations-Anfragen dürfen länger offen bleiben: das Kind wartet nicht davor.</summary>
    private const int InstallTimeoutSeconds = 600;

    /// <summary>Fragt die Eltern, ob ein Programm installiert werden darf.</summary>
    public async Task<(bool Ok, string Decision, string Message)> AskInstallAsync(string text, string user, CancellationToken ct)
    {
        if (!ApprovalConfigured)
            return (false, "Policy", "Neue Programme brauchen eine Freigabe, aber die Anbindung (Home Assistant bzw. Server) ist nicht eingerichtet.");
        var result = await _approver.AskAsync(new ApprovalAsk
        {
            RequestId = Guid.NewGuid().ToString("N"),
            User = user,
            AppName = text,
            Kind = "install",
            Path = "(winget)",
            Secret = _cfg.HomeAssistant.CallbackSecret,
            CallbackUrl = CallbackUrl(),
        }, Math.Max(InstallTimeoutSeconds, _cfg.ApprovalTimeoutSeconds), ct);
        if (result.Approved) return (true, ApprovalSource, "");
        return result.DecidedBy switch
        {
            // Niemand hat Nein gesagt, also darf gleich noch einmal gefragt werden.
            "timeout" => (false, "Policy", "Keine Antwort rechtzeitig erhalten. Bitte erneut anfragen."),
            "error" => (false, "Policy", "Die Eltern sind gerade nicht erreichbar. Bitte später erneut anfragen."),
            _ => (false, ApprovalSource, "Die Anfrage wurde abgelehnt."),
        };
    }

    /// <summary>Status einer laufenden Admin-Zeit.</summary>
    public TimeAdminResponse TimeStatus() => new()
    {
        State = RequestState.Approved,
        Active = _timeAdmin.IsActive,
        RemainingSeconds = _timeAdmin.RemainingSeconds,
        Message = _timeAdmin.IsActive
            ? $"Admin-Zeit aktiv, noch {_timeAdmin.RemainingSeconds / 60} Min."
            : "Keine Admin-Zeit aktiv.",
    };

    /// <summary>
    /// Fordert eine zeitlich befristete Admin-Sitzung an. Immer mit Freigabe über
    /// Home Assistant (nie automatisch), wie vom Besitzer vorgegeben.
    /// </summary>
    // Rate-Begrenzung: nur eine offene Anfrage, Mindestabstand nach der letzten.
    private int _requestInFlight;          // 0/1
    private DateTimeOffset _lastRequestEnd = DateTimeOffset.MinValue;
    private static readonly TimeSpan MinGap = TimeSpan.FromSeconds(20);

    public async Task<TimeAdminResponse> GrantTimeAsync(string requestingUser, string? reason,
        CancellationToken ct)
    {
        var requestId = Guid.NewGuid().ToString("N");

        if (_timeAdmin.IsActive)
            return new TimeAdminResponse
            {
                State = RequestState.Denied, Decision = "AlreadyActive",
                Active = true, RemainingSeconds = _timeAdmin.RemainingSeconds,
                Message = $"Es läuft schon eine Admin-Zeit (noch {_timeAdmin.RemainingSeconds / 60} Min).",
            };

        // Rate-Limit: läuft schon eine Anfrage? Zu schnell nach der letzten?
        if (System.Threading.Interlocked.CompareExchange(ref _requestInFlight, 1, 0) != 0)
            return new TimeAdminResponse
            {
                State = RequestState.Denied, Decision = "RateLimited",
                Message = "Es läuft bereits eine Anfrage. Bitte warte, bis Papa geantwortet hat.",
            };
        var sinceLast = DateTimeOffset.Now - _lastRequestEnd;
        if (sinceLast < MinGap)
        {
            _requestInFlight = 0;
            var wait = (int)(MinGap - sinceLast).TotalSeconds + 1;
            _log.Write("timeadmin.rate_limited", new { requestingUser, waitSeconds = wait });
            return new TimeAdminResponse
            {
                State = RequestState.Denied, Decision = "RateLimited",
                Message = $"Zu viele Anfragen. Bitte {wait} Sekunden warten.",
            };
        }

        try
        {
            return await GrantTimeInnerAsync(requestId, requestingUser, reason, ct);
        }
        finally
        {
            _lastRequestEnd = DateTimeOffset.Now;
            _requestInFlight = 0;
        }
    }

    /// <summary>
    /// Fallback ohne HA/Server: Papa gibt am Kinder-PC die Eltern-PIN ein und
    /// gewährt damit direkt 15 Minuten Admin-Zeit. Funktioniert auch offline.
    /// </summary>
    public TimeAdminResponse GrantTimeLocal(string requestingUser, string? pin, string? reason)
    {
        if (string.IsNullOrEmpty(_cfg.ParentPinHash))
            return new TimeAdminResponse
            {
                State = RequestState.Denied, Decision = "Policy",
                Message = "Es ist noch keine Eltern-PIN eingerichtet. Bitte zuerst in den Einstellungen setzen.",
            };

        if (!_pin.Check(pin, _cfg.ParentPinHash, out var pinError))
        {
            _log.Write("timeadmin.local_pin_wrong", new { requestingUser });
            return new TimeAdminResponse
            {
                State = RequestState.Denied, Decision = "PinWrong",
                Message = pinError,
            };
        }

        if (_timeAdmin.IsActive)
            return new TimeAdminResponse
            {
                State = RequestState.Denied, Decision = "AlreadyActive",
                Active = true, RemainingSeconds = _timeAdmin.RemainingSeconds,
                Message = $"Es läuft schon eine Admin-Zeit (noch {_timeAdmin.RemainingSeconds / 60} Min).",
            };

        var requestId = Guid.NewGuid().ToString("N");
        _log.Write("timeadmin.requested", new { requestId, requestingUser, minutes = TimeAdminMinutes, reason, via = "local_pin" });

        var (ok, msg) = _timeAdmin.Grant(TimeAdminMinutes, requestId, reason ?? "Lokal per Eltern-PIN");
        return new TimeAdminResponse
        {
            State = ok ? RequestState.Approved : RequestState.Error,
            Decision = "LocalPin",
            Active = ok, RemainingSeconds = ok ? _timeAdmin.RemainingSeconds : 0,
            Message = msg,
        };
    }

    private async Task<TimeAdminResponse> GrantTimeInnerAsync(string requestId, string requestingUser,
        string? reason, CancellationToken ct)
    {
        if (!ApprovalConfigured)
            return new TimeAdminResponse
            {
                State = RequestState.Denied, Decision = "Policy",
                Message = "Admin-Zeit braucht eine Freigabe, aber die Anbindung (Home Assistant bzw. Server) ist nicht eingerichtet.",
            };

        _log.Write("timeadmin.requested", new { requestId, requestingUser, minutes = TimeAdminMinutes, reason });

        var ask = new ApprovalAsk
        {
            RequestId = requestId,
            User = requestingUser,
            AppName = $"VOLLE ADMINRECHTE für {TimeAdminMinutes} Minuten",
            Path = "(Zeit-Admin)",
            Reason = reason,
            Secret = _cfg.HomeAssistant.CallbackSecret,
            CallbackUrl = CallbackUrl(),
        };
        var result = await _approver.AskAsync(ask, _cfg.ApprovalTimeoutSeconds, ct);

        if (!result.Approved)
        {
            var decision = result.DecidedBy == "timeout" ? "Timeout" : ApprovalSource;
            _log.Write("timeadmin.denied", new { requestId, decision });
            return new TimeAdminResponse
            {
                State = RequestState.Denied, Decision = decision,
                Message = decision == "Timeout"
                    ? "Keine Antwort rechtzeitig erhalten."
                    : "Die Anfrage wurde abgelehnt.",
            };
        }

        var (ok, msg) = _timeAdmin.Grant(TimeAdminMinutes, requestId, reason);
        return new TimeAdminResponse
        {
            State = ok ? RequestState.Approved : RequestState.Error,
            Decision = ApprovalSource,
            Active = ok, RemainingSeconds = ok ? _timeAdmin.RemainingSeconds : 0,
            Message = msg,
        };
    }

    public async Task<ElevationResponse> HandleAsync(ElevationRequest req, string requestingUser,
        CancellationToken ct)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var app = ResolveApp(req);

        // Unbekanntes Programm: Wenn ein gültiger Dateipfad zu einer .exe vorliegt,
        // bauen wir eine Ad-hoc-Anfrage. Am Handy gibt es dann zusätzlich "Immer erlauben".
        var isAdhoc = false;
        if (app is null)
        {
            var candidate = (req.CustomPath ?? "").Trim('"');
            if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate)
                || !candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                _log.Write("request.unknown_app", new { requestId, requestingUser, req.AppName, req.CustomPath });
                return new ElevationResponse
                {
                    State = RequestState.Denied,
                    Decision = "Policy",
                    Message = "Programm ist nicht freigegeben. Bitte eine .exe auswählen oder vom Elternteil eintragen lassen.",
                };
            }
            if (!ApprovalConfigured)
            {
                return new ElevationResponse
                {
                    State = RequestState.Denied, Decision = "Policy",
                    Message = "Neue Programme brauchen eine Freigabe, aber die Anbindung (Home Assistant bzw. Server) ist nicht eingerichtet.",
                };
            }
            isAdhoc = true;
            app = new AllowedApp
            {
                Name = Path.GetFileNameWithoutExtension(candidate),
                Path = candidate,
                AutoApprove = false,
                // Herausgeber auslesen, falls signiert – für die spätere Absicherung.
                ExpectedPublisher = TryGetPublisher(candidate),
            };
        }

        _log.Write("request.received", new
        {
            requestId, requestingUser, app.Name, app.Path, app.AutoApprove, isAdhoc, reason = req.Reason,
        });

        // Vor jeder Freigabe die Datei prüfen (Herausgeber/Hash/Pfad).
        var verify = FileVerifier.Verify(app);
        if (!verify.Ok)
        {
            _log.Write("request.verify_failed", new { requestId, app.Name, detail = verify.Detail });
            return new ElevationResponse
            {
                State = RequestState.Denied,
                Decision = "IntegrityCheck",
                Message = $"Sicherheitsprüfung fehlgeschlagen: {verify.Detail}",
            };
        }
        _log.Write("request.verified", new { requestId, app.Name, detail = verify.Detail });

        bool approved;
        bool persist = false;
        string decision;

        if (app.AutoApprove)
        {
            approved = true;
            decision = "Auto";
        }
        else if (!ApprovalConfigured)
        {
            approved = false;
            decision = "Policy";
        }
        else
        {
            var ask = new ApprovalAsk
            {
                RequestId = requestId,
                User = requestingUser,
                AppName = app.Name,
                Path = app.Path,
                Reason = req.Reason ?? app.Reason,
                Secret = _cfg.HomeAssistant.CallbackSecret,
                CallbackUrl = CallbackUrl(),
                AllowPersist = isAdhoc,   // "Immer erlauben" nur für neue Programme anbieten
            };
            var result = await _approver.AskAsync(ask, _cfg.ApprovalTimeoutSeconds, ct);
            _log.Write("request.approval_returned", new { requestId, result.Approved, result.Persist, result.DecidedBy });
            approved = result.Approved;
            persist = result.Approved && result.Persist && isAdhoc;
            decision = result.DecidedBy == "timeout" ? "Timeout" : ApprovalSource;
        }

        // "Immer erlauben": Programm dauerhaft eintragen (dieser Pfad, mit Hash abgesichert).
        if (persist)
        {
            try
            {
                var permanent = new AllowedApp
                {
                    Name = app.Name,
                    Path = app.Path,
                    Category = GuessCategory(app.Path),
                    AutoApprove = true,               // künftig grüne Kachel, sofort
                    ExpectedPublisher = app.ExpectedPublisher,
                    ExpectedSha256 = string.IsNullOrEmpty(app.ExpectedPublisher)
                        ? FileVerifier.Sha256(app.Path)   // ohne Signatur: per Hash absichern
                        : null,
                    Reason = req.Reason ?? "Von Papa dauerhaft erlaubt",
                };
                // Als SYSTEM schreiben (nicht als impersoniertes Kind) – sonst "Access
                // denied" auf die gehärtete config.json.
                Elevator.EnsureNotImpersonating();
                _cfg.AddAllowedApp(permanent);
                _log.Write("request.persisted", new { requestId, permanent.Name, permanent.Path });

                // Hinweis: Der Start läuft jetzt primär über den Dienst (Weg A,
                // LaunchElevatedAsService). Die geplante Aufgabe wird NICHT mehr bei der
                // Freigabe angelegt – sie entsteht nur noch bei Bedarf im Task-Fallback
                // (TryLaunchViaTask), falls Weg A ausfällt. Das vermeidet verwaiste Tasks.

                ReportRegisteredGames();   // Add-on-Übersicht aktualisieren
                app = permanent;   // ab hier mit dem dauerhaften Eintrag weiterarbeiten
            }
            catch (Exception ex)
            {
                _log.Write("request.persist_failed", new { requestId, app.Name, error = ex.Message });
            }
        }

        if (!approved)
        {
            _log.Write("request.denied", new { requestId, app.Name, decision });
            return new ElevationResponse
            {
                State = RequestState.Denied,
                Decision = decision,
                Message = decision == "Timeout"
                    ? "Keine Antwort rechtzeitig erhalten. Bitte erneut anfragen."
                    : "Die Anfrage wurde abgelehnt.",
            };
        }

        _log.Write("launch.begin", new { requestId, app.Name, app.Path });

        // Gleicher, FUNKTIONIERENDER Weg wie LaunchGame: Das Kind wird kurz Admin,
        // dann startet der CLIENT (GUI/Anfrage-Dialog) die App selbst in der sichtbaren
        // Sitzung. Der Dienst-interne Start (LaunchElevatedAsService) bleibt an der
        // Session-0-Isolation unsichtbar – deshalb NICHT mehr hier starten.
        var (grantOk, grantMsg) = _timeAdmin.GrantForAppLaunch(AppAdminMinutes, app.Name, app.Path);
        if (!grantOk)
        {
            _log.Write("launch.grant_failed", new { requestId, app.Name, grantMsg });
            return new ElevationResponse
            {
                State = RequestState.Error, Decision = decision,
                Message = $"Adminrechte konnten nicht erteilt werden: {grantMsg}",
            };
        }

        _log.Write("launch.admin_ready", new { requestId, app.Name, adminMinutes = AppAdminMinutes });
        // Fuer Dashboard-Statistik ("Meistgespielte Spiele") + Verlauf ("... gestartet").
        _log.Write("game.launched", new { game = app.Name, user = requestingUser });
        return new ElevationResponse
        {
            State = RequestState.Approved,
            Decision = "GameClientLaunch",   // Signal an den Client: du startest selbst
            Message = $"{app.Name} wird gestartet.",
            LaunchPath = app.Path,
            LaunchArgs = app.Arguments,
        };
    }

    /// <summary>
    /// Startet eine App über ihre geplante Aufgabe. Fehlt die Aufgabe noch (z. B.
    /// Bestands-Freigabe), wird sie vorher angelegt. Gibt (false, Grund) zurück,
    /// wenn weder Anlegen noch Start klappen.
    /// </summary>
    private (bool Ok, string Message) TryLaunchViaTask(AllowedApp app)
    {
        // Die Datei muss existieren – sonst kann weder Aufgabe angelegt noch gestartet werden.
        if (string.IsNullOrWhiteSpace(app.Path) || !File.Exists(app.Path))
            return (false, $"Programmdatei nicht gefunden: {app.Path}");

        var acct = GetActiveAccount();
        if (acct is null) return (false, "kein angemeldeter Benutzer gefunden");

        // Aufgabe immer zuerst anlegen/aktualisieren (idempotent, /F), dann starten.
        // So ist der Pfad/Account stets aktuell und eine fehlende Aufgabe kein Problem.
        var (regOk, regMsg) = _taskLauncher.Register(app, acct);
        if (!regOk) return (false, regMsg);
        return _taskLauncher.Launch(app);
    }

    /// <summary>
    /// Grobe Einordnung beim ersten Freigeben (nur Anzeige): Pfad-Merkmale deuten auf
    /// ein Spiel (Steam/Epic/Riot/Games-Ordner) hin, sonst Tool. Der Elternteil kann
    /// die Kategorie später in der GUI ändern.
    /// </summary>
    private static AppCategory GuessCategory(string path)
    {
        var p = (path ?? "").ToLowerInvariant();
        string[] gameHints =
        {
            "steam", "steamapps", "epic games", "epicgames", "riot games", "riotgames",
            "ubisoft", "ea games", "ea\\", "\\games\\", "battle.net", "gog galaxy",
            "fortnite", "minecraft", "roblox",
        };
        return gameHints.Any(h => p.Contains(h)) ? AppCategory.Spiel : AppCategory.Tool;
    }

    /// <summary>Kontoname (Domain\\User) der aktiven Sitzung für die Aufgabe, oder null.</summary>
    private string? GetActiveAccount()
    {
        try
        {
            var u = Elevator.GetActiveSessionUser();
            return u?.Account;
        }
        catch { return null; }
    }

    /// <summary>
    /// Startet ein bereits dauerhaft freigegebenes Spiel direkt (GUI-Reiter „Spiele"/Tray).
    /// Prüft vorher die Datei (Hash/Herausgeber) gegen Austausch.
    /// </summary>
    public ElevationResponse LaunchGame(string path, string requestingUser)
    {
        var app = _cfg.AllowedApps.FirstOrDefault(a =>
            string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase) && a.AutoApprove);
        if (app is null)
            return new ElevationResponse { State = RequestState.Denied, Decision = "Policy",
                Message = "Dieses Programm ist nicht dauerhaft freigegeben." };

        var verify = FileVerifier.Verify(app);
        if (!verify.Ok)
        {
            _log.Write("game.verify_failed", new { app.Name, detail = verify.Detail });
            return new ElevationResponse { State = RequestState.Denied, Decision = "IntegrityCheck",
                Message = $"Sicherheitsprüfung fehlgeschlagen: {verify.Detail}" };
        }

        _log.Write("game.launch_requested", new { app.Name, requestingUser });

        // KONZEPT: Das Kind wird für diese freigegebene App KURZ (AppAdminMinutes)
        // global Administrator – ohne Eltern-Freigabe, weil die App vorab dauerhaft
        // erlaubt wurde. Der Dienst startet die App aber NICHT selbst (das würde aus
        // Session 0 unsichtbar bleiben) – stattdessen startet die GUI das Programm
        // selbst in ihrer sichtbaren Sitzung. Da das Kind jetzt Admin ist, läuft es
        // dort erhöht. Nach AppAdminMinutes automatischer Entzug (Timer).
        var (grantOk, grantMsg) = _timeAdmin.GrantForAppLaunch(AppAdminMinutes, app.Name, app.Path);
        if (!grantOk)
        {
            _log.Write("game.grant_failed", new { app.Name, grantMsg });
            return new ElevationResponse { State = RequestState.Error, Decision = "Game",
                Message = $"Adminrechte konnten nicht erteilt werden: {grantMsg}" };
        }

        _log.Write("game.admin_ready", new { app.Name, adminMinutes = AppAdminMinutes });
        // Fuer Dashboard-Statistik ("Meistgespielte Spiele") + Verlauf ("... gestartet").
        _log.Write("game.launched", new { game = app.Name, user = requestingUser });
        // Der Client (GUI) startet das Programm selbst – Pfad + Args zurückgeben.
        return new ElevationResponse
        {
            State = RequestState.Approved,
            Decision = "GameClientLaunch",   // Signal an die GUI: du startest selbst
            Message = $"{app.Name} wird gestartet.",
            LaunchPath = app.Path,
            LaunchArgs = app.Arguments,
        };
    }

    /// <summary>
    /// Entfernt eine dauerhaft freigegebene App (PIN-geschützt). Räumt auch eine evtl.
    /// vorhandene geplante Aufgabe weg.
    /// </summary>
    public ElevationResponse RemoveApp(string path, string? pin, string requestingUser)
    {
        if (string.IsNullOrEmpty(_cfg.ParentPinHash))
            return new ElevationResponse { State = RequestState.Denied, Decision = "Policy",
                Message = "Es ist keine Eltern-PIN gesetzt." };
        if (!_pin.Check(pin, _cfg.ParentPinHash, out var pinError))
            return new ElevationResponse { State = RequestState.Denied, Decision = "PinWrong",
                Message = pinError };

        var app = _cfg.AllowedApps.FirstOrDefault(a =>
            string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase));
        if (app is null)
            return new ElevationResponse { State = RequestState.Denied, Decision = "Policy",
                Message = "Diese App ist nicht freigegeben." };

        try { _taskLauncher.Unregister(app); } catch { }

        Elevator.EnsureNotImpersonating();
        var removed = _cfg.RemoveAllowedApp(path);
        _log.Write("app.removed", new { app.Name, path, by = requestingUser, removed });
        ReportRegisteredGames();   // Add-on-Übersicht aktualisieren
        return new ElevationResponse { State = RequestState.Approved, Decision = "Removed",
            Message = $"{app.Name} wurde entfernt." };
    }

    /// <summary>
    /// Entfernt freigegebene Apps per NAME (vom Add-on-Dashboard angestoßen). Die
    /// Autorisierung erfolgt dort (Dashboard-PIN), daher hier ohne PIN-Prüfung.
    /// </summary>
    public void RemoveAppsByName(IEnumerable<string> names)
    {
        Elevator.EnsureNotImpersonating();
        foreach (var name in names)
        {
            var app = _cfg.AllowedApps.FirstOrDefault(a =>
                string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
            if (app is null) continue;
            try { _taskLauncher.Unregister(app); } catch { }
            _cfg.RemoveAllowedApp(app.Path);
            _log.Write("app.removed", new { app.Name, app.Path, by = "server-dashboard" });
        }
        ReportRegisteredGames();
    }

    /// <summary>
    /// Startet den Windows-Dienst kurz neu, damit geänderte Einstellungen (Modus,
    /// Server-Adresse/Token) wirksam werden. Läuft über eine losgelöste cmd, die erst
    /// wartet (damit die Antwort noch zum Client geht) und dann sc stop/start macht.
    /// </summary>
    private void ScheduleServiceRestart()
    {
        try
        {
            var cmd = "/c timeout /t 2 /nobreak >nul & sc stop RunAsAdmin >nul 2>&1 & " +
                      "ping 127.0.0.1 -n 3 >nul & sc start RunAsAdmin >nul 2>&1";
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", cmd)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            };
            System.Diagnostics.Process.Start(psi);
            _log.Write("service.restart_scheduled", new { });
        }
        catch (Exception ex) { _log.Write("service.restart_failed", new { error = ex.Message }); }
    }

    /// <summary>
    /// Meldet die aktuell dauerhaft freigegebenen Spiele nach außen (Add-on-Übersicht
    /// „welche Spiele sind auf diesem PC freigegeben"). Feuern-und-vergessen.
    /// </summary>
    public void ReportRegisteredGames()
    {
        try
        {
            var games = _cfg.AllowedApps
                .Where(a => a.AutoApprove && !string.IsNullOrWhiteSpace(a.Path))
                .Select(a => a.Name)
                .ToList();
            _log.Write("games.registered", new { count = games.Count, games });
        }
        catch { }
    }

    private string? _cachedCallbackHost;

    /// <summary>
    /// Adresse, unter der HA den Rückkanal erreicht. Bevorzugt die lokale LAN-IP
    /// (Hostnamen-Auflösung von HA aus ist oft nicht gegeben), Fallback Hostname.
    /// </summary>
    private string CallbackUrl()
    {
        _cachedCallbackHost ??= ResolveLocalIp() ?? Environment.MachineName;
        return $"http://{_cachedCallbackHost}:{_cfg.HomeAssistant.CallbackPort}/decision/";
    }

    private static string? ResolveLocalIp()
    {
        try
        {
            // Die IP ermitteln, über die ausgehende Verbindungen laufen (ohne zu senden).
            using var socket = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Dgram, 0);
            socket.Connect("8.8.8.8", 65530);
            if (socket.LocalEndPoint is System.Net.IPEndPoint ep)
                return ep.Address.ToString();
        }
        catch { }
        return null;
    }

    /// <summary>Herausgeber aus der Signatur lesen; null, wenn unsigniert/ungültig.</summary>
    private static string? TryGetPublisher(string path)
    {
        var (ok, subject) = FileVerifier.AuthenticodePublisher(path);
        if (!ok || string.IsNullOrWhiteSpace(subject)) return null;
        // Aus dem Zertifikat-Subject den CN herausziehen (z. B. CN="Valve Corp.").
        foreach (var part in subject.Split(','))
        {
            var p = part.Trim();
            if (p.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
                return p[3..].Trim('"', ' ');
        }
        return null;
    }

    /// <summary>Prüft, ob das Kind-Konto dauerhaft Admin ist (Tool waere dann wirkungslos).</summary>
    public AdminCheckResponse AdminCheck()
    {
        var user = Elevator.GetActiveSessionUser();
        if (user is null)
            return new AdminCheckResponse { State = RequestState.Error, Message = "Keine aktive Sitzung." };

        // Während einer aktiven Zeit-Admin-Session ist er legitim Admin – nicht warnen.
        if (_timeAdmin.IsActive)
            return new AdminCheckResponse { State = RequestState.Approved, IsPermanentAdmin = false,
                Account = user.Value.Full, Message = "Admin-Zeit aktiv." };

        var perm = Elevator.IsPermanentAdmin(user.Value.Sid);
        _log.Write("admincheck", new { user = user.Value.Full, permanentAdmin = perm });
        return new AdminCheckResponse
        {
            State = RequestState.Approved,
            IsPermanentAdmin = perm,
            Account = user.Value.Full,
            Message = perm
                ? "Dieses Konto ist dauerhaft Administrator. RunAsAdmin kann nichts kontrollieren, solange das so ist."
                : "Konto ist Standardbenutzer – alles gut.",
        };
    }

    /// <summary>Stuft das Kind-Konto auf Standardbenutzer herunter (nur mit korrekter PIN).</summary>
    public AdminCheckResponse Demote(string? pin)
    {
        if (string.IsNullOrEmpty(_cfg.ParentPinHash))
            return new AdminCheckResponse { State = RequestState.Denied, Message = "Erst eine Eltern-PIN festlegen." };
        if (!_pin.Check(pin, _cfg.ParentPinHash, out var pinError))
            return new AdminCheckResponse { State = RequestState.Denied, Message = pinError };

        var user = Elevator.GetActiveSessionUser();
        if (user is null)
            return new AdminCheckResponse { State = RequestState.Error, Message = "Keine aktive Sitzung." };
        try
        {
            Elevator.DemoteFromAdministrators(user.Value.Sid);
            _log.Write("admin.demoted", new { user = user.Value.Full });
            return new AdminCheckResponse { State = RequestState.Approved, IsPermanentAdmin = false,
                Account = user.Value.Full,
                Message = "Konto auf Standardbenutzer heruntergestuft. Bitte neu anmelden, damit es wirkt." };
        }
        catch (Exception ex)
        {
            return new AdminCheckResponse { State = RequestState.Error, Message = $"Fehlgeschlagen: {ex.Message}" };
        }
    }

    /// <summary>Verlauf der letzten relevanten Ereignisse aus dem Audit-Log.</summary>
    public HistoryResponse History(int max = 30)
    {
        var resp = new HistoryResponse();
        try
        {
            var file = Path.Combine(_cfg.LogDirectory, $"audit-{DateTime.Now:yyyy-MM-dd}.jsonl");
            if (!File.Exists(file)) return resp;
            var lines = File.ReadLines(file).ToArray();
            foreach (var line in lines.Reverse())
            {
                if (resp.Items.Count >= max) break;
                var item = ParseHistory(line);
                if (item is not null) resp.Items.Add(item);
            }
        }
        catch { }
        return resp;
    }

    private static HistoryItem? ParseHistory(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            var ev = root.GetProperty("event").GetString() ?? "";
            var ts = root.TryGetProperty("ts", out var t) ? t.GetString() ?? "" : "";
            var time = DateTimeOffset.TryParse(ts, out var dto) ? dto.ToString("HH:mm") : "";
            var data = root.TryGetProperty("data", out var d) ? d : default;
            string? name = data.ValueKind == System.Text.Json.JsonValueKind.Object
                && data.TryGetProperty("Name", out var n) ? n.GetString() : null;

            return ev switch
            {
                "timeadmin.granted" => new HistoryItem { Time = time, Kind = "grant", Text = "Adminrechte freigegeben (15 Min)" },
                "timeadmin.revoked" => new HistoryItem { Time = time, Kind = "info", Text = "Adminrechte abgelaufen" },
                "timeadmin.denied" => new HistoryItem { Time = time, Kind = "deny", Text = "Adminrechte abgelehnt" },
                "request.denied" => new HistoryItem { Time = time, Kind = "deny", Text = $"Abgelehnt: {name}" },
                "packages.installed" => new HistoryItem { Time = time, Kind = "grant", Text = $"Installiert: {name}" },
                "packages.updated" when !string.IsNullOrEmpty(name) => new HistoryItem { Time = time, Kind = "info", Text = $"Aktualisiert: {name}" },
                "packages.failed" => new HistoryItem { Time = time, Kind = "deny", Text = $"Nicht geklappt: {name}" },
                "launch.success" => new HistoryItem { Time = time, Kind = "grant", Text = $"Gestartet: {name}" },
                _ => null,
            };
        }
        catch { return null; }
    }

    /// <summary>PIN-Status (ist schon eine Eltern-PIN gesetzt?).</summary>
    public SettingsResponse PinStatus() => new()
    {
        State = RequestState.Approved,
        PinIsSet = !string.IsNullOrEmpty(_cfg.ParentPinHash),
    };

    /// <summary>Liefert die aktuellen Einstellungen (ohne Secret-Klartext).</summary>
    public SettingsResponse GetSettings()
    {
        var ha = _cfg.HomeAssistant;
        var sv = _cfg.Server;
        return new SettingsResponse
        {
            State = RequestState.Approved,
            PinIsSet = !string.IsNullOrEmpty(_cfg.ParentPinHash),
            Settings = new SettingsPayload
            {
                Mode = _cfg.Mode,
                BaseUrl = ha.BaseUrl,
                RequestWebhookId = ha.RequestWebhookId,
                EventWebhookId = ha.EventWebhookId,
                CallbackPort = ha.CallbackPort,
                Enabled = ha.Enabled,
                ReportEvents = ha.ReportEvents,
                SecretIsSet = !string.IsNullOrEmpty(ha.CallbackSecretEnc),
                ServerBaseUrl = sv.BaseUrl,
                ServerTokenIsSet = !string.IsNullOrEmpty(sv.TokenEnc),
            },
        };
    }

    /// <summary>
    /// Speichert Einstellungen. Nur erlaubt, wenn die PIN stimmt – oder wenn noch
    /// gar keine PIN gesetzt ist (Ersteinrichtung), dann muss NewPin gesetzt werden.
    /// </summary>
    public SettingsResponse SaveSettings(SettingsPayload p, string requestingUser)
    {
        var pinSet = !string.IsNullOrEmpty(_cfg.ParentPinHash);

        if (pinSet)
        {
            if (!_pin.Check(p.Pin, _cfg.ParentPinHash, out var pinError))
            {
                _log.Write("settings.pin_wrong", new { requestingUser });
                return new SettingsResponse { State = RequestState.Denied, PinIsSet = true,
                    Message = pinError };
            }
        }
        else
        {
            // Ersteinrichtung: es MUSS eine neue PIN gesetzt werden.
            if (string.IsNullOrWhiteSpace(p.NewPin) || p.NewPin.Length < 4)
                return new SettingsResponse { State = RequestState.Denied, PinIsSet = false,
                    Message = "Bitte zuerst eine Eltern-PIN (mind. 4 Zeichen) festlegen." };
        }

        _cfg.Mode = p.Mode;

        var ha = _cfg.HomeAssistant;
        ha.BaseUrl = (p.BaseUrl ?? "").TrimEnd('/');
        ha.RequestWebhookId = string.IsNullOrWhiteSpace(p.RequestWebhookId) ? ha.RequestWebhookId : p.RequestWebhookId;
        ha.EventWebhookId = string.IsNullOrWhiteSpace(p.EventWebhookId) ? ha.EventWebhookId : p.EventWebhookId;
        ha.CallbackPort = p.CallbackPort > 0 ? p.CallbackPort : ha.CallbackPort;
        ha.Enabled = p.Enabled;
        ha.ReportEvents = p.ReportEvents;

        var sv = _cfg.Server;
        sv.BaseUrl = (p.ServerBaseUrl ?? "").TrimEnd('/');

        if (!string.IsNullOrEmpty(p.NewSecret)) ha.SetSecret(p.NewSecret);
        if (!string.IsNullOrEmpty(p.NewServerToken)) sv.SetToken(p.NewServerToken);
        if (!string.IsNullOrEmpty(p.NewPin)) _cfg.ParentPinHash = Secret.HashPin(p.NewPin);

        try
        {
            Elevator.EnsureNotImpersonating();   // als SYSTEM speichern, nicht als Kind
            if (!string.IsNullOrEmpty(_cfg.SourcePath)) _cfg.Save(_cfg.SourcePath);
            _log.Write("settings.saved", new { requestingUser, mode = _cfg.Mode.ToString(), ha.BaseUrl, ha.Enabled, serverUrl = sv.BaseUrl });

            // Die Anbindung (Approver/EventReporter) wird beim Dienststart aus der
            // Config gebaut. Damit geänderte Adresse/Token/Modus WIRKEN, den Dienst
            // kurz neu starten. Sonst meldet er weiter an die alte Stelle.
            ScheduleServiceRestart();

            return new SettingsResponse { State = RequestState.Approved, PinIsSet = true,
                Message = "Einstellungen gespeichert. Der Dienst startet kurz neu." };
        }
        catch (Exception ex)
        {
            _log.Write("settings.save_failed", new { error = ex.Message });
            return new SettingsResponse { State = RequestState.Error, PinIsSet = pinSet,
                Message = $"Speichern fehlgeschlagen: {ex.Message}" };
        }
    }

    /// <summary>Liefert die anzeigbaren Programme für die GUI (ohne interne Felder).</summary>
    public AppListResponse ListApps()
    {
        return new AppListResponse
        {
            Apps = _cfg.AllowedApps.Select(a => new AppInfo
            {
                Name = a.Name,
                Path = a.Path,
                Category = a.Category,
                AutoApprove = a.AutoApprove,
                Reason = a.Reason,
                Available = !string.IsNullOrWhiteSpace(a.Path) && File.Exists(a.Path),
            }).ToList(),
        };
    }

    /// <summary>Findet die passende Regel. Benannte Apps nur über die Freigabeliste.</summary>
    private AllowedApp? ResolveApp(ElevationRequest req)
    {
        if (!string.IsNullOrWhiteSpace(req.AppName))
        {
            return _cfg.AllowedApps.FirstOrDefault(a =>
                string.Equals(a.Name, req.AppName, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(req.CustomPath))
        {
            // Ein freier Pfad wird nur akzeptiert, wenn er exakt einer Regel entspricht.
            return _cfg.AllowedApps.FirstOrDefault(a =>
                string.Equals(a.Path, req.CustomPath, StringComparison.OrdinalIgnoreCase));
        }
        return null;
    }
}
