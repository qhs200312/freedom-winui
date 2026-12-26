using Microsoft.Win32;

namespace ServiceLib.Services.Privacy;

public sealed record UdpProtectionTargets(IReadOnlyList<string> Paths, IReadOnlyList<string> UnresolvedNames);

public static class UdpProtectionApplications
{
    public static UdpProtectionTargets Resolve(IEnumerable<string> names)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unresolved = new List<string>();
        foreach (var name in names)
        {
            var count = paths.Count;
            void Add(string? path)
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                path = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
                if (IsAllowedPath(name, path)) paths.Add(Path.GetFullPath(path));
            }

            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(name)))
            {
                using (process)
                {
                    try { Add(process.MainModule?.FileName); }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                    { Logging.SaveLog($"UDP protection could not resolve {name}", ex); }
                }
            }
            if (OperatingSystem.IsWindows())
            {
                foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var key = root.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{name}");
                    Add(key?.GetValue(null) as string);
                }
            }
            foreach (var root in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            }.Where(root => !string.IsNullOrEmpty(root)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (name.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase)) Add(Path.Combine(root, "Google", "Chrome", "Application", name));
                if (name.Equals("msedge.exe", StringComparison.OrdinalIgnoreCase)) Add(Path.Combine(root, "Microsoft", "Edge", "Application", name));
                if (name.Equals("firefox.exe", StringComparison.OrdinalIgnoreCase)) Add(Path.Combine(root, "Mozilla Firefox", name));
                if (name.Equals("Discord.exe", StringComparison.OrdinalIgnoreCase))
                {
                    var discord = Path.Combine(root, "Discord");
                    if (Directory.Exists(discord))
                        foreach (var version in Directory.EnumerateDirectories(discord, "app-*").Take(32))
                            Add(Path.Combine(version, name));
                }
            }
            if (paths.Count == count) unresolved.Add(name);
        }
        return new(paths.ToArray(), unresolved);
    }

    public static bool IsAllowedPath(string name, string path) =>
        Path.IsPathFullyQualified(path)
        && Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase)
        && !UdpInterceptionConfig.ExcludedApplications.Contains(name, StringComparer.OrdinalIgnoreCase)
        && File.Exists(path);
}
