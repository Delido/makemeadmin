using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RunAsAdmin.Shared;

/// <summary>
/// Fragt Windows (WinVerifyTrust), ob die Signatur einer Datei zu ihrem INHALT passt.
/// Das Zertifikat allein sagt das nicht: es steckt auch noch in einer veränderten Datei.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Authenticode
{
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, in Guid action, ref WINTRUST_DATA data);

    public static bool ContentMatchesSignature(string path)
    {
        const uint uiNone = 2, choiceFile = 1, stateVerify = 1, stateClose = 2;
        // Die Sperrliste prüft FileVerifier über die Zertifikatskette.
        const uint noRevocation = 0x10;

        var name = Marshal.StringToCoTaskMemUni(path);
        var file = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = name,
            }, file, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = uiNone, dwUnionChoice = choiceFile, pFile = file,
                dwStateAction = stateVerify, dwProvFlags = noRevocation,
            };
            var result = WinVerifyTrust(new IntPtr(-1), GenericVerifyV2, ref data);
            data.dwStateAction = stateClose;
            _ = WinVerifyTrust(new IntPtr(-1), GenericVerifyV2, ref data);
            return result == 0;
        }
        finally
        {
            Marshal.FreeCoTaskMem(file);
            Marshal.FreeCoTaskMem(name);
        }
    }
}
