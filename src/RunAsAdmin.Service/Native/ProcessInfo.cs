using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using static RunAsAdmin.Service.Native.Win32;

namespace RunAsAdmin.Service.Native;

/// <summary>Prüft, ob ein Prozess erhöht (als Administrator) läuft.</summary>
[SupportedOSPlatform("windows")]
internal static class ProcessInfo
{
    /// <summary>Erhöht? Voller Pfad? Wessen Prozess? Was nicht zu erfahren ist, bleibt leer.</summary>
    public static (bool Elevated, string? Path, SecurityIdentifier? User) Describe(int pid)
    {
        var hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return (false, null, null);
        try
        {
            var text = new StringBuilder(1024);
            var size = text.Capacity;
            var path = QueryFullProcessImageName(hProc, 0, text, ref size) ? text.ToString() : null;
            SecurityIdentifier? user = null;
            if (OpenProcessToken(hProc, TOKEN_QUERY, out var hToken))
            {
                try { using var id = new WindowsIdentity(hToken); user = id.User; }
                catch { }
                finally { CloseHandle(hToken); }
            }
            return (IsElevated(pid), path, user);
        }
        finally { CloseHandle(hProc); }
    }

    public static bool IsElevated(int pid)
    {
        var hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return false;
        try
        {
            if (!OpenProcessToken(hProc, TOKEN_QUERY, out var hToken)) return false;
            try
            {
                var size = Marshal.SizeOf<TOKEN_ELEVATION>();
                var buf = Marshal.AllocHGlobal(size);
                try
                {
                    if (GetTokenInformation(hToken, TokenElevation, buf, size, out _))
                    {
                        var elev = Marshal.PtrToStructure<TOKEN_ELEVATION>(buf);
                        return elev.TokenIsElevated != 0;
                    }
                    return false;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { CloseHandle(hToken); }
        }
        catch { return false; }
        finally { CloseHandle(hProc); }
    }
}
