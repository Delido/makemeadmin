using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RunAsAdmin.Service.Elevation;

/// <summary>Ein laufender Prozess, wie ihn die Prozessliste von Windows kennt.</summary>
public readonly record struct Running(int Pid, int ParentPid, string Name);

/// <summary>
/// Meldet jeden Prozess, der startet. Normalerweise über WMI. Dessen Ereignisse fallen aber
/// auf manchen PCs aus, z. B. weil ein anderes Programm die Kernel-Ablaufverfolgung belegt.
/// Dann wird stattdessen die Prozessliste mehrmals in der Sekunde verglichen.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ProcessWatch : IDisposable
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(100);

    private readonly Action<Running> _started;
    private ManagementEventWatcher? _wmi;
    private volatile bool _stopped;

    private ProcessWatch(Action<Running> started) => _started = started;

    /// <summary>Warum WMI nicht ging. Leer, wenn es geht.</summary>
    public string? WmiError { get; private set; }

    /// <summary>Wirft nur, wenn beide Wege ausfallen.</summary>
    public static ProcessWatch Start(Action<Running> started)
    {
        var watch = new ProcessWatch(started);
        try { watch.StartWmi(); }
        catch (Exception ex)
        {
            watch.WmiError = $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}";
            watch.StartComparing();
        }
        return watch;
    }

    private void StartWmi()
    {
        var wmi = new ManagementEventWatcher(new WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace"));
        try
        {
            wmi.EventArrived += (_, e) =>
            {
                try
                {
                    int Number(string key) => Convert.ToInt32(e.NewEvent.Properties[key]?.Value ?? 0);
                    var name = e.NewEvent.Properties["ProcessName"]?.Value?.ToString() ?? "?";
                    Report(new Running(Number("ProcessID"), Number("ParentProcessID"), name));
                }
                catch { /* nie werfen */ }
            };
            wmi.Start();
            _wmi = wmi;
        }
        catch { wmi.Dispose(); throw; }
    }

    private void StartComparing()
    {
        // Die erste Liste noch hier: geht sie nicht, soll der Aufrufer das wissen.
        var before = Snapshot();
        new Thread(() =>
        {
            while (!_stopped)
            {
                Thread.Sleep(Pause);
                try
                {
                    var now = Snapshot();
                    foreach (var p in NewOnes(before, now)) Report(p);
                    before = now;
                }
                catch { /* beim nächsten Mal wieder */ }
            }
        }) { IsBackground = true, Name = "ProcessWatch", Priority = ThreadPriority.AboveNormal }.Start();
    }

    private void Report(Running p)
    {
        if (_stopped) return;
        try { _started(p); } catch { /* nie werfen */ }
    }

    /// <summary>Was neu ist, und zwar jeder erst nach dem, der ihn gestartet hat.</summary>
    public static List<Running> NewOnes(IReadOnlyCollection<Running> before, IReadOnlyCollection<Running> now)
    {
        var known = before.ToHashSet();
        var waiting = now.Where(p => !known.Contains(p)).ToList();
        var result = new List<Running>();
        while (waiting.Count > 0)
        {
            var pids = waiting.Select(p => p.Pid).ToHashSet();
            var ready = waiting.Where(p => p.ParentPid == p.Pid || !pids.Contains(p.ParentPid)).ToList();
            // Im Kreis geht nur, wenn eine Nummer neu vergeben wurde.
            if (ready.Count == 0) ready = waiting.ToList();
            result.AddRange(ready);
            waiting = waiting.Except(ready).ToList();
        }
        return result;
    }

    public static List<Running> Snapshot()
    {
        var handle = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (handle == new IntPtr(-1)) throw new System.ComponentModel.Win32Exception();
        try
        {
            var list = new List<Running>(400);
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(handle, ref entry)) throw new System.ComponentModel.Win32Exception();
            do list.Add(new Running((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, entry.szExeFile));
            while (Process32NextW(handle, ref entry));
            return list;
        }
        finally { CloseHandle(handle); }
    }

    /// <summary>Wartet nicht: der Aufrufer kann gerade in einer unserer Meldungen stecken.</summary>
    public void Dispose()
    {
        _stopped = true;
        try { _wmi?.Stop(); _wmi?.Dispose(); } catch { }
        _wmi = null;
    }

    private const uint TH32CS_SNAPPROCESS = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public UIntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
