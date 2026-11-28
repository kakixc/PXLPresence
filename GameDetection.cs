using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Pxl;

sealed class GameDetection
{
    string[] epicLocations = [];
    DateTime nextIndex;
    Dictionary<uint, string?> paths = [];
    readonly HashSet<string> known = new(StringComparer.OrdinalIgnoreCase)
    {
        "cs2", "valorant-win64-shipping", "dota2", "eldenring", "fortniteclient-win64-shipping",
        "minecraft.windows", "rocketleague", "robloxplayerbeta", "gta5", "rdr2", "league of legends"
    };

    public bool IsGame(uint id, string? name, string exceptions)
    {
        if (string.IsNullOrWhiteSpace(name) || IsOtherProcess(name)) return false;
        if (known.Contains(name) || Extra(exceptions).Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
        if (!paths.TryGetValue(id, out var path)) paths[id] = path = ImagePath(id);
        return MatchesLibrary(path, epicLocations);
    }

    public bool Running(string exceptions)
    {
        RefreshLocations();
        paths = [];
        var processes = Process.GetProcesses();
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (IsGame((uint)process.Id, process.ProcessName, exceptions)) return true;
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            return false;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    public void RefreshLocations()
    {
        if (DateTime.UtcNow < nextIndex) return;
        nextIndex = DateTime.UtcNow.AddMinutes(2);
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(folder)) return;
        var found = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.item"))
            {
                try
                {
                    using var manifest = JsonDocument.Parse(File.ReadAllBytes(file));
                    if (manifest.RootElement.Text("InstallLocation") is string path && Path.IsPathFullyQualified(path))
                        found.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
            }
            epicLocations = [.. found];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static bool MatchesLibrary(string? path, string[] epic)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var portable = path.Replace('/', '\\');
        if (epic.Any(directory => portable.StartsWith(directory, StringComparison.OrdinalIgnoreCase))) return true;
        if (LibraryFolder(portable, @"\steamapps\common\") is string steam)
            return !steam.Equals("Steamworks Shared", StringComparison.OrdinalIgnoreCase)
                && !steam.Equals("wallpaper_engine", StringComparison.OrdinalIgnoreCase)
                && !steam.Equals("SteamVR", StringComparison.OrdinalIgnoreCase);
        if (LibraryFolder(portable, @"\Epic Games\") is string epicFolder)
            return !epicFolder.Equals("Launcher", StringComparison.OrdinalIgnoreCase)
                && !epicFolder.Equals("Epic Online Services", StringComparison.OrdinalIgnoreCase)
                && !epicFolder.StartsWith("UE_", StringComparison.OrdinalIgnoreCase);
        return LibraryFolder(portable, @"\GOG Galaxy\Games\") is not null ||
            (LibraryFolder(portable, @"\XboxGames\") is not null && portable.Contains(@"\Content\", StringComparison.OrdinalIgnoreCase));
    }

    static string? LibraryFolder(string path, string marker)
    {
        int start = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        start += marker.Length;
        int end = path.IndexOf('\\', start);
        return end > start ? path[start..end] : null;
    }

    static bool IsOtherProcess(string name) =>
        name.Contains("crash", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("EasyAntiCheat", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("EpicGamesLauncher", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("BootstrapPackagedGame", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("GameOverlayUI", StringComparison.OrdinalIgnoreCase);

    static string[] Extra(string names) => names.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    static string? ImagePath(uint pid)
    {
        var process = OpenProcess(0x1000, false, pid);
        if (process == IntPtr.Zero) return null;
        try
        {
            var path = new StringBuilder(2048);
            int size = path.Capacity;
            return QueryFullProcessImageName(process, 0, path, ref size) ? path.ToString() : null;
        }
        finally { CloseHandle(process); }
    }

    [DllImport("kernel32")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr handle);
}
