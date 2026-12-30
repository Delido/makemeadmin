using System.Runtime.Versioning;
using RunAsAdmin.Service.Approval;
using RunAsAdmin.Service.Elevation;
using RunAsAdmin.Shared;

namespace RunAsAdmin.Service;

[SupportedOSPlatform("windows")]
public sealed class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly string _configPath;

    public Worker(ILogger<Worker> logger, IConfiguration config)
    {
        _logger = logger;
        _configPath = config["ConfigPath"]
            ?? @"C:\ProgramData\RunAsAdmin\config.json";
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        AppConfig cfg;
        try
        {
            cfg = AppConfig.Load(_configPath);
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Konfiguration konnte nicht geladen werden: {Path}", _configPath);
            return;
        }

        var log = new AuditLog(cfg.LogDirectory);

        // Ausgewählte Ereignisse nach außen melden (HA-Logbuch bzw. Add-on-Dashboard).
        using var reporter = new EventReporter(cfg);
        log.Sink = reporter.Report;

        log.Write("service.start", new { configPath = _configPath, apps = cfg.AllowedApps.Count });

        // Selbstheilung: config.json nur fuer SYSTEM und Administratoren. Bis 1.7.8 durfte sie
        // jeder Benutzer lesen und damit Token und PIN-Hash; frueher war sie auch mal fuer den
        // Dienst selbst gesperrt.
        try { if (ConfigAcl.MakePrivate(_configPath)) log.Write("config.acl_repaired", new { configPath = _configPath }); }
        catch (Exception ex) { log.Write("config.acl_repair_failed", new { error = ex.Message }); }

        // Alte Protokolldateien aufräumen (älter als 90 Tage).
        TryRotateLogs(cfg.LogDirectory, keepDays: 90, log);

        // Freigabe-Weg je nach Modus: Server-Add-on (Polling) oder HA-Webhooks (Rückkanal).
        await using IApprover approver = cfg.Mode == ApprovalMode.Server
            ? new ServerApprover(cfg.Server, log)
            : new HomeAssistantApprover(cfg.HomeAssistant, log);
        try { approver.Start(); }
        catch (Exception ex) { log.Write("service.ha_listener_failed", new { error = ex.Message }); }
        log.Write("service.approval_mode", new { mode = cfg.Mode.ToString() });

        using var timeAdmin = new TimeAdminManager(log);
        approver.OnCancel = () => timeAdmin.Revoke("notaus");   // Not-Aus per Handy

        // Missbrauch waehrend eines App-Starts melden (die Rechte sind dann schon entzogen):
        // Das Ereignis geht ueber den Audit-Sink an HA/Add-on -> Push an Papas Handy.
        timeAdmin.OnSuspiciousActivity = (name, pid, killed) =>
            log.Write("admin.suspicious_alert", new
            {
                process = name, pid, killed,
                message = $"Achtung: waehrend der kurzen Adminrechte wurde '{name}' erhoeht gestartet. Die Rechte sind entzogen" + (killed ? ", das Programm ist beendet." : "."),
            });
        var handler = new RequestHandler(cfg, log, approver, timeAdmin);
        var dataDir = Path.GetDirectoryName(_configPath)!;
        var packages = new Packages.PackageManager(new Packages.Winget(Path.Combine(dataDir, "work")).Run,
            handler.AskInstallAsync, log, dataDir) { AutoUpdate = cfg.AutoUpdatePrograms };
        var pipe = new PipeServer(cfg, log, handler, packages);
        if (cfg.AutoUpdatePrograms) _ = UpdateAtLatestAsync(packages, timeAdmin, log, stoppingToken);

        // Server-Modus: App-Entfernungen vom Dashboard an den Handler durchreichen.
        if (approver is ServerApprover sa)
            sa.OnRemoveGames = names => handler.RemoveAppsByName(names);

        // Dem Server/HA die aktuell freigegebenen Spiele melden (Dashboard-Übersicht).
        handler.ReportRegisteredGames();

        // Tray-GUI in der Benutzersitzung sicherstellen (z. B. nach Update-Neustart).
        TryEnsureTrayGui(log);

        // Einmal prüfen, ob das Kind-Konto dauerhaft Admin ist (Tool sonst wirkungslos).
        try
        {
            var u = Elevation.Elevator.GetActiveSessionUser();
            if (u is not null && !timeAdmin.IsActive && Elevation.Elevator.IsPermanentAdmin(u.Value.Sid))
                log.Write("admin.permanent_warning", new { user = u.Value.Full });
        }
        catch { }

        _logger.LogInformation("RunAsAdmin-Dienst läuft. Pipe: {Pipe}", cfg.PipeName);
        try
        {
            await pipe.RunAsync(stoppingToken);
        }
        finally
        {
            log.Write("service.stop", new { });
        }
    }

    /// <summary>
    /// Normalerweise stößt das Tray die täglichen Updates an, wenn gerade nicht gespielt wird.
    /// Meldet es sich tagelang nicht, macht es der Dienst von sich aus.
    /// </summary>
    private static async Task UpdateAtLatestAsync(Packages.PackageManager packages, TimeAdminManager timeAdmin,
        AuditLog log, CancellationToken ct)
    {
        while (true)
        {
            try { await Task.Delay(TimeSpan.FromHours(1), ct); }
            catch (OperationCanceledException) { return; }
            try
            {
                if (!timeAdmin.IsActive && packages.IsDue(Packages.PackageManager.AtLatest))
                    await Task.Run(() => packages.UpdateAll("SYSTEM", auto: true), ct);
            }
            catch (Exception ex) { log.Write("packages.auto_failed", new { error = ex.Message }); }
        }
    }

    /// <summary>Löscht Audit-Dateien, die älter als keepDays sind.</summary>
    private static void TryRotateLogs(string dir, int keepDays, AuditLog log)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            var cutoff = DateTime.Now.AddDays(-keepDays);
            foreach (var f in Directory.GetFiles(dir, "audit-*.jsonl"))
            {
                try { if (File.GetLastWriteTime(f) < cutoff) File.Delete(f); } catch { }
            }
        }
        catch (Exception ex) { log.Write("log.rotate_failed", new { error = ex.Message }); }
    }

    /// <summary>
    /// Stellt sicher, dass die Tray-GUI in der aktiven Benutzersitzung läuft.
    /// Läuft im Hintergrund MIT WIEDERHOLUNGEN: direkt nach einem Update-Neustart
    /// ist die Benutzersitzung / das Token oft noch nicht bereit und die frisch
    /// kopierte Gui.exe evtl. kurz gesperrt – ein einmaliger Versuch scheitert dann
    /// still und das Tray bleibt weg, bis sich das Kind neu anmeldet. Darum wird
    /// mehrfach mit wachsendem Abstand versucht.
    /// </summary>
    private static void TryEnsureTrayGui(AuditLog log)
    {
        // Nicht den Dienststart blockieren – in eigenem Thread mit Retries.
        new Thread(() => EnsureTrayGuiWithRetries(log)) { IsBackground = true }.Start();
    }

    private static void EnsureTrayGuiWithRetries(AuditLog log)
    {
        // GUI liegt neben dem Dienst: ...\RunAsAdmin\Gui\RunAsAdmin.Gui.exe
        var serviceDir = Path.GetDirectoryName(Environment.ProcessPath) ?? "";
        var guiExe = Path.Combine(serviceDir, "Gui", "RunAsAdmin.Gui.exe");

        // Wartezeiten (s) zwischen den Versuchen – deckt Anmeldung + Update-Robocopy ab.
        int[] delays = { 3, 4, 5, 8, 10, 15, 30 };

        // Alte/hängende GUI EINMAL vorab beenden (nach Update evtl. ohne Tray).
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("RunAsAdmin.Gui"))
        {
            try { p.Kill(); p.WaitForExit(2000); } catch { }
        }

        for (int attempt = 0; attempt < delays.Length; attempt++)
        {
            Thread.Sleep(TimeSpan.FromSeconds(delays[attempt]));

            // Läuft schon eine GUI (z. B. der Autostart-Shortcut war schneller)? Fertig.
            if (System.Diagnostics.Process.GetProcessesByName("RunAsAdmin.Gui").Length > 0)
            {
                log.Write("gui.autostart_already_running", new { attempt });
                return;
            }

            if (!File.Exists(guiExe))
            {
                // Direkt nach dem Update evtl. noch nicht fertig kopiert – weiter versuchen.
                log.Write("gui.autostart_waiting", new { reason = "exe fehlt (noch?)", attempt, guiExe });
                continue;
            }

            try
            {
                var r = new Elevation.Elevator().LaunchInUserSession(guiExe, "/tray",
                    step => log.Write("gui.autostart_step", new { attempt, step }));
                log.Write("gui.autostart", new { attempt, r.Ok, r.Detail, r.ProcessId });
                if (r.Ok) return; // geschafft
            }
            catch (Exception ex) { log.Write("gui.autostart_error", new { attempt, error = ex.Message }); }
        }

        log.Write("gui.autostart_gave_up", new { guiExe });
    }
}
