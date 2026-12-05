using System.IO;
using Microsoft.Win32;

namespace Bytehawk.Launcher.Services;

/// <summary>
/// When programs were last opened according to Windows itself (Explorer's UserAssist history): opens from the
/// Start menu, the taskbar, desktop shortcuts and double-clicks in File Explorer, not just from the launcher.
/// Used by the "Last opened" sort. Read-only, per user (HKCU), nothing is sent anywhere.
/// </summary>
public static class OpenHistory
{
    private const string UserAssistKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist";

    private static Dictionary<string, DateTime>? _cache;
    private static DateTime _cachedAt;

    /// <summary>Forget the cached history so the next sort reads it again (the window became active, say).</summary>
    public static void Invalidate() => _cache = null;

    /// <summary>Program or shortcut path (or Store app ID) → when it was last opened.</summary>
    public static IReadOnlyDictionary<string, DateTime> Snapshot()
    {
        if (_cache == null || (DateTime.Now - _cachedAt).TotalSeconds > 30)
        {
            _cache = Read();
            _cachedAt = DateTime.Now;
        }
        return _cache;
    }

    /// <summary>
    /// Last time Windows saw <paramref name="path"/> opened, directly or through a shortcut (Start menu, taskbar pin,
    /// desktop) named one of <paramref name="shortcutNames"/>.
    /// </summary>
    public static DateTime? ForProgram(string? path, params string?[] shortcutNames)
    {
        var map = Snapshot();
        DateTime? best = null;
        void Take(DateTime t) { if (best == null || t > best) best = t; }

        if (!string.IsNullOrEmpty(path) && map.TryGetValue(path, out var direct)) Take(direct);
        var names = shortcutNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()).ToList();
        if (names.Count > 0)
            foreach (var (p, when) in map)
                if (p.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                    && names.Any(n => Path.GetFileNameWithoutExtension(p).Equals(n, StringComparison.OrdinalIgnoreCase)))
                    Take(when);
        return best;
    }

    /// <summary>Store apps are recorded by their app ID (AUMID, e.g. Microsoft.WindowsCalculator_8wekyb3d8bbwe!App).</summary>
    public static DateTime? ForStoreApp(string? appId) =>
        !string.IsNullOrEmpty(appId) && Snapshot().TryGetValue(appId, out var t) ? t : null;

    /// <summary>Reads every UserAssist entry. Value names are ROT13 paths; the data (72 bytes on Windows 7+) has the last run time at offset 60.</summary>
    public static Dictionary<string, DateTime> Read()
    {
        var map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var ua = Registry.CurrentUser.OpenSubKey(UserAssistKey);
            if (ua == null) return map;
            foreach (var guid in ua.GetSubKeyNames())
            {
                using var count = ua.OpenSubKey(guid + @"\Count");
                if (count == null) continue;
                foreach (var name in count.GetValueNames())
                {
                    if (count.GetValue(name) is not byte[] data || data.Length < 68) continue;
                    var ft = BitConverter.ToInt64(data, 60);
                    if (ft <= 0) continue;
                    DateTime when;
                    try { when = DateTime.FromFileTime(ft); } catch { continue; }
                    if (when.Year < 2000 || when > DateTime.Now.AddDays(1)) continue;
                    var path = ExpandKnownFolder(Rot13(name));
                    if (!map.TryGetValue(path, out var old) || when > old) map[path] = when;
                }
            }
        }
        catch { /* no history, or not readable: the launcher's own record still works */ }
        return map;
    }

    public static string Rot13(string s) => new(s.Select(c =>
        c is >= 'a' and <= 'z' ? (char)('a' + (c - 'a' + 13) % 26) :
        c is >= 'A' and <= 'Z' ? (char)('A' + (c - 'A' + 13) % 26) : c).ToArray());

    // Paths are stored relative to Windows "known folders", e.g. {F1B32785-…}\Programs\App\App.exe.
    private static readonly (string Guid, Func<string> Folder)[] KnownFolders =
    {
        ("{F1B32785-6FBA-4FCF-9D55-7B8E7F157091}", () => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
        ("{3EB685DB-65F9-4CF6-A03A-E3EF65729F3D}", () => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)),
        ("{6D809377-6AF0-444B-8957-A3773F02200E}", () => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)),
        ("{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}", () => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)),
        ("{905E63B6-C1BF-494E-B29C-65B732D3D21A}", () => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)),
        ("{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}", () => Environment.GetFolderPath(Environment.SpecialFolder.System)),
        ("{D65231B0-B2F1-4857-A4CE-A8E7C6EA7D27}", () => Environment.GetFolderPath(Environment.SpecialFolder.SystemX86)),
        ("{F38BF404-1D43-42F2-9305-67DE0B28FC23}", () => Environment.GetFolderPath(Environment.SpecialFolder.Windows)),
        ("{A77F5D77-2E2B-44C3-A6A2-ABA601054A51}", () => Environment.GetFolderPath(Environment.SpecialFolder.Programs)),
        ("{0139D44E-6AFE-49F2-8690-3DAFCAE6FFB8}", () => Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)),
        ("{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}", () => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
        ("{C4AA340D-F20F-4863-AFEF-F87EF2E6BA25}", () => Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)),
        ("{5E6C858F-0E22-4760-9AFE-EA3317B67173}", () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
        ("{374DE290-123F-4565-9164-39C4925E467B}", () => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")),
    };

    public static string ExpandKnownFolder(string path)
    {
        // "{" + 36-character GUID + "}" = 38 characters, then a backslash.
        if (path.Length > 39 && path[0] == '{' && path[37] == '}' && path[38] == '\\')
            foreach (var (guid, folder) in KnownFolders)
                if (path.StartsWith(guid, StringComparison.OrdinalIgnoreCase))
                    return Path.Combine(folder(), path[39..]);
        return path;
    }
}
