using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Principal;
using RunAsAdmin.Service.Elevation;
using Xunit;

namespace RunAsAdmin.Tests;

public sealed class ProcessWatchTests
{
    [Fact]
    public void WhoStartedSomethingIsReportedFirst()
    {
        Running old = new(4, 0, "System"), app = new(30, 4, "app.exe"), child = new(20, 30, "child.exe"), grandchild = new(10, 20, "grandchild.exe");
        Assert.Equal([app, child, grandchild], ProcessWatch.NewOnes([old], [grandchild, child, old, app]));
        // Dieselbe Nummer, aber ein anderes Programm.
        Assert.Equal([new Running(4, 30, "new.exe")], ProcessWatch.NewOnes([old], [new Running(4, 30, "new.exe")]));
        // Neu vergebene Nummern können im Kreis zeigen.
        Assert.Equal(2, ProcessWatch.NewOnes([], [new Running(1, 2, "a"), new Running(2, 1, "b")]).Count);
    }

    /// <summary>Ohne Adminrechte verweigert WMI die Ereignisse, also ist das der Ersatzweg.</summary>
    [Fact]
    public void SeesProgramsEvenWithoutWmi()
    {
        var seen = new ConcurrentBag<Running>();
        using var watch = ProcessWatch.Start(seen.Add);
        using var me = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator)) Assert.NotNull(watch.WmiError);

        using var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
        p.WaitForExit();
        Assert.Contains(seen, r => r.Pid == p.Id && r.ParentPid == Environment.ProcessId && r.Name.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(seen, r => r.ParentPid == p.Id && r.Name.Equals("ping.exe", StringComparison.OrdinalIgnoreCase));

        watch.Dispose();
        var count = seen.Count;
        using var q = Process.Start(new ProcessStartInfo("ping.exe", "-n 2 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
        q.WaitForExit();
        Assert.Equal(count, seen.Count);
    }

    [Fact]
    public void LookingIsCheap()
    {
        ProcessWatch.Snapshot();
        var t = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++) Assert.NotEmpty(ProcessWatch.Snapshot());
        Assert.True(t.ElapsedMilliseconds < 20 * 50, $"{t.ElapsedMilliseconds / 20} ms");
    }
}
