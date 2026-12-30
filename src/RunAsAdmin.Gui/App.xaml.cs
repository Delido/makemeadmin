using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Windows;
using WinForms = System.Windows.Forms;

namespace RunAsAdmin.Gui;

public partial class App : System.Windows.Application
{
    private WinForms.NotifyIcon? _tray;
    private MainWindow? _window;

    private void App_Startup(object sender, StartupEventArgs e)
    {
        // Fehler sichtbar machen: unbehandelte Ausnahmen als Meldung zeigen, statt
        // dass die GUI still abstürzt/einfriert. So sieht man beim Testen die Ursache.
        DispatcherUnhandledException += (_, ex) =>
        {
            System.Windows.MessageBox.Show(
                ex.Exception.ToString(), "RunAsAdmin – Fehler",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            ex.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
        {
            try
            {
                System.Windows.MessageBox.Show(
                    (ex.ExceptionObject as Exception)?.ToString() ?? "Unbekannter Fehler",
                    "RunAsAdmin – schwerer Fehler",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            }
            catch { }
        };

        // Rechtsklick-Modus: "RunAsAdmin.Gui.exe --request <pfad>" -> nur den
        // Anfrage-Dialog zeigen, kein Tray, kein Hauptfenster.
        var reqIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--request", StringComparison.OrdinalIgnoreCase));
        if (reqIdx >= 0 && reqIdx + 1 < e.Args.Length)
        {
            var path = e.Args[reqIdx + 1];
            var dlg = new RequestWindow(path);
            dlg.Closed += (_, _) => Shutdown();
            dlg.Show();
            return;
        }

        _window = new MainWindow();
        _window.Closing += Window_Closing;

        _tray = new WinForms.NotifyIcon
        {
            Text = "RunAsAdmin – keine Adminrechte aktiv",
            Icon = LoadIcon(active: false),
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowWindow();

        var menu = new WinForms.ContextMenuStrip();
        var gamesMenu = new WinForms.ToolStripMenuItem("Apps starten");
        menu.Items.Add(gamesMenu);
        menu.Items.Add("Fenster öffnen…", null, (_, _) => ShowWindow());
        menu.Items.Add("Einstellungen (Eltern)…", null, (_, _) => ShowSettings());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Beenden", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;

        // Spiele-Untermenü beim Öffnen frisch mit den freigegebenen Spielen füllen.
        menu.Opening += async (_, _) => await FillGamesMenuAsync(gamesMenu);

        // Admin-Status regelmäßig abfragen und Tray-Icon/Tooltip anpassen.
        StartStatusPolling();

        // Stündlich im Hintergrund nach Updates suchen und still einspielen.
        StartAutoUpdate();
        StartProgramUpdates();

        // Beim Start: nur ins Tray, wenn mit /tray gestartet (z. B. Autostart),
        // sonst Fenster direkt zeigen.
        if (!e.Args.Contains("/tray"))
            ShowWindow();
    }

    /// <summary>Füllt das Tray-Untermenü mit den dauerhaft freigegebenen Spielen.</summary>
    private static async Task FillGamesMenuAsync(WinForms.ToolStripMenuItem gamesMenu)
    {
        gamesMenu.DropDownItems.Clear();
        RunAsAdmin.Shared.AppListResponse list;
        try { list = await RunAsAdmin.Shared.PipeClient.ListAppsAsync(); }
        catch
        {
            gamesMenu.DropDownItems.Add(new WinForms.ToolStripMenuItem("Dienst nicht erreichbar") { Enabled = false });
            return;
        }

        var games = list.Apps.Where(a => a.AutoApprove && !string.IsNullOrWhiteSpace(a.Path)).ToList();
        if (games.Count == 0)
        {
            gamesMenu.DropDownItems.Add(new WinForms.ToolStripMenuItem("Noch keine Spiele freigegeben") { Enabled = false });
            return;
        }

        foreach (var g in games)
        {
            var icon = g.Category switch
            {
                RunAsAdmin.Shared.AppCategory.Spiel => "🎮 ",
                RunAsAdmin.Shared.AppCategory.Tool => "🛠️ ",
                _ => "📦 ",
            };
            var item = new WinForms.ToolStripMenuItem(icon + g.Name) { Enabled = g.Available };
            var path = g.Path;
            item.Click += async (_, _) => { await LaunchViaServiceAndStartAsync(path); };
            gamesMenu.DropDownItems.Add(item);
        }
    }

    /// <summary>
    /// Fordert beim Dienst eine freigegebene App an (kurz-Admin) und startet sie dann
    /// SELBST in der sichtbaren Sitzung (Decision="GameClientLaunch"). Gemeinsamer
    /// Weg für Tray und GUI – umgeht die Session-0-Unsichtbarkeit.
    /// </summary>
    public static async Task<(bool Ok, string Message)> LaunchViaServiceAndStartAsync(string path)
    {
        try
        {
            var resp = await RunAsAdmin.Shared.PipeClient.LaunchGameAsync(path);
            if (resp.State != RunAsAdmin.Shared.RequestState.Approved)
                return (false, resp.Message);

            if (resp.Decision == "GameClientLaunch" && !string.IsNullOrEmpty(resp.LaunchPath))
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = resp.LaunchPath,
                    Arguments = resp.LaunchArgs ?? "",
                    WorkingDirectory = System.IO.Path.GetDirectoryName(resp.LaunchPath) ?? "",
                    UseShellExecute = true,
                };
                System.Diagnostics.Process.Start(psi);
            }
            return (true, resp.Message);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private System.Windows.Threading.DispatcherTimer? _statusTimer;
    private bool _lastActive;

    private void StartStatusPolling()
    {
        _statusTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        _statusTimer.Tick += async (_, _) =>
        {
            bool active = false;
            try { active = (await RunAsAdmin.Shared.PipeClient.TimeStatusAsync()).Active; } catch { }
            if (active != _lastActive && _tray is not null)
            {
                _lastActive = active;
                _tray.Icon = LoadIcon(active);
                _tray.Text = active
                    ? "RunAsAdmin – ADMINRECHTE AKTIV"
                    : "RunAsAdmin – keine Adminrechte aktiv";
            }
        };
        _statusTimer.Start();
    }

    private System.Windows.Threading.DispatcherTimer? _updateTimer;

    private void StartAutoUpdate()
    {
        // Erste Prüfung nach 2 Minuten (nach dem Start), danach 1x täglich.
        _updateTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(2),
        };
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer!.Interval = TimeSpan.FromHours(24); // ab jetzt 1x täglich
            await CheckAndApplyUpdateAsync();
        };
        _updateTimer.Start();
    }

    private System.Windows.Threading.DispatcherTimer? _programsTimer;

    /// <summary>
    /// Programme einmal am Tag aktualisieren, aber nicht mitten im Spiel. Ob es schon wieder
    /// so weit ist, weiß der Dienst.
    /// </summary>
    private void StartProgramUpdates()
    {
        _programsTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
        _programsTimer.Tick += async (_, _) =>
        {
            if (SHQueryUserNotificationState(out var state) != 0 || state is 2 or 3 or 4) return; // Vollbild
            _programsTimer!.Stop();
            try
            {
                if (!(await RunAsAdmin.Shared.PipeClient.TimeStatusAsync()).Active)
                    await RunAsAdmin.Shared.PipeClient.UpdatePackagesAsync(auto: true);
            }
            catch { }
            _programsTimer.Interval = TimeSpan.FromHours(1);
            _programsTimer.Start();
        };
        _programsTimer.Start();
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    private async Task CheckAndApplyUpdateAsync()
    {
        try
        {
            var current = System.Reflection.Assembly.GetExecutingAssembly()
                .GetName().Version?.ToString(3) ?? "1.0.0";
            var info = await RunAsAdmin.Shared.Updater.CheckAsync(current);
            if (!info.Available) return;

            // Keine Updates während einer aktiven Admin-Zeit (Dienst-Neustart vermeiden).
            try { if ((await RunAsAdmin.Shared.PipeClient.TimeStatusAsync()).Active) return; } catch { }

            // Der DIENST lädt + prüft + spielt selbst ein (sicher, kein Client-ZIP).
            await RunAsAdmin.Shared.PipeClient.ApplyUpdateAsync();
        }
        catch { /* still – nächste Stunde erneut */ }
    }

    private void ShowSettings()
    {
        var w = new SettingsWindow();
        w.Show();
        w.Activate();
    }

    private void ShowWindow()
    {
        if (_window is null) return;
        _window.Show();
        _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    // Schließen (X) blendet nur aus, App bleibt im Tray.
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_window is { IsExiting: false })
        {
            e.Cancel = true;
            _window.Hide();
        }
    }

    private void ExitApp()
    {
        if (_window is not null) _window.IsExiting = true;
        if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); }
        Shutdown();
    }

    private static Icon LoadIcon(bool active)
    {
        // Aktiv: rotes Warnschild (Adminrechte an). Inaktiv: normales app.ico.
        try
        {
            if (active) return BuildStatusIcon(System.Drawing.Color.FromArgb(220, 60, 50));
            var path = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(path)) return new Icon(path);
            return BuildStatusIcon(System.Drawing.Color.FromArgb(42, 91, 215));
        }
        catch { return SystemIcons.Shield; }
    }

    /// <summary>Zeichnet ein einfaches rundes Schild-Icon in der gewünschten Farbe.</summary>
    private static Icon BuildStatusIcon(System.Drawing.Color color)
    {
        using var bmp = new System.Drawing.Bitmap(32, 32);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(System.Drawing.Color.Transparent);
        using var brush = new System.Drawing.SolidBrush(color);
        g.FillEllipse(brush, 2, 2, 28, 28);
        using var pen = new System.Drawing.Pen(System.Drawing.Color.White, 3)
        { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round };
        g.DrawLines(pen, new[]
        {
            new System.Drawing.Point(10, 17), new System.Drawing.Point(14, 22), new System.Drawing.Point(23, 11),
        });
        return Icon.FromHandle(bmp.GetHicon());
    }
}
