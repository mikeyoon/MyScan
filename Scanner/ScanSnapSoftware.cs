using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace MyScan.Scanner;

/// <summary>
/// Finds and stops ScanSnap Manager/Home's background programs. Its monitor (PfuSsMon), ScanSnap Home
/// and its WIA restart service talk to the same scanner, and Windows doesn't stop two programs from
/// sharing it, so their traffic can interleave with a scan or make the scanner stop answering.
/// </summary>
public static class ScanSnapSoftware
{
    /// <summary>Running ScanSnap processes. <c>Service</c> ones run as Windows services and need administrator rights to stop.</summary>
    public static List<(Process Process, bool Service)> Find()
    {
        int session = Process.GetCurrentProcess().SessionId;
        var found = new List<(Process, bool)>();
        foreach (var p in Process.GetProcesses())
        {
            if (IsScanSnap(p)) found.Add((p, p.SessionId != session));
            else p.Dispose();
        }
        return found;
    }

    /// <summary>
    /// Closes the processes in this session, then (if any ScanSnap service is running) stops ScanSnap's
    /// services with one elevated PowerShell call, which shows a UAC prompt.
    /// </summary>
    /// <returns>A summary for the log.</returns>
    public static string Stop(List<(Process Process, bool Service)> found)
    {
        var closed = new List<string>();
        var failed = new List<string>();
        foreach (var (p, service) in found.Where(f => !f.Service))
        {
            try
            {
                p.Kill();
                p.WaitForExit(3000);
                closed.Add(p.ProcessName);
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException)
            {
                if (!HasExited(p)) failed.Add(p.ProcessName);
            }
        }

        string services = "";
        if (found.Any(f => f.Service))
        {
            // Stop-Service (not killing the process), so Windows doesn't restart it as a failed service.
            const string script =
                "Get-CimInstance Win32_Service -Filter \"State='Running'\" | " +
                "Where-Object { $_.PathName -match '\\\\PFU\\\\' } | " +
                "ForEach-Object { Stop-Service -Name $_.Name -Force }";
            // Full path, because it runs as administrator: a bare name could find another program first.
            var powerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe");
            try
            {
                using var ps = Process.Start(new ProcessStartInfo(powerShell,
                    "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " +
                    Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                });
                ps?.WaitForExit(30000);
                services = found.Where(f => f.Service).All(f => HasExited(f.Process))
                    ? "; stopped its service"
                    : "; its service is still running";
            }
            catch (Win32Exception)
            {
                services = "; its service is still running (administrator permission was declined)";
            }
        }

        foreach (var (p, _) in found) p.Dispose();
        var summary = closed.Count > 0 ? $"Closed ScanSnap software ({string.Join(", ", closed.Distinct())})" : "Closed no ScanSnap programs";
        if (failed.Count > 0) summary += $"; couldn't close {string.Join(", ", failed.Distinct())}";
        return summary + services + ".";
    }

    private static bool HasExited(Process p)
    {
        try { return p.HasExited; }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            // Services and elevated processes can't be opened without administrator rights; check whether it's still listed.
            try { using var again = Process.GetProcessById(p.Id); return again.ProcessName != p.ProcessName; }
            catch (ArgumentException) { return true; }
        }
    }

    private static bool IsScanSnap(Process p)
    {
        try
        {
            // ScanSnap Manager and Home install under "Program Files (x86)\PFU".
            if (p.MainModule?.FileName is { } path)
                return path.Contains(@"\PFU\", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            // Services and elevated processes can't be inspected; fall back to their names.
        }
        catch (NotSupportedException) { }

        var name = p.ProcessName;
        return name.StartsWith("PfuSs", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("ScanSnap", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("SsWia", StringComparison.Ordinal)
            || name.StartsWith("SsU", StringComparison.Ordinal) && name.Length > 3 && char.IsUpper(name[3])
            // "Ssh" + capital (SshTaskTray, SshCloudMonitor); not OpenSSH's ssh, sshd, ssh-agent.
            || name.StartsWith("Ssh", StringComparison.Ordinal) && name.Length > 3 && char.IsUpper(name[3]);
    }
}
