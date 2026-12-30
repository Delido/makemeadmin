using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RunAsAdmin.Service.Packages;

/// <summary>
/// Ruft winget als SYSTEM auf. Für SYSTEM gibt es den Befehl „winget" nicht, deshalb wird
/// die exe direkt aus dem Paketordner gestartet, der nur Windows selbst gehört.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class Winget(string workDir)
{
    private static readonly string Apps =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");

    /// <summary>Exitcode und Ausgabe; null, wenn es winget nicht gibt oder es zu lange braucht.</summary>
    public (int Code, string Output)? Run(IEnumerable<string> args, TimeSpan limit)
    {
        var dir = Newest("Microsoft.DesktopAppInstaller");
        if (dir is null) return null;

        var psi = new ProcessStartInfo(Path.Combine(dir, "winget.exe"))
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = PrivateWorkDir(),
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // Installer dürfen nicht dort liegen, wo das Kind sie vor dem Start austauschen kann.
        psi.Environment["TEMP"] = psi.Environment["TMP"] = workDir;
        // Diese Bibliotheken findet Windows sonst nur für angemeldete Benutzer.
        var libraries = new[] { "Microsoft.VCLibs.140.00.UWPDesktop", "Microsoft.VCLibs.140.00", "Microsoft.WindowsAppRuntime.1.8" }
            .Select(Newest).OfType<string>();
        psi.Environment["PATH"] = string.Join(';', libraries.Append(Environment.GetEnvironmentVariable("PATH")));

        using var p = Process.Start(psi);
        if (p is null) return null;
        p.StandardInput.Close();
        var output = p.StandardOutput.ReadToEndAsync();
        var errors = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(limit))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            return null;
        }
        // Ein gestartetes Programm kann die Ausgabe offen halten. Darauf warten wir nicht.
        Task.WaitAll([output, errors], TimeSpan.FromSeconds(5));
        return (p.ExitCode, output.IsCompletedSuccessfully ? output.Result : "");
    }

    private static string? Newest(string package)
    {
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        try
        {
            return Directory.GetDirectories(Apps, $"{package}_*_{arch}__8wekyb3d8bbwe")
                .MaxBy(d => Version.TryParse(Path.GetFileName(d).Split('_')[1], out var v) ? v : new Version());
        }
        catch { return null; }
    }

    private string PrivateWorkDir()
    {
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        foreach (var who in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(who, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var dir = new DirectoryInfo(workDir);
        if (!dir.Exists) dir.Create(acl); else dir.SetAccessControl(acl);
        return workDir;
    }
}

/// <summary>
/// Was winget sagt. Es redet in der Sprache von Windows, deshalb hängt hier nichts an
/// Wörtern, nur an Codes, Prüfsummen und Kennungen.
/// </summary>
public static partial class WingetText
{
    public const int NoPackage = unchecked((int)0x8A150014);
    public const int NoUpdate = unchecked((int)0x8A15002B);
    public static readonly int[] Restart = [unchecked((int)0x8A150109), unchecked((int)0x8A15010B)];

    /// <summary>Die Kennung wird Teil eines Befehls, also nichts Ungewöhnliches durchlassen.</summary>
    public static bool IsSound(string? id) => id is { Length: > 0 and < 200 } && SoundId().IsMatch(id);

    /// <summary>Prüfsumme des Installers aus „winget show". Fehlt sie, gibt es keinen passenden.</summary>
    public static string? InstallerHash(string show) =>
        Hash().Match(show) is { Success: true } m ? m.Value.ToLowerInvariant() : null;

    /// <summary>Der Name aus „Gefunden Git [Git.Git]", damit die Eltern nicht den Text des Kindes lesen.</summary>
    public static string Name(string show, string id)
    {
        var tail = $" [{id}]";
        var line = show.Split('\r', '\n').Select(l => l.Trim())
            .FirstOrDefault(l => l.EndsWith(tail, StringComparison.OrdinalIgnoreCase));
        if (line is null) return id;
        var name = line[..^tail.Length];
        var space = name.IndexOf(' ');
        return space < 0 ? name : name[(space + 1)..].Trim();
    }

    /// <summary>Kennungen und Versionen aus „winget export".</summary>
    public static Dictionary<string, string> Installed(string json)
    {
        var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json);
        foreach (var source in doc.RootElement.GetProperty("Sources").EnumerateArray())
            foreach (var p in source.GetProperty("Packages").EnumerateArray())
                all[p.GetProperty("PackageIdentifier").GetString()!] =
                    p.TryGetProperty("Version", out var v) ? v.GetString() ?? "" : "";
        return all;
    }

    /// <summary>Was sich zwischen zwei Listen geändert hat, etwa „Git.Git 2.1 → 2.2".</summary>
    public static List<string> Changes(Dictionary<string, string> before, Dictionary<string, string> after) =>
        after.Where(p => before.TryGetValue(p.Key, out var old) && old != p.Value)
            .Select(p => $"{p.Key} {before[p.Key]} → {p.Value}").Order().ToList();

    [GeneratedRegex(@"\A[\p{L}\p{N}._+][\p{L}\p{N}._+-]*\z")]
    private static partial Regex SoundId();
    [GeneratedRegex(@"\b[0-9a-fA-F]{64}\b")]
    private static partial Regex Hash();
}
