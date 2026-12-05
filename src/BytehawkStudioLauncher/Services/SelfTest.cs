using System.IO;
using System.Text;
using Bytehawk.Launcher.Models;
using Bytehawk.Launcher.Views;

namespace Bytehawk.Launcher.Services;

/// <summary>
/// Headless checks run by CI (<c>BytehawkStudioLauncher.exe --self-test result.txt</c>).
/// Exercises the real code paths against the real GuardHawk release on GitHub: latest-tag lookup, API,
/// asset matching, download with progress and checksum, silent Inno Setup install, zip install, finding the
/// program, uninstall — plus URL validation and JSON storage. Never touches the user's data folder.
/// Exit code = number of failed checks.
/// </summary>
public static class SelfTest
{
    private const string AppRepo = "adamglassner/guardrailehs";

    public static async Task<int> RunAsync(string outputFile)
    {
        var sb = new StringBuilder();
        int failed = 0;
        void Check(string name, bool ok, string detail = "")
        {
            if (!ok) failed++;
            sb.AppendLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? "  — " + detail : "")}");
        }
        void Warn(string name, bool ok, string detail = "") =>
            sb.AppendLine($"{(ok ? "PASS" : "WARN")}  {name}{(detail.Length > 0 ? "  — " + detail : "")}");
        // Reported but never fails the run (e.g. GitHub's raw-file CDN can lag a few minutes behind a push).
        void Info(string name, bool ok, string detail = "") =>
            sb.AppendLine($"{(ok ? "PASS" : "INFO")}  {name}{(detail.Length > 0 ? "  — " + detail : "")}");

        sb.AppendLine($"Bytehawk Studio Launcher {App.VersionText} self-test {DateTime.Now:u}");
        var temp = Path.Combine(Path.GetTempPath(), "bytehawk-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(temp);
        try
        {
            // ---- pure logic ----
            Check("Version is set", !string.IsNullOrWhiteSpace(App.VersionText), App.VersionText);
            Check("Parse repo URL", GitHubService.TryParseRepo("https://github.com/owner/repo.git", out var r1) && r1 == "owner/repo", r1);
            Check("Parse repo /releases URL", GitHubService.TryParseRepo("github.com/owner/repo/releases", out var r2) && r2 == "owner/repo", r2);
            Check("Parse owner/repo", GitHubService.TryParseRepo("owner/repo", out var r3) && r3 == "owner/repo", r3);
            Check("Reject non-repo text", !GitHubService.TryParseRepo("hello world", out _));
            Check("Version compare v1.3.0 > 1.2.0", GitHubService.CompareVersions("v1.3.0", "1.2.0") > 0);
            Check("Version compare 1.10 > 1.9", GitHubService.CompareVersions("1.10", "1.9") > 0);

            // ---- sort orders (Name / Last used / Last updated) ----
            {
                var now = DateTime.Now;
                var items = new (string N, DateTime? U, DateTime? D)[] { ("Charlie", now.AddDays(-1), now.AddDays(-30)), ("alpha", null, now), ("Bravo", now, null) };
                string Order(string mode) => string.Join(",", items.Order(Comparer<(string N, DateTime? U, DateTime? D)>.Create((a, b) =>
                    SortModes.Compare(mode, a.N, a.U, a.D, b.N, b.U, b.D))).Select(i => i.N));
                Check("Sort by name (A–Z, ignoring case)", Order(SortModes.Name) == "alpha,Bravo,Charlie", Order(SortModes.Name));
                Check("Sort by last opened (newest first, never used last)", Order(SortModes.LastUsed) == "Bravo,Charlie,alpha", Order(SortModes.LastUsed));

                // "Last opened" also reads Windows' own open history (UserAssist): write a test entry and read it back.
                const string testKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist\{BYTEHAWK-SELFTEST}\Count";
                try
                {
                    var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BytehawkSelfTest", "SortTest.exe");
                    var stored = "{F1B32785-6FBA-4FCF-9D55-7B8E7F157091}\\BytehawkSelfTest\\SortTest.exe";
                    var when = new DateTime(2026, 6, 1, 14, 30, 0, DateTimeKind.Local);
                    byte[] Data(DateTime t) { var d = new byte[72]; BitConverter.GetBytes(t.ToFileTime()).CopyTo(d, 60); return d; }
                    using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(testKey))
                    {
                        k.SetValue(OpenHistory.Rot13(stored), Data(when), Microsoft.Win32.RegistryValueKind.Binary);
                        k.SetValue(OpenHistory.Rot13(@"C:\Somewhere\Sort Test App.lnk"), Data(when.AddHours(2)), Microsoft.Win32.RegistryValueKind.Binary);
                    }
                    OpenHistory.Invalidate();
                    var direct = OpenHistory.ForProgram(exe);
                    Check("Last opened: reads Windows' open history (known-folder path)", direct == when, direct?.ToString("g") ?? "not found");
                    var viaShortcut = OpenHistory.ForProgram(exe, "Sort Test App");
                    Check("Last opened: counts opens from a Start menu/taskbar shortcut", viaShortcut == when.AddHours(2), viaShortcut?.ToString("g") ?? "not found");
                    Info("Windows open history entries on this machine", true, OpenHistory.Read().Count.ToString());
                }
                finally
                {
                    Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist\{BYTEHAWK-SELFTEST}", throwOnMissingSubKey: false);
                    OpenHistory.Invalidate();
                }
                Check("Sort by last updated (newest first, unknown last)", Order(SortModes.LastUpdated) == "alpha,Charlie,Bravo", Order(SortModes.LastUpdated));
                Check("Unknown sort setting falls back to name", SortModes.Normalize("Whatever") == SortModes.Name && SortModes.Normalize(null) == SortModes.Name);
            }
            Check("Version compare v1.0.0 == 1.0.0", GitHubService.CompareVersions("v1.0.0", "1.0.0") == 0);
            Check("URL without scheme gets https://", WebAppDialog.NormalizeUrl("example.com", out _) == "https://example.com/");
            Check("URL with path kept", WebAppDialog.NormalizeUrl("http://example.com/app?x=1", out _) == "http://example.com/app?x=1");
            Check("URL localhost:3000 accepted", WebAppDialog.NormalizeUrl("localhost:3000", out _) == "https://localhost:3000/");
            Check("Invalid URL rejected", WebAppDialog.NormalizeUrl("not a url", out var e1) == null && e1.Length > 0, e1);
            Check("Host without dot rejected", WebAppDialog.NormalizeUrl("foo", out _) == null);
            var assets = new List<ReleaseAsset>
            {
                new() { Name = "app-1.0-arm64.exe" }, new() { Name = "app-1.0-x64.exe" }, new() { Name = "app-1.0.zip" },
            };
            Check("Asset pattern with exclude", GitHubService.MatchAsset(assets, "*.exe;!*arm64*")?.Name == "app-1.0-x64.exe");
            Check("Asset pattern zip", GitHubService.MatchAsset(assets, "*.zip")?.Name == "app-1.0.zip");
            Check("Asset pattern no match", GitHubService.MatchAsset(assets, "*.msi") == null);

            // ---- JSON storage round trip ----
            var jsonPath = Path.Combine(temp, "library.json");
            JsonStore.Save(jsonPath, new List<LibraryEntry> { new() { Name = "Test", Path = @"C:\x.exe", RunAsAdmin = true } });
            var back = JsonStore.Load(jsonPath, () => new List<LibraryEntry>());
            Check("JSON save/load", back.Count == 1 && back[0].Name == "Test" && back[0].RunAsAdmin);

            // ---- browser extensions: unpacked into the same folder on every update (Chrome/Edge "Load unpacked") ----
            {
                var extBase = Path.Combine(temp, "apps", "albumgrab");
                string MakeExtensionZip(string version)
                {
                    var zp = Path.Combine(temp, $"AlbumGrab-{version}.zip");
                    using (var z = System.IO.Compression.ZipFile.Open(zp, System.IO.Compression.ZipArchiveMode.Create))
                    {
                        using (var w = new StreamWriter(z.CreateEntry("albumgrab/manifest.json").Open()))
                            w.Write($"{{\"manifest_version\":3,\"name\":\"AlbumGrab\",\"version\":\"{version}\"}}");
                        using (var w = new StreamWriter(z.CreateEntry("albumgrab/content.js").Open()))
                            w.Write("// " + version);
                    }
                    return zp;
                }
                var x1 = AppInstaller.InstallExtensionZip(MakeExtensionZip("2.2.0"), extBase, "v2.2.0");
                var x2 = AppInstaller.InstallExtensionZip(MakeExtensionZip("2.3.0"), extBase, "v2.3.0");
                Check("Extension unpacked with its manifest.json", AppInstaller.ExtensionPresent(x2), x2.InstallFolder ?? "");
                Check("Extension keeps the same folder on update",
                      x1.InstallFolder == x2.InstallFolder && Path.GetFileName(x2.InstallFolder ?? "") == AppInstaller.ExtensionFolderName, x2.InstallFolder ?? "");
                Check("Extension update replaced its files",
                      File.ReadAllText(Path.Combine(x2.InstallFolder!, "manifest.json")).Contains("2.3.0") && x2.Version == "v2.3.0" && x2.LaunchPath == null && x2.Kind == "zip");
                Check("Only the extension folder is kept", Directory.GetDirectories(extBase).Length == 1);
                var entry = new CatalogEntry { Id = "albumgrab", Kind = "extension" };
                Check("Catalog kind \"extension\" is recognized", entry.IsExtension && !new CatalogEntry { Id = "x" }.IsExtension);
                await AppInstaller.UninstallAsync(x2, extBase);
                Check("Extension uninstall", !Directory.Exists(extBase));
            }

            // ---- the real KeepHawk release (reported only: it's a different repo) ----
            try
            {
                var ag = await GitHubService.GetLatestReleaseAsync("adamglassner/AlbumGrab", null);
                var agZip = ag.Value is { NoRelease: false } agr ? GitHubService.MatchAsset(agr.Assets, "KeepHawk-*.zip;AlbumGrab-*.zip") : null;
                Info("KeepHawk release has KeepHawk-*.zip", agZip != null, agZip?.Name ?? ag.Message ?? "no release yet");
                if (agZip != null)
                {
                    var agDest = Path.Combine(temp, agZip.Name);
                    await Downloader.DownloadAsync(agZip.DownloadUrl, agDest, new SyncProgress<DownloadProgress>(_ => { }), CancellationToken.None);
                    Info("KeepHawk download verified", await AppInstaller.VerifyDownloadAsync(agDest, agZip) == null);
                    var agBase = Path.Combine(temp, "apps", "albumgrab-real");
                    var agRec = AppInstaller.InstallExtensionZip(agDest, agBase, ag.Value!.Tag);
                    Info("KeepHawk unpacks with manifest.json at the top", AppInstaller.ExtensionPresent(agRec), agRec.InstallFolder ?? "");
                }
            }
            catch (Exception ex) { Info("KeepHawk release", false, ex.Message); }

            // ---- the real SnipHawk release: must pick the Chrome/Edge zip, never the Firefox one ----
            try
            {
                var sh = await GitHubService.GetLatestReleaseAsync("adamglassner/SnipHawk", null);
                var shZip = sh.Value is { NoRelease: false } shr ? GitHubService.MatchAsset(shr.Assets, "SnipHawk-*.zip;!*-firefox.zip") : null;
                Info("SnipHawk release has the Chrome/Edge SnipHawk-*.zip", shZip != null && !shZip.Name.Contains("firefox", StringComparison.OrdinalIgnoreCase), shZip?.Name ?? sh.Message ?? "no release yet");
                if (shZip != null)
                {
                    var shDest = Path.Combine(temp, shZip.Name);
                    await Downloader.DownloadAsync(shZip.DownloadUrl, shDest, new SyncProgress<DownloadProgress>(_ => { }), CancellationToken.None);
                    Info("SnipHawk download verified", await AppInstaller.VerifyDownloadAsync(shDest, shZip) == null);
                    var shBase = Path.Combine(temp, "apps", "sniphawk-real");
                    var shRec = AppInstaller.InstallExtensionZip(shDest, shBase, sh.Value!.Tag);
                    Info("SnipHawk unpacks with manifest.json at the top", AppInstaller.ExtensionPresent(shRec), shRec.InstallFolder ?? "");
                }
            }
            catch (Exception ex) { Info("SnipHawk release", false, ex.Message); }

            // ---- GitHub: the first Bytehawk app, GuardHawk ----
            var (tag, answered) = await GitHubService.GetLatestTagAsync(AppRepo);
            Check("Latest tag from github.com (no API)", answered && !string.IsNullOrEmpty(tag), tag ?? "no answer");

            var repo = await GitHubService.GetRepoAsync(AppRepo);
            Check("GitHub repo lookup", repo.Status == GitHubStatus.Ok && repo.Value != null, repo.Value?.Name ?? repo.Message ?? "");

            var rel = await GitHubService.GetLatestReleaseAsync(AppRepo, null);
            Check("GitHub latest release", rel.Status == GitHubStatus.Ok && rel.Value != null && rel.Value.Tag.Length > 0,
                  rel.Value?.Tag ?? rel.Message ?? "");
            if (rel.Value is { } release)
            {
                Check("Tag check agrees with the API", tag == release.Tag, $"{tag} vs {release.Tag}");
                var again = await GitHubService.GetLatestReleaseAsync(AppRepo, release);
                Check("Conditional request (ETag)", again.Status is GitHubStatus.NotModified or GitHubStatus.Ok, again.Status.ToString());

                const string pattern = "GuardHawk-*-Setup.exe;GuardrailEHS-*-Setup.exe;*-win-x64.zip";
                var setup = GitHubService.MatchAsset(release.Assets, pattern);
                var zip = GitHubService.MatchAsset(release.Assets, "*-win-x64.zip");
                Check("Catalog pattern picks the Setup .exe", setup?.Name.EndsWith("-Setup.exe", StringComparison.OrdinalIgnoreCase) == true, setup?.Name ?? "");
                Check("Portable .zip asset present", zip != null, zip?.Name ?? "");

                if (setup != null)
                {
                    var dest = Path.Combine(temp, setup.Name);
                    int reports = 0;
                    DownloadProgress last = default;
                    await Downloader.DownloadAsync(setup.DownloadUrl, dest,
                        new SyncProgress<DownloadProgress>(p => { reports++; last = p; }), CancellationToken.None);
                    var len = File.Exists(dest) ? new FileInfo(dest).Length : -1;
                    Check("Download Setup .exe from GitHub", len == setup.Size && len > 0, $"{len} of {setup.Size} bytes, {reports} progress reports");
                    Check("Progress reported total", last.TotalBytes == setup.Size && last.BytesReceived == setup.Size);
                    var problem = await AppInstaller.VerifyDownloadAsync(dest, setup);
                    Check("Download size + SHA-256 verified", problem == null, problem ?? (setup.Digest ?? "size only (no digest published)"));

                    // A corrupted copy must be rejected.
                    var bad = Path.Combine(temp, "corrupt.exe");
                    File.Copy(dest, bad);
                    await using (var fs = File.OpenWrite(bad)) { fs.Position = fs.Length / 2; fs.WriteByte(0x42); fs.WriteByte(0x24); }
                    var badProblem = await AppInstaller.VerifyDownloadAsync(bad, setup);
                    Check("Corrupted download rejected", setup.Digest == null || badProblem != null, badProblem ?? "no digest to compare");

                    var kind = AppInstaller.DetectSetupKind(dest);
                    Check("Detects Inno Setup", kind == "inno", kind ?? "unknown");
                    if (kind != null)
                    {
                        var appBase = Path.Combine(temp, "apps", "guardrail-ehs");
                        var installed = await AppInstaller.InstallSetupAsync(dest, kind, appBase, release.Tag, "GuardHawk.exe");
                        Check("Silent install", installed.LaunchPath != null && File.Exists(installed.LaunchPath),
                              installed.LaunchPath ?? "program not found");
                        Check("Finds GuardHawk.exe", Path.GetFileName(installed.LaunchPath ?? "") == "GuardHawk.exe");
                        Check("Not reported as running", !AppInstaller.IsRunning(installed));
                        Check("Icon read from installed program", installed.LaunchPath != null && ShellHelper.GetFileIcon(installed.LaunchPath) != null);

                        // Update = install the release again over the existing copy.
                        var updated = await AppInstaller.InstallSetupAsync(dest, kind, appBase, release.Tag, "GuardHawk.exe");
                        Check("Reinstall over existing copy (update path)", updated.LaunchPath != null && File.Exists(updated.LaunchPath));

                        await AppInstaller.UninstallAsync(updated, appBase);
                        Check("Uninstall removes the app folder", !Directory.Exists(appBase));
                    }
                }
                if (zip != null)
                {
                    var dest = Path.Combine(temp, zip.Name);
                    await Downloader.DownloadAsync(zip.DownloadUrl, dest, new SyncProgress<DownloadProgress>(_ => { }), CancellationToken.None);
                    Check("Zip size + SHA-256 verified", await AppInstaller.VerifyDownloadAsync(dest, zip) == null);
                    var zipBase = Path.Combine(temp, "apps", "guardrail-zip");
                    var z = AppInstaller.InstallZip(dest, zipBase, release.Tag, "GuardHawk.exe");
                    Check("Zip install finds GuardHawk.exe", z.LaunchPath != null && File.Exists(z.LaunchPath), z.LaunchPath ?? "");
                    await AppInstaller.UninstallAsync(z, zipBase);
                    Check("Zip uninstall", !Directory.Exists(zipBase));

                    // cancellation leaves no partial file
                    using var cts = new CancellationTokenSource();
                    var cancelledDest = Path.Combine(temp, "cancelled.zip");
                    var cancelled = false;
                    try
                    {
                        await Downloader.DownloadAsync(zip.DownloadUrl, cancelledDest,
                            new SyncProgress<DownloadProgress>(p => { if (p.BytesReceived > 0) cts.Cancel(); }), cts.Token);
                    }
                    catch (OperationCanceledException) { cancelled = true; }
                    Check("Cancel download cleans up", cancelled && !File.Exists(cancelledDest) && !File.Exists(cancelledDest + ".part"));
                }
            }

            // ---- web app icons ----
            var links = WebIconService.ParseLinkIcons(
                "<link rel=\"icon\" href=\"/a.svg\" type=\"image/svg+xml\"><link rel='icon' sizes='32x32' href='/f32.png'>" +
                "<link rel=\"apple-touch-icon\" href=\"/touch.png\">", new Uri("https://example.com/app/")).ToList();
            Check("Icon links parsed (SVG skipped, touch icon preferred)",
                  links.Count == 2 && links.OrderByDescending(l => l.Item2).First().Item1.AbsoluteUri == "https://example.com/touch.png",
                  string.Join(", ", links.Select(l => $"{l.Item1.AbsolutePath}={l.Item2}")));
            foreach (var site in new[] { "https://github.com", "https://www.wikipedia.org" })
            {
                var iconPath = Path.Combine(temp, "icon-" + new Uri(site).Host + ".png");
                var got = await WebIconService.FetchAsync(site, iconPath);
                // Depends on third-party sites, so it's a warning, not a failure.
                Warn($"Web app icon from {site}", got && File.Exists(iconPath) && new FileInfo(iconPath).Length > 0,
                     got ? $"{new FileInfo(iconPath).Length} bytes" : "no icon");
            }
            Check("No icon for unreachable site", !await WebIconService.FetchAsync("https://bytehawk-launcher-test.invalid", Path.Combine(temp, "none.png")));

            // ---- Microsoft Store apps ----
            Check("Store app version from package name",
                  StoreApps.VersionFromPackageFullName("Microsoft.WindowsCalculator_11.2405.2.0_x64__8wekyb3d8bbwe") == "11.2405.2.0");
            Check("Store app id detection", StoreApps.IsPackagedAppId("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App")
                  && !StoreApps.IsPackagedAppId(@"C:\Windows\notepad.exe"));
            try
            {
                var storeApps = await StoreApps.ListInstalledAsync();
                Warn("List installed Store apps", storeApps.Count > 0,
                     $"{storeApps.Count} found, {storeApps.Count(a => a.Icon != null)} with icons; e.g. {string.Join(", ", storeApps.Take(3).Select(a => a.Name))}");
                if (storeApps.FirstOrDefault() is { } first)
                    Warn("Installed Store app is detected", StoreApps.Exists(first.AppId), first.AppId);
            }
            catch (Exception ex) { Warn("List installed Store apps", false, ex.Message); }
            Check("Missing Store app is detected as missing", !StoreApps.Exists("Bytehawk.NotInstalled_0000000000000!App"));

            // ---- My Software version auto-fill ----
            var sysExe = Path.Combine(Environment.SystemDirectory, "notepad.exe");
            if (!File.Exists(sysExe)) sysExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var ver = SoftwareDialog.ReadFileVersion(sysExe);
            Check("Version read from an .exe", ver.Length > 0 && char.IsDigit(ver[0]), $"{Path.GetFileName(sysExe)} = {ver}");

            // ---- shortcuts ----
            try
            {
                var notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");
                var lnk = Path.Combine(temp, "Test App.lnk");
                ShortcutService.CreateLnk(lnk, notepad, "/A", null, notepad + ",0", "Bytehawk test");
                Check("Create .lnk shortcut", File.Exists(lnk) && string.Equals(ShortcutService.ResolveLnkTarget(lnk), notepad, StringComparison.OrdinalIgnoreCase),
                      ShortcutService.ResolveLnkTarget(lnk) ?? "unresolved");
                ShortcutService.SetRunAsAdmin(lnk);
                Check("Shortcut run-as-admin flag", (File.ReadAllBytes(lnk)[0x15] & 0x20) != 0);
                var url = Path.Combine(temp, "Example.url");
                var icoPath = Path.Combine(temp, "example.ico");
                var icoOk = ShortcutService.WriteIco(System.Windows.Media.Imaging.BitmapSource.Create(32, 32, 96, 96,
                    System.Windows.Media.PixelFormats.Bgra32, null, new byte[32 * 32 * 4], 32 * 4), icoPath);
                ShortcutService.CreateUrl(url, "https://example.com/", icoPath);
                var urlText = File.ReadAllText(url);
                Check("Create .url shortcut with icon", icoOk && urlText.Contains("URL=https://example.com/") && urlText.Contains("IconFile="));
                Check("Start menu lookup runs", ShortcutService.StartMenuHasShortcutTo(@"C:\Bytehawk\not-installed.exe") == false);
            }
            catch (Exception ex) { Check("Shortcuts", false, ex.Message); }

            // ---- web apps export / import ----
            {
                var apps = new List<WebAppEntry>
                {
                    new() { Name = "Example", Url = "https://example.com/", Description = "Test site", Category = "Productivity" },
                    new() { Name = "Docs & Notes", Url = "https://docs.example.org/a?b=1", Category = "" },
                };
                var fromJson = WebAppTransfer.Read(WebAppTransfer.ToJson(apps));
                Check("Web apps JSON export/import", fromJson.Count == 2 && fromJson[0].Category == "Productivity" && fromJson[0].Description == "Test site"
                      && fromJson[1].Name == "Docs & Notes");
                var fromHtml = WebAppTransfer.Read(WebAppTransfer.ToBookmarksHtml(apps));
                Check("Web apps bookmarks.html export/import", fromHtml.Count == 2 && fromHtml.Any(w => w.Category == "Productivity" && w.Url == "https://example.com/"),
                      string.Join("; ", fromHtml.Select(w => $"{w.Name}|{w.Category}|{w.Url}")));
                const string chrome = """
                    <!DOCTYPE NETSCAPE-Bookmark-file-1>
                    <DL><p>
                        <DT><H3 PERSONAL_TOOLBAR_FOLDER="true">Bookmarks bar</H3>
                        <DL><p>
                            <DT><A HREF="https://mail.example.com/" ADD_DATE="1">Mail</A>
                            <DT><H3>School</H3>
                            <DL><p>
                                <DT><A HREF="https://learn.example.edu/">Learning &amp; More</A>
                            </DL><p>
                            <DT><A HREF="javascript:alert(1)">Bookmarklet</A>
                        </DL><p>
                    </DL><p>
                    """;
                var fromChrome = WebAppTransfer.Read(chrome);
                Check("Import browser bookmarks (folders → categories, skips javascript:)",
                      fromChrome.Count == 2 && fromChrome.Any(w => w.Name == "Learning & More" && w.Category == "School")
                      && fromChrome.Any(w => w.Name == "Mail" && w.Category == ""),
                      string.Join("; ", fromChrome.Select(w => $"{w.Name}|{w.Category}")));
                Check("Duplicate detection ignores www/scheme/slash",
                      WebAppTransfer.UrlKey("http://www.Example.com/") == WebAppTransfer.UrlKey("https://example.com"));
            }

            // ---- online catalog in the launcher repo ----
            try
            {
                var json = await GitHubService.GetTextAsync(AppSettings.DefaultRemoteCatalogUrl);
                var cat = System.Text.Json.JsonSerializer.Deserialize<CatalogFile>(json, JsonStore.Options);
                var n = cat?.Apps?.Count ?? 0;
                Check("Online catalog.json parses", n > 0, $"{n} apps, {cat?.Apps?.Count(a => a.ComingSoon)} coming soon");
                Info("GuardHawk is the first app", cat?.Apps?.FirstOrDefault()?.Repo == AppRepo, cat?.Apps?.FirstOrDefault()?.Name ?? "");
                Info("No sample entries left", cat?.Apps?.Any(a => a.Sample || (a.Id ?? "").StartsWith("sample-")) == false);
                Info("Online catalog lists KeepHawk as a browser extension", cat?.Apps?.Any(a => a.Key == "albumgrab" && a.Name == "KeepHawk" && a.IsExtension) == true);
                Info("Online catalog lists SnipHawk as a browser extension", cat?.Apps?.Any(a => a.Key == "sniphawk" && a.Name == "SnipHawk" && a.IsExtension) == true);
            }
            catch (Exception ex) { Check("Online catalog.json parses", false, ex.Message); }

            // ---- launcher self-update source ----
            var self = await GitHubService.GetLatestReleaseAsync(LauncherUpdater.Repo, null);
            Check("Launcher update repo reachable", self.Status is GitHubStatus.Ok or GitHubStatus.NoRelease,
                  self.Value?.NoRelease == true ? "no release yet" : $"latest {self.Value?.Tag}, newer than {App.VersionText}: {LauncherUpdater.IsNewer(self.Value)}");
            if (self.Value is { NoRelease: false } sr)
                Check("Launcher release has a Setup .exe", LauncherUpdater.SetupAsset(sr) != null, LauncherUpdater.SetupAsset(sr)?.Name ?? "");
        }
        catch (Exception ex)
        {
            failed++;
            sb.AppendLine($"FAIL  Unexpected exception — {ex}");
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { /* ignore */ }
        }

        sb.AppendLine(failed == 0 ? "ALL PASSED" : $"{failed} FAILED");
        try { File.WriteAllText(outputFile, sb.ToString()); } catch { /* ignore */ }
        return failed;
    }

    /// <summary>IProgress that runs the callback inline (no SynchronizationContext hop).</summary>
    private sealed class SyncProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }
}
