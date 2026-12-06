using System.Diagnostics;

namespace PhoneBox.Agent;

public sealed partial class ObsMonitor
{
    /// <summary>Starts OBS Studio. Replaced in tests; returns an error text, or null when OBS was started (or is already running).</summary>
    internal Func<string?> Launcher { get; set; } = LaunchObs;

    /// <summary>The widget's "Open OBS" button: only when a visible OBS widget allows it, and never a second copy.</summary>
    private string? Launch()
    {
        if (!config.Get().Widgets(enabledPagesOnly: true).Any(w => (w.Type == "obs" || w.Type.StartsWith("obs-")) && w.Bool("launch") == true))
            return "opening OBS is turned off in the widget's settings";
        if (_snap.Connected) return null;
        var error = Launcher();
        if (error is null) log.LogInformation("obs: opened OBS Studio");
        return error;
    }

    /// <summary>True while an OBS Studio process exists (the WebSocket server may still be starting).</summary>
    internal static bool IsRunning() =>
        OperatingSystem.IsMacOS() ? Process.GetProcessesByName("OBS").Length > 0
        : Process.GetProcessesByName("obs64").Length > 0 || Process.GetProcessesByName("obs").Length > 0;

    private static string? LaunchObs()
    {
        try
        {
            // already open: never a second copy; the monitor connects on its next try (every 5 seconds)
            if (IsRunning()) return "OBS is already open; if it stays disconnected, turn on Tools › WebSocket Server Settings in OBS";
            var start = BuildStartInfo();
            if (start is null) return "OBS Studio was not found on this computer";
            using var _ = Process.Start(start);
            return null;
        }
        catch (Exception ex) { return "could not open OBS: " + ex.Message; }
    }

    private static ProcessStartInfo? BuildStartInfo()
    {
        if (OperatingSystem.IsWindows())
        {
            var exe = WindowsInstall();
            // OBS looks for its data files relative to the working directory, so it has to start in its own bin folder.
            return exe is null ? null : new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = false };
        }
        if (OperatingSystem.IsMacOS())
        {
            if (!Directory.Exists("/Applications/OBS.app")) return null;
            var mac = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
            mac.ArgumentList.Add("-a");
            mac.ArgumentList.Add("/Applications/OBS.app");
            return mac;
        }
        var path = OnPath("obs");
        if (path is not null) return new ProcessStartInfo(path) { UseShellExecute = false };
        var flatpak = OnPath("flatpak");
        if (flatpak is null) return null;
        var fp = new ProcessStartInfo(flatpak) { UseShellExecute = false };
        foreach (var a in new[] { "run", "com.obsproject.Studio" }) fp.ArgumentList.Add(a);
        return Directory.Exists("/var/lib/flatpak/app/com.obsproject.Studio") || Directory.Exists(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local/share/flatpak/app/com.obsproject.Studio")) ? fp : null;
    }

    private static string? WindowsInstall()
    {
        var roots = new List<string>();
        foreach (var f in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            roots.Add(Path.Combine(Environment.GetFolderPath(f), "obs-studio"));
        roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "obs-studio"));
        if (OperatingSystem.IsWindows())
        {
            // the installer records its folder here, which covers a custom install location
            foreach (var hive in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
            {
                try { if (hive.OpenSubKey(@"SOFTWARE\OBS Studio")?.GetValue(null) is string dir && dir.Length > 0) roots.Insert(0, dir); } catch { }
            }
        }
        foreach (var root in roots)
        {
            var exe = Path.Combine(root, "bin", "64bit", "obs64.exe");
            if (File.Exists(exe)) return exe;
        }
        return null;
    }

    private static string? OnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
}
