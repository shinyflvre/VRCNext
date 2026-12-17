using System.Diagnostics;
using Newtonsoft.Json.Linq;
using VRCNext.Services;
using VRCNext.Services.Helpers;

namespace VRCNext;

// Owns all Relay, VRCVideoCacher, VRChat launch, and WebSocket lifecycle state + logic.

public class RelayController : IDisposable
{
    private readonly CoreLibrary _core;
    private readonly FriendsController _friends;
    private readonly InstanceController _instance;
    private readonly NotificationsController _notifications;
    private readonly VROverlayController _vroCtrl;
    private bool _relayRunning;
    private DateTime _relayStart;
    private Process? _vcProcess;
    private bool _linuxH264UnlockApplied;
    private int _linuxH264UnlockInProgress;
    private VRChatWebSocketService? _wsService;
    private System.Threading.Timer? _vrcMonitorTimer;
    private int      _vrcSessionPid;
    private DateTime _vrcSessionProcStart = DateTime.MinValue;
    private DateTime _vrcSessionFirstSeen;
    private bool     _vrcSessionByUs;
    private bool     _vrcSessionVr;
    private bool     _vrcSessionModeResolved;
    private bool     _vrcSessionHandled;
    private int      _linuxH264UnlockArmed;
    private (bool vr, DateTime at, int priorPid)? _pendingLaunch;
    private int _vrcCheckBusy;
    private readonly Dictionary<string, DateTime> _launchedExeNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _launchedLock = new();
    private System.Threading.Timer? _wakeTimer;
    private DateTime _lastWakeTick = DateTime.UtcNow;
    private int _resumeRetryCount;
    private const int WakeThresholdSec = 20;
    private const int MaxResumeRetries = 5;
    public Func<Task>? OnWakeResumeRequested { get; set; }

    public Action? OnAuthExpired { get; set; }
    public bool IsRunning => _relayRunning;
    public DateTime RelayStart => _relayStart;
    public bool IsVcRunning => _vcProcess != null && !_vcProcess.HasExited;
    public Action<JObject>? OnOwnUserUpdated { get; set; }

    public RelayController(
        CoreLibrary core,
        FriendsController friends,
        InstanceController instance,
        NotificationsController notifications,
        VROverlayController vroCtrl)
    {
        _core = core;
        _friends = friends;
        _instance = instance;
        _notifications = notifications;
        _vroCtrl = vroCtrl;

        _wakeTimer = new System.Threading.Timer(_ => CheckForWake(), null,
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        var (seedPid, seedStart) = GetVrcProcInfo();
        if (seedPid != 0)
        {
            _vrcSessionPid          = seedPid;
            _vrcSessionProcStart    = seedStart;
            _vrcSessionFirstSeen    = DateTime.UtcNow;
            _vrcSessionVr           = IsSteamVrRunning();
            _vrcSessionModeResolved = true;
            _vrcSessionHandled      = true;
        }
        _vrcMonitorTimer = new System.Threading.Timer(_ => CheckVrcState(), null,
            TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
    }

    private void CheckForWake()
    {
        var now  = DateTime.UtcNow;
        var gap  = (now - _lastWakeTick).TotalSeconds;
        _lastWakeTick = now;

        if (gap < WakeThresholdSec) return;

        _core.SendToJS("log", new { msg = $"[Wake] PC resumed from sleep (~{(int)gap}s gap) — reconnecting...", color = "sec" });
        if (_core.VrcApi.IsLoggedIn)
        {
            StartWebSocket();
            _ = Task.Run(async () =>
            {
                await Task.Delay(3000);
                if (!_core.VrcApi.IsLoggedIn) return;
                await _friends.RefreshFriendsAsync(true);
            });
        }
        else if (!string.IsNullOrEmpty(_core.Settings.ActiveAccount?.AuthCookie))
        {
            _resumeRetryCount = 0;
            _ = Task.Run(async () => { await Task.Delay(3000); await TryResumeWithRetryAsync(); });
        }
    }

    public void ScheduleResumeRetry()
    {
        _resumeRetryCount = 0;
        _ = Task.Run(async () => { await Task.Delay(8000); await TryResumeWithRetryAsync(); });
    }

    private async Task TryResumeWithRetryAsync()
    {
        if (_resumeRetryCount >= MaxResumeRetries) return;
        if (OnWakeResumeRequested == null) return;

        _resumeRetryCount++;
        _core.SendToJS("log", new { msg = $"[Wake] Resume attempt {_resumeRetryCount}/{MaxResumeRetries}...", color = "sec" });

        try { await OnWakeResumeRequested(); }
        catch { }
    }

    public void HandleMessage(string action, JObject msg)
    {
        switch (action)
        {
            case "startRelay":
                StartRelay();
                break;
            case "stopRelay":
                StopRelay();
                break;
            case "playVRChat":
            {
                var pvRunning = IsVrcRunning();
                var pvLoc = pvRunning ? (_core.LogWatcher?.CurrentLocation ?? "") : "";
                _core.SendToJS("vrcLaunchNeeded", new { location = pvLoc, steamVr = IsSteamVrRunning() });
                break;
            }
            case "vcCheck":
                _core.SendToJS("vcState", GetVcState());
                break;
            case "vcInstall":
                _ = InstallVcAsync();
                break;
            case "vcStart":
                // User explicitly started the tool from the UI — arm the
                // H264-unlock side effect for the periodic steam check.
                if (OperatingSystem.IsLinux())
                    Interlocked.Exchange(ref _linuxH264UnlockArmed, 1);
                StartVcProcess();
                break;
            case "vcStop":
                StopVcProcess();
                break;
            case "vrcLaunchAndJoin":
                {
                    var llLoc = msg["location"]?.ToString() ?? "";
                    var llVr  = msg["vr"]?.Value<bool>() ?? false;
#if WINDOWS
                    var joinUri2 = !string.IsNullOrEmpty(llLoc) ? VRChatApiService.BuildLaunchUri(llLoc) : "";
                    var noVrFlag = llVr ? "" : "--no-vr";
                    var llExtraArgs = (_core.Settings.VrcLaunchArgs ?? "").Trim();
                    var llProfileArg = GetVrcProfileArg();
                    var steamExe = FindSteamExe();
                    bool llLaunched = false;
                    if (steamExe != null)
                    {
                        var applaunchArgs = string.IsNullOrEmpty(joinUri2)
                            ? $"-applaunch 438100 {noVrFlag} {llProfileArg} {llExtraArgs}".Trim()
                            : $"-applaunch 438100 {noVrFlag} {llProfileArg} {llExtraArgs} \"{joinUri2}\"".Trim();
                        applaunchArgs = System.Text.RegularExpressions.Regex.Replace(applaunchArgs, "\\s+", " ");
                        try
                        {
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = steamExe, Arguments = applaunchArgs,
                                UseShellExecute = false
                            });
                            llLaunched = true;
                        }
                        catch { }
                    }
                    if (!llLaunched)
                    {
                        var vrcExe = _core.Settings.VrcPath;
                        if (!string.IsNullOrWhiteSpace(vrcExe) && File.Exists(vrcExe) && VRCNext.Services.Helpers.PathSafety.IsSafeVrcPath(vrcExe))
                        {
                            var llArgs = string.IsNullOrEmpty(joinUri2)
                                ? $"{noVrFlag} {llProfileArg} {llExtraArgs}".Trim()
                                : $"{noVrFlag} {llProfileArg} {llExtraArgs} \"{joinUri2}\"".Trim();
                            llArgs = System.Text.RegularExpressions.Regex.Replace(llArgs, "\\s+", " ");
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = vrcExe, Arguments = llArgs,
                                WorkingDirectory = Path.GetDirectoryName(vrcExe) ?? "",
                                UseShellExecute = false
                            });
                        }
                        else
                        {
                            _core.SendToJS("vrcActionResult", new { action = "join", success = false,
                                message = "Could not launch VRChat: Steam not found and no exe path configured." });
                            _core.SendToJS("log", new { msg = "Launch failed: steam.exe not found and VrcPath not set.", color = "err" });
                            break;
                        }
                    }
#else
                    var joinUriLnx   = !string.IsNullOrEmpty(llLoc) ? VRChatApiService.BuildLaunchUri(llLoc) : "";
                    var noVrFlagLnx  = llVr ? "" : "--no-vr";
                    var extraArgsLnx = (_core.Settings.VrcLaunchArgs ?? "").Trim();
                    var profileLnx   = GetVrcProfileArg();
                    var applaunchLnx = System.Text.RegularExpressions.Regex.Replace(
                        string.IsNullOrEmpty(joinUriLnx)
                            ? $"-applaunch 438100 {noVrFlagLnx} {profileLnx} {extraArgsLnx}"
                            : $"-applaunch 438100 {noVrFlagLnx} {profileLnx} {extraArgsLnx} \"{joinUriLnx}\"",
                        "\\s+", " ").Trim();
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "steam",
                            Arguments = applaunchLnx,
                            UseShellExecute = false
                        });
                    }
                    catch
                    {
                        var steamUrl = string.IsNullOrEmpty(joinUriLnx)
                            ? "steam://rungameid/438100"
                            : $"steam://rungameid/438100//{Uri.EscapeDataString(joinUriLnx)}";
                        Process.Start(new ProcessStartInfo { FileName = steamUrl, UseShellExecute = true });
                    }
#endif
                    int plPriorPid = 0;
                    try { plPriorPid = GetVrcProcInfo().pid; } catch { }
                    _pendingLaunch = (llVr, DateTime.UtcNow, plPriorPid);

                    var modeLabel = llVr ? "VR" : "Desktop";
                    var locLabel  = !string.IsNullOrEmpty(llLoc) ? $" → {llLoc}" : "";
                    _core.SendToJS("vrcActionResult", new { action = "join", success = true, message = $"Launching VRChat ({modeLabel})..." });
                    _core.SendToJS("log", new { msg = $"Launched VRChat [{modeLabel}]{locLabel}", color = "ok" });
                    _core.SendToJS("vrcLaunched", new { vr = llVr });
                }
                break;
        }
    }

    private void StartRelay()
    {
        if (_relayRunning) return;

        var allFolders = _core.Settings.WatchFolders.Where(Directory.Exists).ToList();
#if !WINDOWS
        if (OperatingSystem.IsLinux() && VrcPathsHelper.FindProtonPrefix() != null)
        {
            var vrcPhotoDir = VrcPathsHelper.PhotoDir();
            try
            {
                Directory.CreateDirectory(vrcPhotoDir);
                if (!allFolders.Contains(vrcPhotoDir, StringComparer.OrdinalIgnoreCase))
                    allFolders.Add(vrcPhotoDir);
            }
            catch (Exception ex)
            {
                _core.SendToJS("log", new { msg = $"Could not prepare VRChat's Proton photo folder: {ex.Message}", color = "warn" });
            }
        }
#endif
        var enabledFilter = _core.Settings.RelayEnabledFolders;
        var folders = enabledFilter == null
            ? allFolders
            : allFolders.Where(f => enabledFilter.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        if (folders.Count == 0)
        {
            _core.SendToJS("log", new { msg = "No valid watch folders configured!", color = "err" });
            _core.SendToJS("relayState", new { running = false, streams = 0 });
            return;
        }
        var whs = _core.Settings.Webhooks.Where(w => w.Enabled && !string.IsNullOrWhiteSpace(w.Url)).ToList();
        if (whs.Count == 0)
        {
            _core.SendToJS("log", new { msg = "No webhooks active!", color = "err" });
            _core.SendToJS("relayState", new { running = false, streams = 0 });
            return;
        }

        try
        {
            _core.FileWatcher.Start(folders);
        }
        catch (Exception ex)
        {
            _core.SendToJS("log", new { msg = $"Failed to start Media Relay file watchers: {ex.Message}", color = "err" });
            _core.SendToJS("relayState", new { running = false, streams = 0 });
            return;
        }

        _relayRunning = true;
        _relayStart = DateTime.Now;
        _vroCtrl.UpdateToolStates();

        _core.SendToJS("relayState", new { running = true, streams = whs.Count });
        _core.SendToJS("log", new { msg = "Relay started successfully", color = "ok" });
        foreach (var f in folders)
            _core.SendToJS("log", new { msg = $"  Watching: {f}", color = "sec" });
        foreach (var w in whs)
            _core.SendToJS("log", new { msg = $"  Webhook: {w.Name}", color = "accent" });
    }

    private void StopRelay()
    {
        _core.FileWatcher.Stop();
        _relayRunning = false;
        _vroCtrl.UpdateToolStates();

        _core.SendToJS("relayState", new { running = false, streams = 0 });
        _core.SendToJS("log", new { msg = "Relay stopped", color = "warn" });
    }

    public void ToggleRelay()
    {
        if (_relayRunning) StopRelay();
        else               StartRelay();
    }

    public static readonly string VcExePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "VRCNext", "Tools", "VRCVideoCacher", "VRCVideoCacher.exe");

    private object GetVcState()
    {
        if (OperatingSystem.IsLinux())
        {
            return new { installed = true, running = _linuxH264UnlockApplied, state = _linuxH264UnlockApplied ? "running" : "stopped" };
        }
        else
        {
            bool installed = File.Exists(VcExePath);
            bool running = _vcProcess != null && !_vcProcess.HasExited;
            return new { installed, running, state = running ? "running" : "stopped" };
        }
    }

    private void StartVcProcess()
    {
        if (OperatingSystem.IsLinux())
        {
            _ = ApplyLinuxH264UnlockAsync();
        }
        else
        {
            if (!File.Exists(VcExePath)) return;
            if (_vcProcess != null && !_vcProcess.HasExited) return;

            try
            {
                _vcProcess = Process.Start(new ProcessStartInfo
                {
                    FileName         = VcExePath,
                    WorkingDirectory = Path.GetDirectoryName(VcExePath)!,
                    UseShellExecute  = false,
                    CreateNoWindow   = false,
                })!;
                _vcProcess.EnableRaisingEvents = true;
                _vcProcess.Exited += (_, _) =>
                {
                    _vcProcess = null;
                    try { Invoke(() => { _core.SendToJS("vcState", GetVcState()); _vroCtrl.UpdateToolStates(); }); } catch { }
                };
                _core.SendToJS("vcState", GetVcState());
                _vroCtrl.UpdateToolStates();
            }
            catch { }
        }
    }

    private void StopVcProcess()
    {
        if (OperatingSystem.IsLinux())
        {
            _linuxH264UnlockApplied = false;
            Interlocked.Exchange(ref _linuxH264UnlockArmed, 0);
        }
        else
        {
            try { _vcProcess?.Kill(entireProcessTree: true); } catch { }
            _vcProcess = null;
        }
        _core.SendToJS("vcState", GetVcState());
        _vroCtrl.UpdateToolStates();
    }

    private const string VcExeUrl    = "https://github.com/EllyVR/VRCVideoCacher/releases/download/2026.9.10/VRCVideoCacher.exe";
    private const string VcExeSha256 = "662d339b9f543e5848875d0ffeb95eeb18232bc223d71d5d886a731c83a05e0f";

    private async Task InstallVcAsync()
    {
        if (OperatingSystem.IsLinux())
        {
            Invoke(() => _core.SendToJS("vcState", new { installed = true, running = false }));
        }
        else
        {
            try
            {
                Invoke(() => _core.SendToJS("vcState", new { installed = false, running = false, downloading = true, progress = 0 }));

                using var http = new System.Net.Http.HttpClient();
                http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", AppInfo.UserAgent);

                Directory.CreateDirectory(Path.GetDirectoryName(VcExePath)!);

                using var dlResp = await http.GetAsync(VcExeUrl, System.Net.Http.HttpCompletionOption.ResponseHeadersRead);
                if (!dlResp.IsSuccessStatusCode)
                {
                    Invoke(() => _core.SendToJS("vcState", new { installed = false, running = false, error = $"Download: HTTP {(int)dlResp.StatusCode}" }));
                    return;
                }

                var tmpPath = VcExePath + ".part";
                var total = dlResp.Content.Headers.ContentLength ?? -1L;
                await using (var stream = await dlResp.Content.ReadAsStreamAsync())
                await using (var fs = File.Create(tmpPath))
                {
                    var buf        = new byte[65536];
                    long downloaded = 0;
                    int  read;
                    while ((read = await stream.ReadAsync(buf)) > 0)
                    {
                        await fs.WriteAsync(buf.AsMemory(0, read));
                        downloaded += read;
                        if (total > 0)
                        {
                            int pct = (int)(downloaded * 100 / total);
                            try { Invoke(() => _core.SendToJS("vcState", new { installed = false, running = false, downloading = true, progress = pct })); } catch { }
                        }
                    }
                }

                if (!VRCNext.Services.Helpers.PathSafety.Sha256Matches(tmpPath, VcExeSha256))
                {
                    try { File.Delete(tmpPath); } catch { }
                    Invoke(() => _core.SendToJS("vcState", new { installed = false, running = false, error = "Download: checksum mismatch" }));
                    return;
                }

                File.Move(tmpPath, VcExePath, overwrite: true);

                Invoke(() =>
                {
                    _core.SendToJS("vcState", GetVcState());
                });
            }
            catch (Exception ex)
            {
                try { Invoke(() => _core.SendToJS("vcState", new { installed = false, running = false, error = ex.Message })); } catch { }
            }
        }
    }

    private async Task ApplyLinuxH264UnlockAsync()
    {
        if (Interlocked.Exchange(ref _linuxH264UnlockInProgress, 1) == 1) return;

        try
        {
            // No-op if Steam is already running: on Linux "Steam" doubles as
            // the relay's h264 unlock, and starting a second instance can pull
            // in SteamVR via a connected headset.
            if (IsSteamRunning())
            {
                _linuxH264UnlockApplied = true;
                _core.SendToJS("vcState", GetVcState());
                _vroCtrl.UpdateToolStates();
                return;
            }

            _core.SendToJS("log", new { msg = "[STEAM] launching steam (reason=h264-unlock, caller=ApplyLinuxH264UnlockAsync)", color = "sec" });

            var psi = new ProcessStartInfo
            {
                FileName = "steam",
                Arguments = "steam://unlockh264/",
                UseShellExecute = true,
                CreateNoWindow = true,
            };

            using var proc = Process.Start(psi);
            if (proc == null)
                throw new InvalidOperationException("Steam could not be started.");
            _linuxH264UnlockApplied = true;
            _core.SendToJS("vcState", GetVcState());
            _vroCtrl.UpdateToolStates();
        }
        catch (Exception ex)
        {
            try { Invoke(() => _core.SendToJS("vcState", new { installed = true, running = false, error = ex.Message })); } catch { }
        }
        finally
        {
            Interlocked.Exchange(ref _linuxH264UnlockInProgress, 0);
        }
    }

    private string GetVrcProfileArg()
    {
        var acc = _core.Settings.ActiveAccount;
        if (acc == null || acc.IsPrimary) return "";
        var extra = _core.Settings.VrcLaunchArgs ?? "";
        if (extra.IndexOf("--profile", StringComparison.OrdinalIgnoreCase) >= 0) return "";
        var before = acc.ProfileIndex;
        var idx = _core.Settings.EnsureProfileIndex(acc);
        if (idx != before) _core.Settings.Save();
        return $"--profile={idx}";
    }

    private void StartAutoStartApps(bool vr, int sessionPid)
    {
        var apps = _core.Settings.AutoStartApps.Where(a => a.Enabled && a.MatchesMode(vr)).ToList();
        foreach (var app in apps)
        {
            if (app.DelaySeconds <= 0)
            {
                LaunchAutoStartApp(app, vr);
                continue;
            }
            var delayed = app;
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(delayed.DelaySeconds));
                if (_vrcSessionPid != sessionPid) return;
                LaunchAutoStartApp(delayed, vr);
            });
        }
    }

    private void LaunchAutoStartApp(AppSettings.AutoStartApp app, bool vr)
    {
        var path = (app.Target ?? "").Trim().Trim('"');
        if (string.IsNullOrEmpty(path)) return;
        var label = string.IsNullOrEmpty(app.Name) ? Path.GetFileName(path) : app.Name;

        if (!File.Exists(path))
        {
            _core.SendToJS("log", new { msg = $"Startup app not found: {path}", color = "warn" });
            return;
        }

        if (!VRCNext.Services.Helpers.PathSafety.IsSafeStartupApp(path))
        {
            _core.SendToJS("log", new { msg = $"Rejected startup app (only local .exe files are allowed): {path}", color = "warn" });
            return;
        }

        var exeName = ResolveTargetExeName(path);
        if (app.RunPolicy == AppSettings.AutoStartApp.RunSkipIfRunning && !string.IsNullOrEmpty(exeName))
        {
            bool running = false;
            try { running = AnyProcessAlive(exeName); } catch { }
            if (running)
            {
                _core.SendToJS("log", new { msg = $"Startup app already running, skipped: {label}", color = "sec" });
                return;
            }
        }

        try
        {
#if WINDOWS
            var launchPath = path;
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                var lnk = AutoStartShortcutHelper.EnsureShortcut(path, vr);
                if (!string.IsNullOrEmpty(lnk) && File.Exists(lnk)) launchPath = lnk;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{launchPath}\"",
                UseShellExecute = false
            });
#else
            bool isExecutable = false;
            try { isExecutable = (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0; } catch { }
            if (isExecutable)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    WorkingDirectory = Path.GetDirectoryName(path) ?? "",
                    UseShellExecute = false
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
#endif
            if (app.StopPolicy == AppSettings.AutoStartApp.StopClose && !string.IsNullOrEmpty(exeName))
                lock (_launchedLock)
                {
                    if (!_launchedExeNames.ContainsKey(exeName))
                        _launchedExeNames[exeName] = DateTime.Now;
                }

            _core.SendToJS("log", new { msg = $"Launched: {label}", color = "ok" });
        }
        catch (Exception ex)
        {
            _core.SendToJS("log", new { msg = $"Failed to launch {label}: {ex.Message}", color = "err" });
        }
    }

    private static string ResolveTargetExeName(string path)
    {
        try
        {
#if WINDOWS
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".exe")
                return Path.GetFileNameWithoutExtension(path);
            if (ext == ".lnk")
            {
                var target = ResolveShortcutTarget(path);
                if (!string.IsNullOrEmpty(target) && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    return Path.GetFileNameWithoutExtension(target);
            }
#else
            return Path.GetFileNameWithoutExtension(path);
#endif
        }
        catch { }
        return "";
    }

#if WINDOWS
    private static string ResolveShortcutTarget(string lnkPath)
    {
        try
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            if (t == null) return "";
            dynamic? shell = Activator.CreateInstance(t);
            if (shell == null) return "";
            dynamic sc = shell.CreateShortcut(lnkPath);
            string target = sc.TargetPath as string ?? "";
            try { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(sc); } catch { }
            try { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); } catch { }
            return target;
        }
        catch { return ""; }
    }
#endif

    private const int VrDetectGraceSec = 15;

    private static bool IsSteamRunning()
    {
        if (!OperatingSystem.IsLinux()) return false;

        try
        {
            return Process.GetProcessesByName("steam").Length > 0
                || Process.GetProcessesByName("steamwebhelper").Length > 0;
        }
        catch { return false; }
    }

    private void CheckVrcState()
    {
        if (System.Threading.Interlocked.Exchange(ref _vrcCheckBusy, 1) == 1) return;
        try
        {
            int pid; DateTime procStart;
            try { (pid, procStart) = GetVrcProcInfo(); }
            catch { return; }

            bool steamRunning = OperatingSystem.IsLinux() && IsSteamRunning();
            // Only auto-start Steam for the h264 unlock when the user explicitly
            // started the tool ("vcStart"). Without this, the periodic monitor
            // below launches Steam on every app start when YtAutoStartSteam is
            // on — with no user action and no log line.
            if (steamRunning && _core.Settings.YtAutoStartSteam
                && !IsSteamVrRunning()
                && !_linuxH264UnlockApplied
                && Volatile.Read(ref _linuxH264UnlockArmed) == 1)
                StartVcProcess();
            else
                Interlocked.Exchange(ref _linuxH264UnlockArmed, 0);
            bool changed = pid != _vrcSessionPid
                || (pid != 0 && _vrcSessionProcStart != DateTime.MinValue
                    && procStart != DateTime.MinValue && procStart != _vrcSessionProcStart);

            if (changed)
            {
                if (_vrcSessionPid != 0) EndVrcSession();
                if (pid != 0) BeginVrcSession(pid, procStart);
            }

            if (_vrcSessionPid != 0 && !_vrcSessionHandled)
                TryHandleVrcSessionStart();

            var startUtc = _vrcSessionProcStart != DateTime.MinValue
                ? _vrcSessionProcStart.ToUniversalTime()
                : _vrcSessionFirstSeen;
            _core.VrcSessions.Tick(_vrcSessionPid, startUtc);
        }
        finally { System.Threading.Interlocked.Exchange(ref _vrcCheckBusy, 0); }
    }

    private void BeginVrcSession(int pid, DateTime procStart)
    {
        _vrcSessionPid          = pid;
        _vrcSessionProcStart    = procStart;
        _vrcSessionFirstSeen    = DateTime.UtcNow;
        _vrcSessionHandled      = false;
        _vrcSessionModeResolved = false;
        _vrcSessionByUs         = false;
        _vrcSessionVr           = false;

        if (_pendingLaunch is { } pl)
        {
            bool fresh = (DateTime.UtcNow - pl.at).TotalSeconds < 180;
            if (fresh && pl.priorPid != pid)
            {
                _vrcSessionByUs         = true;
                _vrcSessionVr           = pl.vr;
                _vrcSessionModeResolved = true;
            }
            _pendingLaunch = null;
        }

        Invoke(() => _core.SendToJS("vrcRunningChanged", new { running = true }));
    }

    private void EndVrcSession()
    {
        _vrcSessionPid          = 0;
        _vrcSessionProcStart    = DateTime.MinValue;
        _vrcSessionHandled      = false;
        _vrcSessionModeResolved = false;

        _core.VrcSessions.End(DateTime.UtcNow);
        Invoke(() => _core.SendToJS("vrcRunningChanged", new { running = false }));

        CloseTrackedExtraApps();
        if (_core.Settings.CloseWithVrc)
            Invoke(() => _core.SendToJS("vrcClosed", new { }));
    }

    private void TryHandleVrcSessionStart()
    {
        if (!_vrcSessionModeResolved)
        {
            if (IsSteamVrRunning())
            {
                _vrcSessionVr = true;
                _vrcSessionModeResolved = true;
            }
            else if ((DateTime.UtcNow - _vrcSessionFirstSeen).TotalSeconds >= VrDetectGraceSec)
            {
                _vrcSessionVr = false;
                _vrcSessionModeResolved = true;
            }
            else return;
        }

        _vrcSessionHandled = true;
        bool vr    = _vrcSessionVr;
        bool byUs  = _vrcSessionByUs;
        int  pid   = _vrcSessionPid;

        Invoke(() =>
        {
            _core.SendToJS("log", new { msg = $"VRChat session detected ({(vr ? "VR" : "Desktop")}{(byUs ? ", launched by VRCNext" : "")}) — running auto-start...", color = "sec" });
            StartAutoStartApps(vr, pid);
            _core.SendToJS("vrcLaunched", new { vr });
        });
    }

    private void CloseTrackedExtraApps()
    {
        List<KeyValuePair<string, DateTime>> tracked;
        lock (_launchedLock)
        {
            tracked = _launchedExeNames.ToList();
            _launchedExeNames.Clear();
        }
        int closed = 0;
        foreach (var kv in tracked)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(kv.Key))
                {
                    try
                    {
                        if (p.HasExited) continue;
                        bool ours = true;
                        try { ours = p.StartTime >= kv.Value.AddSeconds(-5); } catch { }
                        if (!ours) continue;
                        p.Kill(entireProcessTree: true);
                        closed++;
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
        }
        if (closed > 0)
            Invoke(() => _core.SendToJS("log", new { msg = $"VRChat closed — closed {closed} startup app process(es).", color = "sec" }));
    }

#if WINDOWS
    private static string? FindSteamExe()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam")
                         ?? Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Valve\Steam");
            var installPath = key?.GetValue("InstallPath") as string;
            if (!string.IsNullOrEmpty(installPath))
            {
                var exe = Path.Combine(installPath, "steam.exe");
                if (File.Exists(exe)) return exe;
            }
        }
        catch { }
        foreach (var candidate in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam", "steam.exe"),
            @"C:\Program Files\Steam\steam.exe"
        })
        {
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
#endif

    private static bool AnyProcessAlive(string name)
    {
        bool alive = false;
        foreach (var p in Process.GetProcessesByName(name))
        {
            try { if (!alive && !p.HasExited) alive = true; }
            catch { }
            finally { p.Dispose(); }
        }
        return alive;
    }

    public static bool IsVrcRunning()
    {
        try
        {
            if (AnyProcessAlive("VRChat")) return true;
#if !WINDOWS
            if (AnyProcessAlive("VRChat.exe")) return true;
#endif
            return false;
        }
        catch { return false; }
    }

    public static bool IsSteamVrRunning()
    {
        try
        {
            return AnyProcessAlive("vrserver")
                || (OperatingSystem.IsLinux() && AnyProcessAlive("vrcompositor-launcher"));
        }
        catch { return false; }
    }

    private static (int pid, DateTime started) GetVrcProcInfo()
    {
        try
        {
            int bestPid = 0;
            var bestStart = DateTime.MinValue;
            void Scan(string name)
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try
                    {
                        if (p.HasExited) continue;
                        DateTime st;
                        try { st = p.StartTime; } catch { st = DateTime.MinValue; }
                        if (bestPid == 0 || (st != DateTime.MinValue && (bestStart == DateTime.MinValue || st < bestStart)))
                        {
                            bestPid = p.Id;
                            bestStart = st;
                        }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            Scan("VRChat");
#if !WINDOWS
            Scan("VRChat.exe");
#endif
            return (bestPid, bestStart);
        }
        catch { return (0, DateTime.MinValue); }
    }

    // WebSocket lifecycle

    public void StopWebSocket()
    {
        _wsService?.Stop();
    }

    public void StartWebSocket()
    {
        var (auth, tfa) = _core.VrcApi.GetCookies();
        if (string.IsNullOrEmpty(auth)) return;

        _wsService?.Dispose();
        _wsService = new VRChatWebSocketService();

        // Wire all friend-related WebSocket events to FriendsController
        _friends.WireWebSocket(_wsService);

        // Wire all notification-related WebSocket events to NotificationsController
        _notifications.WireWebSocket(_wsService);

        _wsService.AuthExpiredSuspected += (_, _) => Invoke(() => OnAuthExpired?.Invoke());
        _wsService.OwnLocationChanged += (_, _) =>
        {
            if (_core.VrcApi.IsLoggedIn)
                _ = Task.Delay(3000).ContinueWith(_ => _instance.GetCurrentInstanceAsync());
        };

        _wsService.OwnUserUpdated += (_, _) =>
        {
            if (!_core.VrcApi.IsLoggedIn) return;
            _ = Task.Run(async () =>
            {
                var prevAvatar = _core.VrcApi.CurrentAvatarId ?? "";
                var full = await _core.Auth.RefreshCurrentUserAsync();
                if (full != null)
                {
                    var newAvatar = full["currentAvatar"]?.ToString() ?? "";
                    if (_core.Settings.VrcndbSyncWears && !string.IsNullOrEmpty(prevAvatar)
                        && !string.IsNullOrEmpty(newAvatar) && newAvatar != prevAvatar)
                        PopularityReporter.Report(newAvatar, "client", "wear");
                    Invoke(() => OnOwnUserUpdated?.Invoke(full));
                }
            });
        };

        _wsService.Connected += (_, _) =>
        {
            Invoke(() =>
            {
                _core.SendToJS("wsStatus", new { connected = true });
                _core.SendToJS("log", new { msg = "[WS] Connected to pipeline.vrchat.cloud", color = "ok" });
            });
        };

        _wsService.Disconnected += (_, _) =>
        {
            Invoke(() =>
            {
                _core.SendToJS("wsStatus", new { connected = false });
                _core.SendToJS("log", new { msg = "[WS] Disconnected — reconnecting...", color = "warn" });
            });
        };

        _wsService.ConnectError += (_, err) =>
        {
            Invoke(() => _core.SendToJS("log", new { msg = $"[WS] Error: {err}", color = "err" }));
            if (!err.StartsWith("No data for") && _core.VrcApi.IsLoggedIn)
            {
                _ = _friends.RefreshFriendsAsync(true);
                _ = _notifications.GetNotificationsAsync();
            }
        };

        _wsService.Start(auth, tfa ?? "", () =>
        {
            var (a, t) = _core.VrcApi.GetCookies();
            return (a ?? "", t ?? "");
        });
    }

    public void Dispose()
    {
        _wakeTimer?.Dispose();
        _wakeTimer = null;
        _vrcMonitorTimer?.Dispose();
        _vrcMonitorTimer = null;
        try { _vcProcess?.Kill(entireProcessTree: true); } catch { }
        _wsService?.Dispose();
    }

    // Photino compatibility shim
    private static void Invoke(Action action) => action();
}
