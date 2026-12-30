using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace RunAsAdmin.Shared;

/// <summary>
/// Die config.json enthält Token, Secret und PIN-Hash. DPAPI (LocalMachine) schützt sie
/// nicht vor Benutzern DIESES PCs – das kann nur die ACL. Deshalb: nur SYSTEM und
/// Administratoren, auch nicht lesend für andere. Die GUI fragt alles über die Pipe ab.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ConfigAcl
{
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>true, wenn genau SYSTEM und Administratoren Vollzugriff haben und sonst niemand etwas.</summary>
    public static bool IsPrivate(string path)
    {
        var sec = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        if (!sec.AreAccessRulesProtected) return false;
        var rules = sec.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        bool Full(SecurityIdentifier sid) => rules.Any(r => r.IdentityReference.Equals(sid)
            && r.AccessControlType == AccessControlType.Allow && r.FileSystemRights.HasFlag(FileSystemRights.FullControl));
        return Full(System) && Full(Admins)
            && rules.All(r => r.IdentityReference.Equals(System) || r.IdentityReference.Equals(Admins));
    }

    /// <summary>Stellt die ACL her, falls nötig. Gibt true zurück, wenn etwas geändert wurde.</summary>
    public static bool MakePrivate(string path)
    {
        if (IsPrivate(path)) return false;
        var sec = new FileSecurity();
        sec.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { System, Admins })
            sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(sec);
        return true;
    }
}
