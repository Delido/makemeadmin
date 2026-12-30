namespace RunAsAdmin.Service.Elevation;

/// <summary>Was ein neuer Prozess im Admin-Fenster eines App-Starts bedeutet.</summary>
public enum Verdict
{
    /// <summary>Geht uns nichts an: nicht erhöht oder nicht vom Kind.</summary>
    Ignore,
    /// <summary>Die freigegebene App läuft jetzt erhöht – das Fenster kann zu.</summary>
    AppRunning,
    /// <summary>Von der App gestartet, z. B. ihr Anti-Cheat.</summary>
    FromApp,
    /// <summary>Etwas anderes läuft erhöht.</summary>
    Foreign,
    /// <summary>Etwas anderes läuft erhöht, und damit lässt sich der PC umbauen.</summary>
    Dangerous,
}

/// <summary>
/// Beurteilt Prozessstarts, während das Kind für den Start einer App kurz Administrator
/// ist. Die App zählt nur mit ihrem vollen Pfad (eine umbenannte Kopie nicht), und mit ihr
/// alles, was sie selbst startet. Reine Logik, ohne Windows.
/// </summary>
public sealed class LaunchGuard
{
    private static readonly HashSet<string> DangerousExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "regedit.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "powershell_ise.exe",
        "mmc.exe", "taskmgr.exe", "net.exe", "net1.exe", "netplwiz.exe",
        "control.exe", "wscript.exe", "cscript.exe", "mshta.exe", "reg.exe", "sc.exe",
        "schtasks.exe", "bcdedit.exe", "cmdkey.exe", "runas.exe", "psexec.exe", "psexec64.exe",
        "rundll32.exe", "msiexec.exe", "wt.exe", "WindowsTerminal.exe",
    };

    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _app = new();

    /// <summary>Noch eine freigegebene App, die in diesem Fenster starten darf.</summary>
    public void Expect(string appPath) => _paths.Add(Path.GetFullPath(appPath));

    public static bool IsDangerous(string name) => DangerousExes.Contains(name);

    public Verdict Judge(int pid, int parentPid, string name, string? path, bool elevated, bool byChild)
    {
        var isApp = path is not null && _paths.Contains(path);
        // Auch nicht erhöht merken: manche Starter fordern die Rechte erst für ihr Unterprogramm an.
        var fromApp = _app.Contains(parentPid);
        if (isApp || fromApp) _app.Add(pid);
        if (!elevated || !byChild) return Verdict.Ignore;
        if (isApp) return Verdict.AppRunning;
        if (fromApp) return Verdict.FromApp;
        return IsDangerous(name) ? Verdict.Dangerous : Verdict.Foreign;
    }
}
