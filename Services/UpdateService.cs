using Velopack;
using Velopack.Locators;
using Velopack.Sources;
using VRCNext;

namespace VRCNext.Services;

public class UpdateService
{
    // Velopack "app id" baked into each nupkg at pack time (`-u`), and
    // read back from `sq.version` by the runtime locator on an installed
    // Windows app. Kept in one place so pack and runtime can't drift.
    public const string AppId = "com.hollyntt.vrcnext";
    private const string RepoUrl = "https://github.com/hollyntt/VRCNext";
    private const string ApiLatest = "https://api.github.com/repos/hollyntt/VRCNext/releases/latest";

    private UpdateManager? _mgr;
    private UpdateInfo?    _pending;
    private string?        _ghReleaseUrl;
    private string?        _linuxAppImageUrl;
    private string?        _linuxDownloadedPath;

    public UpdateService()
    {
        if (VelopackLocator.Current?.AppId != AppId)
        {
            // This build targets the hollyntt fork; an app installed under a
            // different Velopack app id (e.g. the original VRCNext) cannot be
            // managed by us. Skip the Velopack path, fall through to the
            // release-notes / browser fallback below.
            _mgr = null;
        }
        else
        {
            try { _mgr = new UpdateManager(new GithubSource(RepoUrl, null, false)); }
            catch (Exception ex) { CrashHandler.WriteEntry("UpdateService.Ctor", ex); }
        }
    }

    public async Task<string?> CheckAsync()
    {
        if (_mgr != null)
        {
            try
            {
                _pending = await _mgr.CheckForUpdatesAsync();
                return _pending?.TargetFullRelease.Version.ToString();
            }
            catch { return null; }
        }
        if (!OperatingSystem.IsWindows())
            return await CheckGithubAsync();
        return null;
    }

    private async Task<string?> CheckGithubAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestVersion = System.Net.HttpVersion.Version20;
            http.DefaultVersionPolicy = System.Net.Http.HttpVersionPolicy.RequestVersionOrLower;
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", AppInfo.UserAgent);
            var body = await http.GetStringAsync(ApiLatest);
            var json = Newtonsoft.Json.Linq.JObject.Parse(body);
            var tag = (json["tag_name"]?.ToString() ?? "").TrimStart('v', 'V');
            if (string.IsNullOrEmpty(tag)) return null;
            if (!Version.TryParse(tag, out var latest)) return null;
            if (!Version.TryParse(AppInfo.Version, out var current)) return null;
            if (latest <= current) return null;

            _ghReleaseUrl = json["html_url"]?.ToString() ?? $"{RepoUrl}/releases/latest";
            _linuxAppImageUrl = json["assets"]?
                .Children<Newtonsoft.Json.Linq.JObject>()
                .Select(a => new
                {
                    Name = a["name"]?.ToString() ?? "",
                    Url = a["browser_download_url"]?.ToString() ?? "",
                })
                .Where(a => a.Name.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase)
                    && a.Name.Contains($"-{tag}-", StringComparison.OrdinalIgnoreCase))
                .Select(a => a.Url)
                .FirstOrDefault();
            return tag;
        }
        catch { return null; }
    }

    public async Task DownloadAsync(Action<int> onProgress)
    {
        if (_mgr != null && _pending != null)
        {
            await _mgr.DownloadUpdatesAsync(_pending, onProgress);
            return;
        }

        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(_linuxAppImageUrl))
        {
            onProgress(100);
            return;
        }

        var appImageName = Path.GetFileName(new Uri(_linuxAppImageUrl).AbsolutePath);
        var updateDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "VRCNext", "updates");
        Directory.CreateDirectory(updateDir);
        _linuxDownloadedPath = Path.Combine(updateDir, appImageName);

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", AppInfo.UserAgent);
        using var response = await http.GetAsync(_linuxAppImageUrl, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;
        await using var input = await response.Content.ReadAsStreamAsync();
        await using var output = new FileStream(_linuxDownloadedPath, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[128 * 1024];
        long downloaded = 0;
        int read;
        while ((read = await input.ReadAsync(buffer)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read));
            downloaded += read;
            if (total is > 0)
                onProgress((int)Math.Clamp(downloaded * 100L / total.Value, 0, 100));
        }
        await output.FlushAsync();
        File.SetUnixFileMode(_linuxDownloadedPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        onProgress(100);
    }

    public void ApplyAndRestart()
    {
        if (_mgr != null && _pending != null)
        {
            _mgr.ApplyUpdatesAndRestart(_pending);
            return;
        }

        if (OperatingSystem.IsLinux() && !string.IsNullOrEmpty(_linuxDownloadedPath)
            && File.Exists(_linuxDownloadedPath))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = _linuxDownloadedPath,
                    UseShellExecute = true,
                });
                Environment.Exit(0);
            }
            catch (Exception ex) { CrashHandler.WriteEntry("UpdateService.ApplyLinuxAppImage", ex); }
            return;
        }

        var url = _ghReleaseUrl ?? $"{RepoUrl}/releases/latest";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch { }
    }
}
