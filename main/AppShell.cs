using Photino.NET;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using System.Threading.Channels;
using VRCNext.Services;
using VRCNext.Services.Helpers;

namespace VRCNext;

public partial class AppShell
{
    // Fields

    private PhotinoWindow _window = null!;
    private string _thumbCacheDir = "";
    private string _customThemesDir = "";
    private int _httpPort;
    private System.Net.HttpListener? _httpListener;
    private readonly object _startupDiagnosticLock = new();
    private string _startupDiagnosticPath = "";
    private sealed class StartupTrafficCounter { public long Count; }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, StartupTrafficCounter> _startupTraffic = new();
    private System.Threading.Timer? _startupTrafficTimer;
    private int _startupTrafficEnabled;
    private long _startupLastHeartbeatUtcTicks;
    private System.Threading.Timer? _uptimeTimer2;
    private System.Threading.Timer? _worldStatsTimer;
    private System.Threading.Timer? _apiHealthTimer;
    private System.Threading.Timer? _memDiagTimer;
    private int _worldStatsOffsetMin; // random 0-10 min offset per session
    private bool _minimized;
    private System.Threading.Timer? _vrcCacheTimer;
    private readonly HashSet<string> _vrcCacheScanned = new();
    private System.Threading.Timer? _amplitudeTimer;
    private string _amplitudePath = "";
    private string _amplitudeLast = "";
    private byte[] _amplitudeBuf = Array.Empty<byte>();
    private byte[] _amplitudeLastBytes = Array.Empty<byte>();
    private int _amplitudeLastLen = -1;
    private int _amplitudePolling;
    private static readonly System.Text.RegularExpressions.Regex _rxAvatarId = new(
        @"avtr_[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        System.Text.RegularExpressions.RegexOptions.Compiled);
    private string? _pendingDeepLink;
    private bool _deepLinkReady;
    private readonly CancellationTokenSource _deepLinkCts = new();
    private StreamWriter? _activityLogWriter;
    private string _activityLogPath = "";
    private string _activityLogDir  = "";

    private readonly AppSettings _settings;
    private readonly WebhookService _webhook = new();
    private readonly FileWatcherService _fileWatcher = new();
    private readonly VRChatApiService _vrcApi = new();
    private readonly VRChatLogWatcher _logWatcher = new();
    // Domain controllers
    private CoreLibrary _core = null!;
    private AuthController _authCtrl = null!;
    private FriendsController _friends = null!;
    private FriendFetchController _friendFetch = null!;
    private InstanceController _instance = null!;
    private NotificationsController _notifications = null!;
    private GroupsController _groups = null!;
    private PhotosController _photos = null!;
    private TimelineController _timelineCtrl = null!;
    private VROverlayController _vroCtrl = null!;
    private SpaceFlightController _sfCtrl = null!;
    private SpaceTurnController _stCtrl = null!;
    private SpaceWalkController _swCtrl = null!;
    private FrameShotController _fsCtrl = null!;
    private DiscordController _discordCtrl = null!;
    private ChatboxController _chatboxCtrl = null!;
    private VoiceFightController _vfCtrl = null!;
    private KikitanXDController _kxdCtrl = null!;
    private AvatarScalingController _asCtrl = null!;
    private RelayController _relayCtrl = null!;
    private SnipeController _snipeCtrl = null!;
    private ActionFlowController _afCtrl = null!;
    private StatusScheduleController _ssCtrl = null!;
    private VRCNPlusController _vrcnPlusCtrl = null!;
    private WindowController _windowCtrl = null!;
    private readonly CacheHandler _cache = new();
    // DB services live in CoreLibrary and are accessed via _core.TimeEngine, _core.PhotoPlayersStore and _core.Timeline.
    private readonly UpdateService _updateService = new();
    private readonly MemoryTrimService _memTrim = new();

    private void MigrateAudioDeviceSelections()
    {
        var changed = false;
        var tts = VRCNext.Services.Helpers.AudioDeviceManager.TryMigrateLegacy(false,
            VRCNext.Services.Helpers.AudioSelection.From(_settings.VroTtsDeviceId, _settings.VroTtsDeviceName));
        if (tts.Mode == VRCNext.Services.Helpers.AudioSelectionMode.Endpoint && _settings.VroTtsDeviceId.Length == 0)
        {
            _settings.VroTtsDeviceId = tts.EndpointId;
            _settings.VroTtsDeviceName = tts.DisplayName;
            changed = true;
        }
        var fsOut = VRCNext.Services.Helpers.AudioDeviceManager.TryMigrateLegacy(false,
            VRCNext.Services.Helpers.AudioSelection.From(_settings.FsOutputDeviceId, _settings.FsOutputDevice));
        if (fsOut.Mode == VRCNext.Services.Helpers.AudioSelectionMode.Endpoint && _settings.FsOutputDeviceId.Length == 0)
        {
            _settings.FsOutputDeviceId = fsOut.EndpointId;
            _settings.FsOutputDevice = fsOut.DisplayName;
            changed = true;
        }
        if (changed) _settings.Save();
    }
    private readonly Channel<string> _jsQueue = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
#if WINDOWS
    private WindowsTrayService? _trayService;
#else
    private LinuxSystemTrayService? _trayService;
    private int _lastNormalW, _lastNormalH;
    private int _lastNormalX = -1, _lastNormalY = -1;
    private bool _lastMaximized;
#endif

    // VR overlay world name+thumb cache (worldId → name, localUrl)
    private readonly Dictionary<string, (string name, string thumb)> _vrWorldCache = new();

    // Helpers

    private static void Invoke(Action action) => action();
    private static T Invoke<T>(Func<T> func) => func();


    // Helper: always returns ISO 8601 date string from a JToken
    private static string IsoDate(JToken? t)
    {
        if (t == null) return "";
        if (t.Type == JTokenType.Date)
            return t.Value<DateTime>().ToUniversalTime().ToString("o");
        return t.ToString();
    }

    // Loads the inventory cache JSON, sets the value at <paramref name="path"/> (dot-separated)..
    private void InvCacheSaveSection(string path, object value)
    {
        try
        {
            var root = (_cache.LoadRaw(CacheHandler.KeyInventory) as JObject) ?? new JObject();
            var parts = path.Split('.');
            JObject node = root;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (node[parts[i]] is not JObject child)
                {
                    child = new JObject();
                    node[parts[i]] = child;
                }
                node = child;
            }
            node[parts[^1]] = JToken.FromObject(value);
            _cache.Save(CacheHandler.KeyInventory, root);
        }
        catch (Exception ex) { CrashHandler.WriteEntry("InvCacheSaveSection", ex); }
    }

    // Permini loader

    private void LoadPerminiList()
    {
        try
        {
            var raw = _cache.LoadRaw(CacheHandler.KeyPermini);
            if (raw is Newtonsoft.Json.Linq.JArray arr)
            {
                foreach (var item in arr.OfType<Newtonsoft.Json.Linq.JObject>())
                {
                    var uid = item["userId"]?.ToString();
                    if (!string.IsNullOrEmpty(uid))
                        _core.PerminiList[uid] = new CoreLibrary.PerminiEntry
                        {
                            AllowActive     = item["allowActive"]?.Value<bool>() ?? false,
                            AllowAskMe      = item["allowAskMe"]?.Value<bool>()  ?? false,
                            AllowDnD        = item["allowDnD"]?.Value<bool>()    ?? false,
                            ScheduleEnabled = item["scheduleEnabled"]?.Value<bool>() ?? false,
                            Start           = item["start"]?.ToString() ?? "09:00",
                            End             = item["end"]?.ToString()   ?? "17:00",
                            Days            = (item["days"] as Newtonsoft.Json.Linq.JArray)?
                                                  .Select(d => d.Value<int>()).ToList() ?? new(),
                        };
                }
            }
        }
        catch { }
    }

    // Constructor

    public AppShell(string[] args)
    {
        _settings = AppSettings.Load();
        MigrationHelper.MigrateFavorites(_settings);           // silently moves Favorites → favorited_images.json
        MigrationHelper.MigrateCachesToSubdir();               // moves 5 cache JSONs from root → Caches/
        MigrationHelper.MigrateBuiltInDashboardTheme(_settings); // removes AppData copy; now hardcoded in index.html
        MigrationHelper.MigrateAutoStartShortcuts(_settings);
        MigrationHelper.MigrateAutoStartApps(_settings);
        if (_settings.MemoryTrimEnabled) _memTrim.SetEnabled(true);
        MigrateAudioDeviceSelections();
        WindowsFixes.Log = s => SendToJS("log", new { msg = s, color = "sec" });
        VRCNext.Services.AvtrdbResolver.Log = s => SendToJS("log", new { msg = s, color = "sec" });
        VRCNext.Services.IcuResolver.Log    = s => SendToJS("log", new { msg = s, color = "sec" });
        VRCNext.Services.VrcndbResolver.Log = s => SendToJS("log", new { msg = s, color = "sec" });
        WindowsFixes.SetEnabled(_settings.MediaFixEnabled);
        VRCNext.Services.Helpers.TtsService.Log         = s => SendToJS("log", new { msg = s, color = "sec" });
        VRCNext.Services.Helpers.EdgeTtsService.Log     = s => SendToJS("log", new { msg = s, color = "sec" });
        VRCNext.Services.Helpers.AudioDeviceManager.Log = s => SendToJS("log", new { msg = s, color = "sec" });

        // Ensure at least one primary account exists for fresh installs or corrupted settings.
        if (_settings.Accounts.Count == 0) _settings.EnsurePrimaryAccount();
        // Set the DB path from the active account before loading any DB services.
        try { Database.SetActiveAccount(_settings.ActiveAccount); }
        catch (InvalidOperationException)
        {
            // Active account had an invalid UserId so we defensively fall back to the primary.
            _settings.ActiveAccountId = _settings.EnsurePrimaryAccount().AccountId;
            Database.SetActiveAccount(_settings.PrimaryAccount);
        }
        // Route per-account JSON caches under Accounts/{userId}/Caches/ for secondary accounts.
        CacheHandler.SetActiveAccount(_settings.ActiveAccount);

        _minimized = args.Contains("--minimized");
        _pendingDeepLink = Array.Find(args, a => a.StartsWith(DeepLinkService.Scheme + "://", StringComparison.OrdinalIgnoreCase));
        LoadDeletedAvatarsCache();

        // Create shared service container and domain controllers
        _core = new CoreLibrary(
            _vrcApi, _logWatcher, _settings, _cache,
            _webhook, _fileWatcher, _memTrim, _updateService,
            (type, payload) => SendToJS(type, payload));
        // Initialize DB services through the same path used by account switching.
        _core.LoadDatabaseServices();
        _ = MigrationHelper.MigrateUserTrackingCountsAsync(_settings,
            pct => _core?.SendToJS("dbMigrationProgress", new { percent = pct })); // backfill first_meet_date + meet_again_count in background
        _ = MigrationHelper.MigrateEventPlayerSessionsAsync(_settings,
            pct => _core?.SendToJS("dbMigrationProgress", new { percent = pct })); // convert event_players to JSON session arrays
        _ = MigrationHelper.CleanDuplicateFriendRemovedAsync(_settings);
        _core.IsVrcRunning = RelayController.IsVrcRunning;
        _core.IsSteamVrRunning = RelayController.IsSteamVrRunning;
        _core.DispatchMessage = rawMsg => OnWebMessage(rawMsg);
        _core.AvtrdbSubmit        = id => { QueueAvtrdbSubmit(id); QueueAvtrIcuSubmit(id); };
        _core.VrcndbSubmit        = id => QueueVrcndbSubmit(id);
        _core.PrefetchSharedContent = () => PrefetchSharedContentAsync();
#if WINDOWS
        _core.LoadPage = path => _window.Load(path);
#else
        _core.LoadPage = path => _window.Load(FrontendHttpUrl(path));
#endif
#if WINDOWS
        _memTrim.OnTrim = () => { _core.TrimCaches(); _core.VrOverlay?.TrimMemory(); };
#else
        _memTrim.OnTrim = () => _core.TrimCaches();
#endif
        _friends = new FriendsController(_core);
        _friendFetch = new FriendFetchController(_core, _friends);
        _instance = new InstanceController(_core, _friends);
        _notifications = new NotificationsController(_core, _friends, _instance);
        _groups = new GroupsController(_core, _friends);
        _photos = new PhotosController(_core, _friends, _instance);
        _timelineCtrl = new TimelineController(_core, _friends, _instance, _photos);
        _vroCtrl = new VROverlayController(_core, _friends);
        _sfCtrl = new SpaceFlightController(_core, _vroCtrl);
        _stCtrl = new SpaceTurnController(_core, _vroCtrl);
        _swCtrl = new SpaceWalkController(_core, _vroCtrl);
#if WINDOWS
        _core.SpeakToast = (evType, name, text) => _vroCtrl.SpeakToast(evType, name, text);
#endif
        _fsCtrl = new FrameShotController(_core, _vroCtrl, _photos);
        _discordCtrl = new DiscordController(_core, _instance, _vroCtrl);
        _chatboxCtrl = new ChatboxController(_core, _vroCtrl);
        _vfCtrl = new VoiceFightController(_core, _vroCtrl);
        _kxdCtrl = new KikitanXDController(_core);
        _asCtrl = new AvatarScalingController(_core);
        _snipeCtrl = new SnipeController(_core);
        _afCtrl = new ActionFlowController(_core);
        _ssCtrl = new StatusScheduleController(_core);
        _vrcnPlusCtrl = new VRCNPlusController(_core);
#if WINDOWS
        _afCtrl.TrayServiceProvider = () => _trayService;
#endif
        _relayCtrl = new RelayController(_core, _friends, _instance, _notifications, _vroCtrl);
        _ssCtrl.Start();
        _windowCtrl = new WindowController(_core);
#if WINDOWS
        WindowController.OnMinimized = () => _memTrim.TrimNow();
#endif
        _core.OnTraySettingChanged = (enabled, autoHide) => ApplyTraySetting(enabled, autoHide);
        _authCtrl = new AuthController(_core, _friends, _instance, _photos, _relayCtrl, _groups, _discordCtrl);
        _core.LogSelfProfile = (kind, oldValue, newValue, timestamp) => _authCtrl.LogSelfProfileEvent(kind, oldValue, newValue, timestamp);
        _relayCtrl.OnOwnUserUpdated = user =>
        {
            _authCtrl.SendVrcUserData(user);
            _vrcnPlusCtrl.OnOwnUserKnown(user?["id"]?.ToString() ?? "");
        };
        _core.PushDiscordPresence = () => _discordCtrl.PushPresence();
#if WINDOWS
        _vroCtrl.OnToolToggle    = ToggleToolFromOverlay;
        _vroCtrl.OnVrScaleChange = delta => _asCtrl.ApplyVrScaleDelta(delta);
#endif
        _vroCtrl.GetToolStates = () => (
            _discordCtrl.IsConnected,
            _vfCtrl.IsRunning,
            _kxdCtrl.IsRunning,
            _sfCtrl.IsConnected,
            _relayCtrl.IsRunning,
            _chatboxCtrl.IsEnabled,
            _fsCtrl.IsConnected,
            _stCtrl.IsConnected,
            _swCtrl.IsConnected);
        _fileWatcher.NewFile += _photos.OnNewFile;
        _ = SQLiteMigrator.PruneOrphanedTimelinePhotosAsync(
            _core.Timeline,
            pct => _core.SendToJS("dbMigrationProgress", new { percent = pct }),
            id  => _core.SendToJS("timelineEventDeleted", new { id }));
        _ = SQLiteMigrator.RepairEventPlayerSessionsAsync(
            _settings,
            _core.Timeline,
            pct => _core.SendToJS("dbMigrationProgress", new { percent = pct }));
        _ = SQLiteMigrator.AddTimelineIndexesAsync(
            _settings,
            pct => _core.SendToJS("dbMigrationProgress", new { percent = pct }));
        _ = SQLiteMigrator.RepairRewindHistoryAsync(
            _settings,
            () => _core.Timeline,
            _core.VrcSessions,
            pct => _core.SendToJS("dbMigrationProgress", new { percent = pct }));

        // Permini — load persisted list into memory
        LoadPerminiList();

#if WINDOWS
        // System tray
        _trayService = new WindowsTrayService();
        _trayService.OnShowWindow = () => _windowCtrl.ToggleWindowVisibility();
        _trayService.OnStatusChange = status =>
        {
            var currentDesc = _vrcApi.CurrentUserRaw?["statusDescription"]?.ToString() ?? "";
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(new { action = "vrcUpdateStatus", status, statusDescription = currentDesc });
            _ = OnWebMessage(json);
        };
        _trayService.OnClose = () =>
        {
            WindowController.AllowNextClose();
            try { _window.Close(); } catch { }
        };
        _trayService.OnLaunchVRChat = vr =>
        {
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(new { action = "vrcLaunchAndJoin", location = "", vr });
            _ = OnWebMessage(json);
        };
        _trayService.IsVrcRunning = RelayController.IsVrcRunning;
        _trayService.ImageDownloader = async url =>
        {
            return await _vrcApi.GetHttpClient().GetByteArrayAsync(url);
        };
        _trayService.OnReady = () => ApplyTraySetting(_settings.MinimizeToTray, _settings.MinimizeToTray);
        _trayService.OnUnavailable = message =>
        {
            _windowCtrl.SetHideFromTaskbar(false);
            if (_windowReady.Task.IsCompleted && _core.Window != null)
            {
                try { _windowCtrl.BringToFront(); } catch { }
            }
            _core.SendToJS("log", new { msg = $"{message} Closing to tray has been disabled.", color = "warn" });
        };
        _trayService.Initialize();
        _trayService.SetVisible(_settings.MinimizeToTray);
        _core.OnTrayUserUpdate = UpdateTrayUser;
        _core.OnTrayLoggedOut = () => _trayService?.SetLoggedIn(false);
        _core.OnTrayThemeUpdate = colors => _trayService?.UpdateTheme(colors);
#else
        _trayService = new LinuxSystemTrayService();
        _trayService.OnShowWindow = () => _windowCtrl.ToggleWindowVisibility();
        _trayService.OnStatusChange = status =>
        {
            var currentDesc = _vrcApi.CurrentUserRaw?["statusDescription"]?.ToString() ?? "";
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(new { action = "vrcUpdateStatus", status, statusDescription = currentDesc });
            _ = OnWebMessage(json);
        };
        _trayService.OnLaunchVRChat = vr =>
        {
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(new { action = "vrcLaunchAndJoin", location = "", vr });
            _ = OnWebMessage(json);
        };
        _trayService.IsVrcRunning = RelayController.IsVrcRunning;
        _core.OnTrayUserUpdate = UpdateTrayUser;
        _core.OnTrayLoggedOut = () => _trayService?.SetLoggedIn(false);
        _trayService.OnReady = () => ApplyTraySetting(_settings.MinimizeToTray, _settings.MinimizeToTray);
        _trayService.OnStatus = message => _core.SendToJS("log", new { msg = message, color = "warn" });
        _trayService.OnUnavailable = message =>
        {
            _windowCtrl.SetHideFromTaskbar(false);
            _windowCtrl.ShowWindow();
            _core.SendToJS("log", new { msg = $"{message} Closing to tray has been disabled.", color = "warn" });
        };
        _trayService.OnClose = () =>
        {
            WindowController.AllowNextClose();
            try { _window.Close(); } catch { }
        };
#endif
    }

    // Run

    public void Run()
    {
        StartHttpListener();
        _core.HttpPort = _httpPort;
        _core.HttpCorsToken = _httpCorsToken;

        DeepLinkService.RegisterProtocol();
        DeepLinkService.StartServer(OnPipeMessage, _deepLinkCts.Token);

        VRCNext.Services.Helpers.ImageCacheHelper.Initialize(_vrcApi.GetHttpClient());
        VRCNext.Services.Helpers.PermafailHelper.Initialize();
        VRCNext.Services.Helpers.ImageCacheHelper.Port            = _httpPort;
        VRCNext.Services.Helpers.ImageCacheHelper.LimitGb         = _settings.ImgCacheLimitGb;
        VRCNext.Services.Helpers.ImageCacheHelper.OptimizeEnabled = _settings.ImgCacheOptimizeEnabled;
        VRCNext.Services.Helpers.ImageCacheHelper.Log             = (msg, color) => _core.SendToJS("log", new { msg, color });

        _thumbCacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VRCNext", "ThumbCache");
        Directory.CreateDirectory(_thumbCacheDir);
        _activityLogDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VRCNext", "Logs");
        Directory.CreateDirectory(_activityLogDir);
        _startupDiagnosticPath = Path.Combine(
            _activityLogDir, $"vrcn-startup-diagnostics-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");
        WriteStartupDiagnostic("TEMP startup diagnostics enabled");
        _customThemesDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VRCNext", "custom-themes");
        Directory.CreateDirectory(_customThemesDir);
        _core.CustomThemesDir = _customThemesDir;
        SeedBuiltInThemes();
        var logFileName = $"vrcn-log-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt";
        _activityLogPath = Path.Combine(_activityLogDir, logFileName);
        try { _activityLogWriter = new StreamWriter(_activityLogPath, append: false, System.Text.Encoding.UTF8) { AutoFlush = true }; } catch { }
        try
        {
            foreach (var old in Directory.GetFiles(_activityLogDir, "vrcn-log-*.txt")
                         .OrderByDescending(f => f)
                         .Skip(10))
                File.Delete(old);
        }
        catch { }

        _core.GetVirtualMediaUrl = _photos.GetVirtualMediaUrl;

        var frontend  = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "frontend");
        var startPage = _settings.SetupComplete
            ? Path.Combine(frontend, "index.html")
            : Path.Combine(frontend, "setup", "setup.html");
        if (!File.Exists(startPage)) startPage = Path.Combine(frontend, "index.html");
        if (_settings.SetupComplete) _authCtrl.PrefetchSessionResume();
#if !WINDOWS
        // WebKitGTK blocks fetch() on file:// pages, so the frontend is served
        // through the local HttpListener instead.
        var startUrl = FrontendHttpUrl(startPage);
#endif

        int uptimeTick = 0;
        int vfMeterPct  = -1;
        int kxdMeterPct = -1;
        static int MeterPct(float level) =>
            (int)MathF.Round(Math.Clamp(level, 0f, 1f) * 100f, MidpointRounding.AwayFromZero);
        _uptimeTimer2 = new System.Threading.Timer(_ =>
        {
            if (_vfCtrl.IsRunning)
            {
                var pct = MeterPct(_vfCtrl.MeterLevel);
                if (pct != vfMeterPct)
                {
                    vfMeterPct = pct;
                    SendToJS("vfMeter", new { level = pct / 100f });
                }
            }
            else vfMeterPct = -1;
            if (_kxdCtrl.IsRunning)
            {
                var pct = MeterPct(_kxdCtrl.MeterLevel);
                if (pct != kxdMeterPct)
                {
                    kxdMeterPct = pct;
                    SendToJS("kxdMeter", new { level = pct / 100f });
                }
            }
            else kxdMeterPct = -1;
            if (Interlocked.Increment(ref uptimeTick) % 10 == 0 && _relayCtrl.IsRunning)
                SendToJS("uptimeTick", (DateTime.Now - _relayCtrl.RelayStart).ToString(@"hh\:mm\:ss"));
        }, null, 100, 100);

        _vrcCacheTimer = new System.Threading.Timer(_ =>
        {
            if (!_settings.VrcndbSubmitAvatars) return;
            try { VRCNext.Services.Helpers.VrcCacheScanner.Scan(_vrcCacheScanned, id => QueueVrcndbSubmit(id)); }
            catch (Exception ex) { CrashHandler.WriteEntry("VrcCacheScanner.Scan", ex); }
        }, null, 15_000, 120_000);

        StartAmplitudePolling();

        _memDiagTimer = new System.Threading.Timer(_ =>
        {
            try
            {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                    System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                var w = _activityLogWriter;
                if (w == null) return;
                var jsDepth   = _jsQueue.Reader.CanCount ? _jsQueue.Reader.Count : -1;
                var profiles  = _core.PlayerProfileCache.Count;
                var worlds    = _core.World.CachedWorldCount;
                var friendsKb = Interlocked.Read(ref _lastFriendsPayloadBytes) / 1024;
                var heapMb    = GC.GetTotalMemory(false) / (1024 * 1024);
                var wsMb      = Environment.WorkingSet / (1024 * 1024);
                var friendsSkipped = Interlocked.Read(ref _skippedFriendsPushes);
                w.WriteLine($"{DateTime.Now:HH:mm:ss}  [MEMDIAG] jsQueue={jsDepth} profiles={profiles} worldCache={worlds} lastFriendsPayload={friendsKb}KB friendsSkipped={friendsSkipped} gcHeap={heapMb}MB workingSet={wsMb}MB");
            }
            catch { }
        }, null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));

        _worldStatsOffsetMin = new Random().Next(0, 11);
        _worldStatsTimer = new System.Threading.Timer(async _ =>
        {
            await CollectWorldStatsAsync();
            ScheduleNextWorldStats();
        }, null, Timeout.Infinite, Timeout.Infinite);
        ScheduleNextWorldStats();

        // VRChat API health 
        _apiHealthTimer = new System.Threading.Timer(async _ =>
        {
            try { await FetchApiHealthAsync(); } catch { }
        }, null, TimeSpan.FromSeconds(8), TimeSpan.FromMinutes(5));

        int startW = _settings.RememberWindowSize && _settings.SavedWindowWidth  >= 100
            ? _settings.SavedWindowWidth  : 1100;
        int startH = _settings.RememberWindowSize && _settings.SavedWindowHeight >= 100
            ? _settings.SavedWindowHeight : 700;
        var (defaultX, defaultY) = WindowController.GetCenteredLocation(startW, startH);
        int startX = defaultX, startY = defaultY;
        if (_settings.RememberWindowPosition && _settings.SavedWindowX >= 0)
        {
#if WINDOWS
            if (System.Windows.Forms.Screen.AllScreens.Any(s =>
                s.WorkingArea.IntersectsWith(
                    new System.Drawing.Rectangle(_settings.SavedWindowX, _settings.SavedWindowY, startW, startH))))
            {
                startX = _settings.SavedWindowX;
                startY = _settings.SavedWindowY;
            }
#else
            startX = _settings.SavedWindowX;
            startY = _settings.SavedWindowY;
#endif
        }

#if !WINDOWS
        // Auto-install missing GStreamer plugins required by WebKit2GTK (blank window without them)
        _ = Task.Run(EnsureLinuxGstreamer);
#endif

        var iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "frontend", "logo.png");
        var webView2DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VRCNext", "WebView2");
        Directory.CreateDirectory(webView2DataDir);

        var windowBuilder = new PhotinoWindow()
            .SetTitle("VRCNext")
            .SetLogVerbosity(0)
            .SetUseOsDefaultSize(false)
            .SetSize(startW, startH)
            .SetMinSize(900, 540)
            .SetChromeless(OperatingSystem.IsWindows())
            .SetResizable(true)
            .SetUseOsDefaultLocation(false)
            .SetLeft(startX)
            .SetTop(startY)
            .SetTemporaryFilesPath(webView2DataDir)
            .SetZoom(Math.Clamp(_settings.GuiZoom, 50, 200))
#if WINDOWS
            .SetBrowserControlInitParameters(BuildChromiumFlags(_settings))
            .SetCompositionHosting(_settings.MultiTaskMode && _settings.OpenModalsInNewWindow)
            .SetBackgroundTimerThrottling(false)
            .SetAutoSuspendOnMinimize(_settings.ReducedBackgroundUsage
                ? Photino.NET.PhotinoSuspendableResources.Rendering | Photino.NET.PhotinoSuspendableResources.Gpu
                : Photino.NET.PhotinoSuspendableResources.None)
#endif
#if !WINDOWS
            .SetBrowserControlInitParameters(OperatingSystem.IsLinux() ? "{\"photino.cacheModel\":\"documentBrowser\",\"photino.memoryLimitMB\":1536}" : null!)
            .RegisterWindowClosingHandler((_, _) => _windowCtrl.HandleWindowClosing())
#endif
            .RegisterWindowCreatedHandler((_, _) => _windowReady.TrySetResult())
            .RegisterWebMessageReceivedHandler((_, message) => { _ = OnWebMessage(message); });
        if (File.Exists(iconPath)) windowBuilder.SetIconFile(iconPath);
#if WINDOWS
        _window = windowBuilder.Load(startPage);
#else
        _lastNormalW = startW;
        _lastNormalH = startH;
        _lastNormalX = startX;
        _lastNormalY = startY;
        windowBuilder.RegisterSizeChangedHandler((_, sz) =>
        {
            try
            {
                if (_window == null) return;
                _lastMaximized = _window.Maximized;
                if (!_lastMaximized && sz.Width >= 100)
                {
                    _lastNormalW = sz.Width;
                    _lastNormalH = sz.Height;
                }
            }
            catch { }
        });
        windowBuilder.RegisterLocationChangedHandler((_, pt) =>
        {
            try
            {
                if (_window != null && !_window.Maximized)
                {
                    _lastNormalX = pt.X;
                    _lastNormalY = pt.Y;
                }
            }
            catch { }
        });
        _window = windowBuilder.Load(startUrl);
#endif
        _core.Window = _window;
        _ = RunJsDispatcherAsync();
        _ = RunAutoBackupsAsync();
    #if !WINDOWS
        EfficiencyModeService.OnLog += message => _core.SendToJS("log", new { msg = message, color = "warn" });
    #endif
        EfficiencyModeService.Apply(_settings.EfficiencyMode);

        if (_minimized) _window.SetMinimized(true);
        _window.WaitForClose();
        OnClose();
    }

#if WINDOWS
    private static string BuildChromiumFlags(AppSettings s)
    {
        var flags = new System.Text.StringBuilder();
        if (!s.GpuAcceleration)    flags.Append("--disable-gpu ");
        if (!s.GpuShaderCache)     flags.Append("--disable-gpu-shader-disk-cache ");
        flags.Append(s.V8Heap128 ? "--js-flags=\"--max-old-space-size=128 --max-semi-space-size=2\" " : "--js-flags=\"--max-old-space-size=64 --max-semi-space-size=2\" ");
        flags.Append(s.TwoRenderProcesses ? "--renderer-process-limit=2 " : "--renderer-process-limit=1 ");
        flags.Append("--disable-background-networking --disable-sync --no-first-run");
        return flags.ToString();
    }
#endif

#if !WINDOWS
    private static void EnsureLinuxGstreamer()
    {
        // WebKitGTK needs both an audio sink and Vorbis/Ogg decoders for notification sounds.
        var requiredElements = new[] { "autoaudiosink", "vorbisdec", "oggdemux" };
        var missingElements = new List<string>();
        foreach (var element in requiredElements)
        {
            try
            {
                using var check = Process.Start(new ProcessStartInfo("gst-inspect-1.0")
                {
                    Arguments = element,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                });
                if (check == null || !check.WaitForExit(3000) || check.ExitCode != 0)
                    missingElements.Add(element);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                missingElements.Add(element);
            }
        }
        if (missingElements.Count == 0) return;

        // Determine install command for the running distro
        string pkgs = "";
        if (File.Exists("/usr/bin/pacman") || File.Exists("/bin/pacman"))
            pkgs = "gst-plugins-base gst-plugins-good gst-libav";
        else if (File.Exists("/usr/bin/apt-get"))
            pkgs = "gstreamer1.0-plugins-base gstreamer1.0-plugins-good gstreamer1.0-libav";
        else if (File.Exists("/usr/bin/dnf"))
            pkgs = "gstreamer1-plugins-base gstreamer1-plugins-good";
        if (string.IsNullOrEmpty(pkgs))
        {
            Console.Error.WriteLine($"Missing GStreamer elements ({string.Join(", ", missingElements)}); install the GStreamer base and good plugin packages.");
            return;
        }

        string pm  = File.Exists("/usr/bin/pacman") || File.Exists("/bin/pacman") ? "pacman -S --noconfirm"
                   : File.Exists("/usr/bin/apt-get")                               ? "apt-get install -y"
                                                                                   : "dnf install -y";
        string cmd = $"{pm} {pkgs}";

        // Use pkexec — opens a GUI polkit dialog (no terminal needed)
        try
        {
            var proc = Process.Start(new ProcessStartInfo("pkexec")
            {
                Arguments      = $"/bin/bash -c \"{cmd}\"",
                UseShellExecute = false,
            });
            proc?.WaitForExit();
        }
        catch { }
    }
#endif

    // World stats collection, aligned to the UTC hour with a random per-device offset.

    private void ScheduleNextWorldStats()
    {
        var now = DateTime.UtcNow;
        // Target: next UTC hour + offset
        var nextHour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc).AddHours(1);
        var target = nextHour.AddMinutes(_worldStatsOffsetMin);
        // If target is in the past (e.g. offset=5 and it's :03), fire for *this* hour
        if (target <= now) target = target.AddHours(1);
        var delay = target - now;
        _worldStatsTimer?.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private static readonly System.Net.Http.HttpClient _apiHealthHttp = new() { Timeout = TimeSpan.FromSeconds(15) };

    private async Task FetchApiHealthAsync()
    {
        if (!_settings.ShowApiHealth) return;
        try
        {
            var json = await _apiHealthHttp.GetStringAsync("https://status.vrchat.com/api/v2/status.json");
            var o = JObject.Parse(json);
            _core.SendToJS("vrcApiHealth", new
            {
                indicator   = o["status"]?["indicator"]?.ToString() ?? "none",
                description = o["status"]?["description"]?.ToString() ?? "",
                updatedAt   = o["page"]?["updated_at"]?.ToString() ?? "",
            });
        }
        catch { /* keep last state when offline lol will fix later */ }
    }

    private async Task SendApiHealthDetailAsync()
    {
        var indicator   = "none";
        var description = "";
        var componentGroups = new List<object>();
        var incidents   = new List<object>();
        long onlineUsers = -1;
        double latencyMs = -1;
        try
        {
            var json = await _apiHealthHttp.GetStringAsync("https://status.vrchat.com/api/v2/summary.json");
            var o = JObject.Parse(json);
            indicator   = o["status"]?["indicator"]?.ToString() ?? "none";
            description = o["status"]?["description"]?.ToString() ?? "";
            var comps = (o["components"] as JArray ?? new JArray())
                .OrderBy(c => c["position"]?.Value<int>() ?? 0)
                .ToList();
            var byId = new Dictionary<string, JToken>();
            foreach (var c in comps)
            {
                var id = c["id"]?.ToString() ?? "";
                if (!string.IsNullOrEmpty(id)) byId[id] = c;
            }
            var ungrouped = new List<object>();
            foreach (var c in comps)
            {
                var cName = c["name"]?.ToString() ?? "";
                if (string.IsNullOrEmpty(cName)) continue;
                if (c["group"]?.Value<bool>() == true)
                {
                    var children = new List<object>();
                    foreach (var cid in c["components"] as JArray ?? new JArray())
                    {
                        if (!byId.TryGetValue(cid?.ToString() ?? "", out var child)) continue;
                        var chName = child["name"]?.ToString() ?? "";
                        if (string.IsNullOrEmpty(chName)) continue;
                        children.Add(new { name = chName, status = child["status"]?.ToString() ?? "" });
                    }
                    if (children.Count > 0)
                        componentGroups.Add(new { name = cName, components = children });
                }
                else if (string.IsNullOrEmpty(c["group_id"]?.ToString()))
                {
                    ungrouped.Add(new { name = cName, status = c["status"]?.ToString() ?? "" });
                }
            }
            if (ungrouped.Count > 0)
                componentGroups.Add(new { name = "", components = ungrouped });

            foreach (var inc in o["incidents"] as JArray ?? new JArray())
            {
                var iName = inc["name"]?.ToString() ?? "";
                if (string.IsNullOrEmpty(iName)) continue;
                incidents.Add(new { name = iName, status = inc["status"]?.ToString() ?? "" });
            }
        }
        catch { }
        var visitsSeries   = new List<double[]>();
        var latencySeries  = new List<double[]>();
        var requestsSeries = new List<double[]>();
        var errorsSeries   = new List<double[]>();
        try
        {
            var v = await _apiHealthHttp.GetStringAsync("https://d31qqo63tn8lj0.cloudfront.net/visits.json");
            var arr = JArray.Parse(v);
            if (arr.Count > 0) onlineUsers = arr[arr.Count - 1]?[1]?.Value<long>() ?? -1;
            visitsSeries = SampleHealthSeries(arr, 288);
        }
        catch { }
        try
        {
            var l = await _apiHealthHttp.GetStringAsync("https://d31qqo63tn8lj0.cloudfront.net/apilatency.json");
            var arr = JArray.Parse(l);
            if (arr.Count > 0) latencyMs = Math.Round((arr[arr.Count - 1]?[1]?.Value<double>() ?? -0.001) * 1000);
            latencySeries = SampleHealthSeries(arr, 288);
        }
        catch { }
        try
        {
            var r = await _apiHealthHttp.GetStringAsync("https://d31qqo63tn8lj0.cloudfront.net/apirequests.json");
            requestsSeries = SampleHealthSeries(JArray.Parse(r), 288);
        }
        catch { }
        try
        {
            var e = await _apiHealthHttp.GetStringAsync("https://d31qqo63tn8lj0.cloudfront.net/apierrors.json");
            errorsSeries = SampleHealthSeries(JArray.Parse(e), 288);
        }
        catch { }
        _core.SendToJS("vrcApiHealthDetail", new
        {
            indicator, description, componentGroups, incidents, onlineUsers, latencyMs,
            visits   = visitsSeries,
            latency  = latencySeries,
            requests = requestsSeries,
            errors   = errorsSeries,
        });
    }

    private static List<double[]> SampleHealthSeries(JArray arr, int maxPoints)
    {
        var list = new List<double[]>();
        if (arr.Count == 0) return list;
        var step = Math.Max(1, (int)Math.Ceiling(arr.Count / (double)maxPoints));
        for (int i = 0; i < arr.Count; i += step)
        {
            var p = arr[i];
            list.Add(new[] { p?[0]?.Value<double>() ?? 0, p?[1]?.Value<double>() ?? 0 });
        }
        var last = arr[arr.Count - 1];
        var lastTs = last?[0]?.Value<double>() ?? 0;
        if (list.Count == 0 || list[list.Count - 1][0] != lastTs)
            list.Add(new[] { lastTs, last?[1]?.Value<double>() ?? 0 });
        return list;
    }

    internal async Task CollectWorldStatsAsync()
    {
        try
        {
            if (!_vrcApi.IsLoggedIn) return;
            var worlds = await _core.World.GetMyWorldsAsync();
            foreach (var w in worlds)
            {
                var id = w["id"]?.ToString();
                if (string.IsNullOrEmpty(id)) continue;
                var active    = w["occupants"]?.Value<int>() ?? 0;
                var favorites = w["favorites"]?.Value<int>() ?? 0;
                var visits    = _core.Timeline.GetTodaysVisits(id);
                if (visits <= 0)
                    visits = (await _core.World.GetWorldFreshAsync(id))?["visits"]?.Value<int>() ?? 0;
                _core.Timeline.InsertWorldStats(id, active, favorites, visits);
            }
        }
        catch { }
    }

    // Auto-Backups

    private async Task RunAutoBackupsAsync()
    {
        await Task.Delay(8000); // let the app finish initializing

        if (_settings.DbAutoBackupEnabled &&
            (DateTime.Now - _settings.LastDbAutoBackup).TotalDays >= _settings.DbAutoBackupDays)
        {
            try
            {
                await Task.Run(() => SQLiteOptimizing.CreateBackup());
                _settings.LastDbAutoBackup = DateTime.Now;
                _settings.Save();
            }
            catch (Exception ex) { CrashHandler.WriteEntry("RunAutoBackupsAsync.Db", ex); }
        }

        if (_settings.RegBackupEnabled &&
            (DateTime.Now - _settings.LastRegBackup).TotalDays >= _settings.RegBackupDays)
        {
            try
            {
                await Task.Run(() => SQLiteOptimizing.CreateRegistryBackup());
                _settings.LastRegBackup = DateTime.Now;
                _settings.Save();
            }
            catch (Exception ex) { CrashHandler.WriteEntry("RunAutoBackupsAsync.Registry", ex); }
        }
    }

    // OnClose

    private void OnClose()
    {
        try
        {
            bool anySave = false;
#if WINDOWS
            var (lastX, lastY, lastW, lastH, wasMax) = WindowController.LastWindowPlacement;
            if (_settings.RememberWindowSize && lastW >= 100)
            {
                _settings.SavedWindowWidth     = lastW;
                _settings.SavedWindowHeight    = lastH;
                _settings.SavedWindowMaximized = wasMax;
                anySave = true;
            }
            if (_settings.RememberWindowPosition)
            {
                _settings.SavedWindowX = lastX;
                _settings.SavedWindowY = lastY;
                anySave = true;
            }
#else
            if (_settings.RememberWindowSize && _lastNormalW >= 100)
            {
                _settings.SavedWindowWidth     = _lastNormalW;
                _settings.SavedWindowHeight    = _lastNormalH;
                _settings.SavedWindowMaximized = _lastMaximized;
                anySave = true;
            }
            if (_settings.RememberWindowPosition && _lastNormalX >= 0)
            {
                _settings.SavedWindowX = _lastNormalX;
                _settings.SavedWindowY = _lastNormalY;
                anySave = true;
            }
#endif
            if (anySave) _settings.Save();
        }
        catch { }

        // Add watch dog at first Mark: Watchdog test
        CrashHandler.OnCleanShutdown();
        _relayCtrl?.Dispose();
        _fileWatcher.Dispose();
        _uptimeTimer2?.Dispose();
        _worldStatsTimer?.Dispose();
        _apiHealthTimer?.Dispose();
        _memDiagTimer?.Dispose();
        _startupTrafficTimer?.Dispose();
        _sfCtrl?.Dispose();
        _stCtrl?.Dispose();
        _swCtrl?.Dispose();
        _fsCtrl?.Dispose();
        _vfCtrl?.Dispose();
        _kxdCtrl?.Dispose();
        _asCtrl?.Dispose();
        _snipeCtrl?.Dispose();
        _afCtrl?.Dispose();
        _ssCtrl?.Dispose();
        _discordCtrl?.Dispose();
        _chatboxCtrl?.Dispose();
        _vroCtrl?.Dispose();
        _core.DisposeDatabaseServices();
        _photos.VrcPhotoWatcher?.Dispose();
        _webhook.Dispose();
        _logWatcher.Dispose();
        _memTrim.Dispose();
        _httpListener?.Stop();
        _activityLogWriter?.Dispose();
        _trayService?.Dispose();
    }

    private void ApplyTraySetting(bool enabled, bool autoHide)
    {
        _trayService?.SetVisible(enabled);
#if WINDOWS
        _trayService?.UpdateLanguage(_settings.Language);
#endif
        var trayAvailable = true;
#if WINDOWS
        trayAvailable = !enabled || _trayService?.IsReady == true;
        if (enabled && _trayService?.HasFailed == true)
            SendToJS("log", new { msg = "The Windows tray could not be started; VRCNext will remain visible when closed.", color = "warn" });
    #else
        trayAvailable = !enabled || _trayService?.IsReady == true;
        if (enabled && !trayAvailable)
            SendToJS("log", new { msg = "The Linux tray helper is not ready; VRCNext will remain visible when closed.", color = "warn" });
#endif
        _windowCtrl.SetHideFromTaskbar(enabled && trayAvailable);
        // On startup, auto-hide the window to tray immediately
        if (enabled && autoHide && trayAvailable && _windowReady.Task.IsCompleted && _core.Window != null)
            _windowCtrl.HideWindow();
    }

    private void UpdateTrayUser(string name, string status, string statusDesc, string imageUrl)
    {
        _trayService?.UpdateUserInfo(name, status, statusDesc, imageUrl);
#if WINDOWS
        var id = _core.VrcApi.CurrentUserRaw?["id"]?.ToString() ?? "";
        _core.VrOverlay?.SetSelfUser(id, ImageCacheHelper.GetUserUrl(id, imageUrl), status);
#endif
    }

    // Brings window to front and passes deep links (vrcn://)
    private void OnPipeMessage(string message)
    {
        // Reads the first word, space separates so later versions may add more
        var command = message.Split(' ')[0];
        if (command == DeepLinkService.ShowWindowCommand)
        {
            try { _windowCtrl?.BringToFront(); } catch { }
            return;
        }
        OnDeepLinkReceived(message);
    }

    // Deep links (vrcn://)

    private void OnDeepLinkReceived(string url)
    {
        var parsed = DeepLinkService.Parse(url);
        if (parsed == null) return;
#if WINDOWS
        try { _windowCtrl?.BringToFront(); } catch { }
#endif
        if (_deepLinkReady) DispatchDeepLink(url);
        else _pendingDeepLink = url;
    }

    private void FlushPendingDeepLink()
    {
        _deepLinkReady = true;
        var url = _pendingDeepLink;
        _pendingDeepLink = null;
        if (url == null) return;
        _ = Task.Run(async () => { await Task.Delay(1500); DispatchDeepLink(url); });
    }

    private void DispatchDeepLink(string url)
    {
        var parsed = DeepLinkService.Parse(url);
        if (parsed == null) return;
        if (parsed.Value.prefix == "instjoin")
        {
            SendToJS("vrcLaunchNeeded", new { location = parsed.Value.id, steamVr = RelayController.IsSteamVrRunning() });
            return;
        }
        SendToJS("openDeepLink", new { prefix = parsed.Value.prefix, id = parsed.Value.id, action = parsed.Value.action });
    }

    // Amplitude cache polling (avatar IDs) — mirrors VRC-LOG's PollWatcher(compare_contents)

    private void StartAmplitudePolling()
    {
        _amplitudePath = Path.Combine(VRCNext.Services.Helpers.VrcPathsHelper.TempDir(), "amplitude.cache");
        _amplitudeTimer = new System.Threading.Timer(_ => PollAmplitude(), null, 5_000, 100);
    }

    private void PollAmplitude()
    {
        if (!_settings.VrcndbSubmitAvatars) return;
        if (Interlocked.Exchange(ref _amplitudePolling, 1) == 1) return;
        try
        {
            if (!File.Exists(_amplitudePath)) return;
            int len = 0;
            using (var handle = File.OpenHandle(_amplitudePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                long size = RandomAccess.GetLength(handle);
                if (_amplitudeBuf.Length <= size) _amplitudeBuf = new byte[size + (size >> 2) + 4096];
                while (true)
                {
                    if (len == _amplitudeBuf.Length) Array.Resize(ref _amplitudeBuf, _amplitudeBuf.Length * 2);
                    int n = RandomAccess.Read(handle, _amplitudeBuf.AsSpan(len), len);
                    if (n == 0) break;
                    len += n;
                }
            }
            if (len == _amplitudeLastLen && _amplitudeBuf.AsSpan(0, len).SequenceEqual(_amplitudeLastBytes.AsSpan(0, len))) return;
            (_amplitudeBuf, _amplitudeLastBytes) = (_amplitudeLastBytes, _amplitudeBuf);
            _amplitudeLastLen = len;
            string text;
            using (var sr = new StreamReader(new MemoryStream(_amplitudeLastBytes, 0, len, false)))
                text = sr.ReadToEnd();
            if (text == _amplitudeLast) return;
            _amplitudeLast = text;
            if (text.Length <= 2 || !text.Contains("avtr_")) return;
            foreach (System.Text.RegularExpressions.Match m in _rxAvatarId.Matches(text))
                QueueVrcndbSubmit(m.Value);
        }
        catch { }
        finally { Volatile.Write(ref _amplitudePolling, 0); }
    }

    // SendToJS

    private const string FriendsCoalesceMarker = "\0vrcFriends";
    private readonly object _friendsCoalesceLock = new();
    private string? _pendingFriendsJson;
    private int _friendsMarkerQueued;
    private long _lastFriendsPayloadBytes;
    private int _friendsResendNeeded = 1;
    private byte[]? _lastSentFriendsHash;
    private int _lastSentFriendsLength = -1;
    private long _skippedFriendsPushes;
    private static readonly string[] FriendsStateMessagePrefixes =
    {
        "{\"type\":\"vrcFriendUpdate\"",
        "{\"type\":\"vrcFriendFacts\"",
        "{\"type\":\"vrcFriendDetail\"",
        "{\"type\":\"vrcLoggedOut\"",
    };
    private readonly TaskCompletionSource _windowReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private const int JsBatchMaxMessages = 100;

    private async Task RunJsDispatcherAsync()
    {
        await _windowReady.Task;
        var reader = _jsQueue.Reader;
        var batchMessages = OperatingSystem.IsLinux();
        var batch = new List<string>();
        await foreach (var msg in reader.ReadAllAsync())
        {
            var first = PrepareJsMessage(msg, out var hasFriends);
            if (!batchMessages)
            {
                if (first != null) SendJsMessage(first, hasFriends);
                continue;
            }
            batch.Clear();
            if (first != null) batch.Add(first);
            while (batch.Count < JsBatchMaxMessages && reader.TryRead(out var next))
            {
                var prepared = PrepareJsMessage(next, out var isFriends);
                if (prepared == null) continue;
                batch.Add(prepared);
                hasFriends |= isFriends;
            }
            if (batch.Count == 0) continue;
            SendJsMessage(batch.Count == 1 ? batch[0] : BuildJsBatch(batch), hasFriends);
        }
    }

    private string? PrepareJsMessage(string msg, out bool isFriends)
    {
        isFriends = false;
        if (!ReferenceEquals(msg, FriendsCoalesceMarker) && msg != FriendsCoalesceMarker)
        {
            if (IsFriendsStateMessage(msg)) Volatile.Write(ref _friendsResendNeeded, 1);
            return msg;
        }
        Interlocked.Exchange(ref _friendsMarkerQueued, 0);
        string json;
        lock (_friendsCoalesceLock)
        {
            if (_pendingFriendsJson == null) return null;
            json = _pendingFriendsJson;
            _pendingFriendsJson = null;
        }
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(json.AsSpan()));
        var resend = Interlocked.Exchange(ref _friendsResendNeeded, 0) != 0;
        if (!resend && _lastSentFriendsHash != null && json.Length == _lastSentFriendsLength
            && hash.AsSpan().SequenceEqual(_lastSentFriendsHash))
        {
            Interlocked.Increment(ref _skippedFriendsPushes);
            return null;
        }
        _lastSentFriendsHash = hash;
        _lastSentFriendsLength = json.Length;
        isFriends = true;
        return json;
    }

    private void SendJsMessage(string message, bool containsFriends)
    {
        try
        {
            _window.Invoke(() => _window.SendWebMessage(message));
        }
        catch (Exception ex)
        {
            if (containsFriends) Volatile.Write(ref _friendsResendNeeded, 1);
            CrashHandler.WriteEntry("RunJsDispatcherAsync", ex);
        }
    }

    private static string BuildJsBatch(List<string> messages)
    {
        var length = 32;
        foreach (var m in messages) length += m.Length + 1;
        var sb = new System.Text.StringBuilder(length);
        sb.Append("{\"type\":\"__batch\",\"payload\":[");
        for (var i = 0; i < messages.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(messages[i]);
        }
        sb.Append("]}");
        return sb.ToString();
    }

    private static bool IsFriendsStateMessage(string msg)
    {
        foreach (var prefix in FriendsStateMessagePrefixes)
            if (msg.StartsWith(prefix, StringComparison.Ordinal)) return true;
        return false;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.PropertyInfo?> _logMsgProps = new();
    private static readonly System.Text.RegularExpressions.Regex PendingRestLine =
        new(@"\[REST\] (GET|POST|PUT|DELETE|PATCH) ", System.Text.RegularExpressions.RegexOptions.Compiled);

    private void SendToJS(string type, object? payload = null)
    {
        TrackStartupTraffic("CS->JS", type);
        if (type == "log" && payload != null)
        {
            string? logMsg = null;
            try
            {
                if (payload is Newtonsoft.Json.Linq.JObject jo)
                {
                    logMsg = jo["msg"]?.ToString() ?? "";
                }
                else
                {
                    var prop = _logMsgProps.GetOrAdd(payload.GetType(), t => t.GetProperty("msg"));
                    logMsg = prop?.GetValue(payload)?.ToString() ?? "";
                }
                _activityLogWriter?.WriteLine($"{DateTime.Now:HH:mm:ss}  {logMsg}");
            }
            catch { }
            if (logMsg != null && !logMsg.Contains('\n') && !logMsg.Contains('→') && PendingRestLine.IsMatch(logMsg))
                return;
        }
        var msg = JsonConvert.SerializeObject(new { type, payload });
        if (type == "vrcFriends")
        {
            Interlocked.Exchange(ref _lastFriendsPayloadBytes, msg.Length * 2L);
            lock (_friendsCoalesceLock) _pendingFriendsJson = msg;
            if (Interlocked.CompareExchange(ref _friendsMarkerQueued, 1, 0) == 0)
                _jsQueue.Writer.TryWrite(FriendsCoalesceMarker);
        }
        else
            _jsQueue.Writer.TryWrite(msg);

#if WINDOWS
        // Forward friend timeline events to the VR wrist overlay
        if (type == "friendTimelineEvent" && payload != null && _core.VrOverlay != null)
        {
            try
            {
                var p           = Newtonsoft.Json.Linq.JObject.FromObject(payload);
                var evType      = p["type"]?.ToString() ?? "";
                var name        = p["friendName"]?.ToString() ?? "Friend";
                var worldName   = p["worldName"]?.ToString() ?? "";
                var oldValue    = p["oldValue"]?.ToString() ?? "";
                var newValue    = p["newValue"]?.ToString() ?? "";
                var friendImage = p["friendImage"]?.ToString() ?? "";
                var friendId    = p["friendId"]?.ToString() ?? "";
                var location    = p["location"]?.ToString() ?? "";

                // Build event text — null means "skip this event"
                string? evText = evType switch
                {
                    "friend_online"     => "Online (Game)",
                    "friend_offline"    => "Offline (Game)",
                    "friend_gps"        => string.IsNullOrWhiteSpace(worldName) ? null : $"→ {worldName}",
                    "friend_status"     => !string.IsNullOrEmpty(oldValue) && !string.IsNullOrEmpty(newValue)
                                           ? $"{oldValue} → {newValue}"
                                           : "Changed status",
                    "friend_statusdesc" => !string.IsNullOrEmpty(newValue) ? newValue : "Changed status text",
                    "friend_bio"        => !string.IsNullOrEmpty(newValue) ? newValue : "Updated bio",
                    "friend_added"      => "Friend added",
                    "friend_removed"    => "Removed you",
                    "friend_joined"     => "Joined your instance",
                    _                   => null   // ignore unknown events (e.g. "friend_updated")
                };
                if (evText == null) return;

                var time = DateTimeHelper.FormatTime(DateTime.Now);

                // Main overlay (wrist alerts tab) — every event, no filtering
                _core.VrOverlay.AddNotification(evType, name, evText, time, friendImage, friendId, location);

                // HMD toast — every event, cooldown inside EnqueueToast handles rapid-fire dedup
                try
                {
                    bool isFav = !string.IsNullOrEmpty(friendId) && _friends.IsFavorited(friendId);
                    _core.VrOverlay.EnqueueToast(evType, name, evText, time, friendImage, isFav, friendId);
                    _vroCtrl.SpeakToast(evType, name, evText);
                }
                catch { }
            }
            catch { }
        }
#endif
    }

#if WINDOWS
    // VR Overlay tool toggle (fired by overlay card click)

    private void ToggleToolFromOverlay(int idx)
    {
        switch (idx)
        {
            case 0: // Discord Presence
                _discordCtrl.Toggle();
                break;

            case 1: // Voice Fight
                _vfCtrl.Toggle(_vroCtrl.UpdateToolStates);
                break;

            case 2: // Kikitan XD
                _kxdCtrl.Toggle(_vroCtrl.UpdateToolStates);
                break;

            case 3: // Space Flight
                _sfCtrl.Toggle();
                break;

            case 4: // Media Relay
                _relayCtrl.ToggleRelay();
                break;

            case 5: // Custom Chatbox
                _chatboxCtrl.Toggle();
                break;

            case 6: // FrameShot
                _fsCtrl.Toggle();
                break;

            case 7: // Space Turn
                _stCtrl.Toggle();
                break;

            case 8:
                _swCtrl.Toggle();
                break;
        }
        _vroCtrl.UpdateToolStates();
    }
#endif

    // HttpListener (replaces WebView2 virtual hosts)

    private readonly List<string> _mappedHosts = new();

    private static readonly string _httpCorsToken =
        Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private void StartHttpListener()
    {
        // Try the saved port first, then scan for a free one
        var candidates = new List<int>();
        if (_settings.LocalHttpPort > 0) candidates.Add(_settings.LocalHttpPort);
        var rng = new Random();
        for (int i = 0; i < 200; i++) candidates.Add(rng.Next(49152, 65534));

        foreach (var port in candidates)
        {
            _httpListener = new System.Net.HttpListener();
            _httpListener.Prefixes.Add($"http://localhost:{port}/");
            try
            {
                _httpListener.Start();
                _httpPort = port;
                if (_settings.LocalHttpPort != port)
                {
                    _settings.LocalHttpPort = port;
                    _settings.Save();
                }
                break;
            }
            catch (System.Net.HttpListenerException) { _httpListener.Close(); }
        }
        _ = Task.Run(ServeHttpAsync);
    }

#if !WINDOWS
    private string FrontendHttpUrl(string filePath)
    {
        var frontendRoot = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "frontend");
        string rel;
        try { rel = Path.GetRelativePath(frontendRoot, Path.GetFullPath(filePath)); }
        catch { rel = "index.html"; }
        if (rel.StartsWith("..") || Path.IsPathRooted(rel)) rel = "index.html";
        rel = rel.Replace(Path.DirectorySeparatorChar, '/');
        var url = $"http://localhost:{_httpPort}/app/{rel}";
        return OperatingSystem.IsLinux() ? url + "?vrcnPlatform=linux" : url;
    }
#endif

    private static readonly Dictionary<string, string> _frontendMime = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"]  = "text/html; charset=utf-8",
        [".js"]   = "text/javascript; charset=utf-8",
        [".mjs"]  = "text/javascript; charset=utf-8",
        [".css"]  = "text/css; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".svg"]  = "image/svg+xml",
        [".png"]  = "image/png",
        [".jpg"]  = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"]  = "image/gif",
        [".webp"] = "image/webp",
        [".ico"]  = "image/x-icon",
        [".cur"]  = "image/x-icon",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"]  = "font/ttf",
        [".otf"]  = "font/otf",
        [".wav"]  = "audio/wav",
        [".mp3"]  = "audio/mpeg",
        [".ogg"]  = "audio/ogg",
        [".mp4"]  = "video/mp4",
        [".webm"] = "video/webm",
        [".txt"]  = "text/plain; charset=utf-8",
        [".md"]   = "text/plain; charset=utf-8",
        [".map"]  = "application/json; charset=utf-8",
    };

    private void WriteStartupDiagnostic(string message)
    {
        var path = _startupDiagnosticPath;
        if (string.IsNullOrEmpty(path)) return;

        lock (_startupDiagnosticLock)
        {
            File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
    }

    private void TrackStartupTraffic(string direction, string name)
    {
        if (Volatile.Read(ref _startupTrafficEnabled) == 0) return;
        var key = $"{direction} {name}";
        var counter = _startupTraffic.GetOrAdd(key, static _ => new StartupTrafficCounter());
        Interlocked.Increment(ref counter.Count);
    }

    private void StartStartupTrafficDiagnostics()
    {
        if (Interlocked.Exchange(ref _startupTrafficEnabled, 1) != 0) return;
        _startupTrafficTimer = new System.Threading.Timer(_ =>
        {
            var counts = new List<string>();
            foreach (var (name, counter) in _startupTraffic)
            {
                var count = Interlocked.Exchange(ref counter.Count, 0);
                if (count > 0) counts.Add($"{name}={count}");
            }

            var heartbeatTicks = Interlocked.Read(ref _startupLastHeartbeatUtcTicks);
            var heartbeatAge = heartbeatTicks == 0
                ? "none"
                : $"{TimeSpan.FromTicks(DateTime.UtcNow.Ticks - heartbeatTicks).TotalSeconds:F1}s";
            WriteStartupDiagnostic($"traffic window=5s webviewHeartbeatAge={heartbeatAge} messages={(counts.Count == 0 ? "none" : string.Join(",", counts))}");
        }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    private static async Task ServeFrontendAsync(System.Net.HttpListenerContext ctx, string rel)
    {
        var frontendRoot = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "frontend");
        var file = Path.GetFullPath(Path.Combine(frontendRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
        if (!file.StartsWith(frontendRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !string.Equals(file, frontendRoot, StringComparison.Ordinal))
        {
            ctx.Response.StatusCode = 403;
            return;
        }
        if (!File.Exists(file)) { ctx.Response.StatusCode = 404; return; }
        ctx.Response.ContentType = _frontendMime.TryGetValue(Path.GetExtension(file), out var mime)
            ? mime
            : "application/octet-stream";
        ctx.Response.Headers["Cache-Control"] = "no-cache";
        ctx.Response.StatusCode = 200;
        var length = new FileInfo(file).Length;
        ctx.Response.ContentLength64 = length;
        try
        {
            using var fs = File.OpenRead(file);
            await fs.CopyToAsync(ctx.Response.OutputStream);
        }
        catch (System.Net.HttpListenerException) { }
        catch (IOException) { }
    }

    private async Task ServeHttpAsync()
    {
        while (_httpListener?.IsListening == true)
        {
            try
            {
                var ctx = await _httpListener.GetContextAsync();
                _ = HandleHttpAsync(ctx);
            }
            catch (ObjectDisposedException) { break; }   // intentional shutdown
            catch { /* transient error (connection reset, OS glitch) — keep accepting */ }
        }
    }

    private async Task HandleHttpAsync(System.Net.HttpListenerContext ctx)
    {
        // Content-Security-Policy for the pages we serve: the frontend only talks to
        // our own localhost server (with a token-protected CORS allowlist), plus
        // VRChat's public file CDN for <img> thumbnails, and the youtube-nocookie
        // embed. Everything else (scripts/objects/connect) is blocked.
        ctx.Response.Headers["Content-Security-Policy"] =
            "default-src 'self' https://i.vrchat.cloud; " +
            "script-src 'self' 'unsafe-inline' 'unsafe-eval'; " +
            "img-src 'self' https://*.vrchat.cloud https://*.vrchat.com https://i.vrchat.com https://i.vrchatcloud.com; " +
            "frame-src https://www.youtube-nocookie.com; " +
            "style-src 'self' 'unsafe-inline'; " +
            "media-src 'self' https://*.vrchat.cloud; " +
            "connect-src 'self'; " +
            "object-src 'none'; base-uri 'none'";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        ctx.Response.Headers["X-Frame-Options"] = "DENY";

        var path    = ctx.Request.Url?.AbsolutePath ?? "/";
        var isThumb = ctx.Request.Url?.Query?.Contains("thumb=1") == true;
        var isFrontendRequest = path.StartsWith("/app/", StringComparison.Ordinal);
        var frontendExtension = Path.GetExtension(path);
        var isStartupResource = isFrontendRequest &&
            (frontendExtension.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
             frontendExtension.Equals(".js", StringComparison.OrdinalIgnoreCase));
        var frontendRequestTimer = isStartupResource ? Stopwatch.StartNew() : null;
        if (isStartupResource)
            WriteStartupDiagnostic($"http start {ctx.Request.HttpMethod} {path}");
        try
        {
            if (ctx.Request.HttpMethod == "OPTIONS")
            {
                ApplyCors(ctx);
                ctx.Response.Headers["Access-Control-Allow-Methods"] = "GET, HEAD, OPTIONS";
                ctx.Response.Headers["Access-Control-Allow-Headers"] = "*";
                ctx.Response.Headers["Access-Control-Max-Age"]       = "600";
                if (ctx.Request.Headers["Access-Control-Request-Private-Network"] == "true")
                    ctx.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
                ctx.Response.StatusCode = 204;
                ctx.Response.Close();
                return;
            }

            if (path == "/startup-diagnostics")
            {
                if (ctx.Request.HttpMethod != "POST" || ctx.Request.ContentLength64 > 4096)
                {
                    ctx.Response.StatusCode = ctx.Request.ContentLength64 > 4096 ? 413 : 405;
                    return;
                }

                using var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
                var message = await reader.ReadToEndAsync();
                message = message.Replace('\r', ' ').Replace('\n', ' ');
                if (message.Contains("post-loader-ui-heartbeat ", StringComparison.Ordinal))
                    Interlocked.Exchange(ref _startupLastHeartbeatUtcTicks, DateTime.UtcNow.Ticks);
                WriteStartupDiagnostic($"webview {message[..Math.Min(message.Length, 2048)]}");
                ctx.Response.StatusCode = 204;
            }
            else if (isFrontendRequest)
            {
                await ServeFrontendAsync(ctx, Uri.UnescapeDataString(path["/app/".Length..]));
            }
            else if (path.StartsWith("/imgcache/"))
            {
                var rel  = Uri.UnescapeDataString(path["/imgcache/".Length..]).Replace('/', Path.DirectorySeparatorChar);
                var imgBase = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "VRCNext", "Caches", "ImageCache");
                var file = Path.GetFullPath(Path.Combine(imgBase, rel));
                if (!file.StartsWith(imgBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = 403;
                }
                else
                {
                    var imgThumbSize = ParseImgThumbSize(ctx.Request.Url?.Query);
                    var imgCache     = ImgCacheControlFor(ctx.Request.Url?.Query);
                    if (imgThumbSize > 0) await ServeImgCacheThumbAsync(ctx, file, imgThumbSize, imgCache);
                    else await ServeFileAsync(ctx, file, imgCache);
                }
            }
            else if (path.StartsWith("/vrcphotos/"))
            {
                var file = string.IsNullOrEmpty(_photos.VrcPhotoDir) ? null
                    : ResolveUnder(_photos.VrcPhotoDir, Uri.UnescapeDataString(path["/vrcphotos/".Length..]));
                if (file == null) ctx.Response.StatusCode = 404;
                else if (isThumb) await ServeThumbAsync(ctx, file);
                else await ServeFileAsync(ctx, file);
            }
            else if (path.StartsWith("/media"))
            {
                var rest  = path["/media".Length..];
                var slash = rest.IndexOf('/');
                var file = slash > 0 && int.TryParse(rest[..slash], out var idx) && idx >= 0 && idx < _settings.WatchFolders.Count
                    ? ResolveUnder(_settings.WatchFolders[idx], Uri.UnescapeDataString(rest[(slash + 1)..]))
                    : null;
                if (file == null) ctx.Response.StatusCode = 404;
                else if (isThumb) await ServeThumbAsync(ctx, file);
                else await ServeFileAsync(ctx, file);
            }
            else if (path.StartsWith("/cursor/"))
            {
                var cursorDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "frontend", "cursor");
                var file = ResolveUnder(cursorDir, Uri.UnescapeDataString(path["/cursor/".Length..]));
                if (file == null) ctx.Response.StatusCode = 404;
                else await ServeFileAsync(ctx, file);
            }
            else if (path.StartsWith("/builtinthemes/"))
            {
                var file = ResolveUnder(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "frontend", "custom-themes"),
                    Uri.UnescapeDataString(path["/builtinthemes/".Length..]));
                if (file == null) ctx.Response.StatusCode = 404;
                else await ServeThemeFileAsync(ctx, file);
            }
            else if (path.StartsWith("/customthemes/"))
            {
                var file = ResolveUnder(_customThemesDir, Uri.UnescapeDataString(path["/customthemes/".Length..]));
                if (file == null) ctx.Response.StatusCode = 404;
                else await ServeThemeFileAsync(ctx, file);
            }
            else if (path == "/dashbg")
            {
                var query = ctx.Request.Url?.Query ?? "";
                var fileParam = query.TrimStart('?').Split('&')
                    .Select(p => p.Split('=', 2))
                    .Where(p => p.Length == 2 && p[0] == "file")
                    .Select(p => Uri.UnescapeDataString(p[1]))
                    .FirstOrDefault();
                if (!string.IsNullOrEmpty(fileParam) && _core.IsDashBgAllowed(fileParam) && File.Exists(fileParam))
                    await ServeFileAsync(ctx, fileParam);
                else
                    ctx.Response.StatusCode = 404;
            }
            else if (path == "/ytembed")
            {
                var vid = (ctx.Request.Url?.Query ?? "").TrimStart('?').Split('&')
                    .Select(p => p.Split('=', 2))
                    .Where(p => p.Length == 2 && p[0] == "v")
                    .Select(p => p[1])
                    .FirstOrDefault() ?? "";
                vid = new string(vid.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
                if (vid.Length == 0) { ctx.Response.StatusCode = 404; }
                else
                {
                    var page = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>html,body{margin:0;height:100%;background:#000;overflow:hidden}iframe{position:absolute;inset:0;width:100%;height:100%;border:0}</style></head><body>"
                        + $"<iframe src=\"https://www.youtube-nocookie.com/embed/{vid}\" allow=\"accelerometer; autoplay; clipboard-write; encrypted-media; gyroscope; picture-in-picture; fullscreen\" allowfullscreen></iframe></body></html>";
                    var bytes = System.Text.Encoding.UTF8.GetBytes(page);
                    ctx.Response.ContentType = "text/html; charset=utf-8";
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                }
            }
            else ctx.Response.StatusCode = 404;
        }
        catch (Exception ex)
        {
            if (isStartupResource)
                WriteStartupDiagnostic($"http error {path}: {ex.GetType().Name}: {ex.Message}");
            ctx.Response.StatusCode = 500;
        }
        finally
        {
            if (isStartupResource)
                WriteStartupDiagnostic($"http end {path} status={ctx.Response.StatusCode} elapsed={frontendRequestTimer!.ElapsedMilliseconds}ms");
            try { ctx.Response.Close(); } catch { }
        }
    }

    private static string? ResolveUnder(string baseDir, string rel)
    {
        try
        {
            var root = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
            return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch { return null; }
    }

    private static void ApplyCors(System.Net.HttpListenerContext ctx)
    {
        ctx.Response.Headers["Access-Control-Allow-Origin"] = "*";
    }

    private static void ApplyCorsIfAuthorized(System.Net.HttpListenerContext ctx)
    {
        var vt = ctx.Request.QueryString["vt"] ?? "";
        if (System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(vt), System.Text.Encoding.ASCII.GetBytes(_httpCorsToken)))
            ApplyCors(ctx);
    }

    private static async Task ServeThemeFileAsync(System.Net.HttpListenerContext ctx, string file)
    {
        if (!File.Exists(file)) { ctx.Response.StatusCode = 404; return; }
        ctx.Response.ContentType = Path.GetExtension(file).ToLower() == ".js"
            ? "text/javascript; charset=utf-8"
            : "text/css; charset=utf-8";
        ctx.Response.StatusCode = 200;
        var bytes = await File.ReadAllBytesAsync(file);
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
    }

    private void SeedBuiltInThemes()
    {
        var builtInSrc = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "frontend", "custom-themes");
        if (!Directory.Exists(builtInSrc)) return;
        foreach (var srcDir in Directory.GetDirectories(builtInSrc))
        {
            var themeName = Path.GetFileName(srcDir);
            if (themeName == "VRCNext v2 Preview") continue; // hardcoded — served from install dir, not AppData
            var destDir   = Path.Combine(_customThemesDir, themeName);
            Directory.CreateDirectory(destDir);
            foreach (var srcFile in Directory.GetFiles(srcDir, "*")
                .Where(f => { var ext = Path.GetExtension(f).ToLower(); return ext == ".css" || ext == ".js" || ext == ".json" || ext == ".md"; }))
            {
                var destFile = Path.Combine(destDir, Path.GetFileName(srcFile));
                if (!File.Exists(destFile))
                    File.Copy(srcFile, destFile);
            }
        }
    }

    private static async Task ServeFileAsync(System.Net.HttpListenerContext ctx, string file, string? cacheControl = null)
    {
        if (!File.Exists(file)) { ctx.Response.StatusCode = 404; return; }
        if (cacheControl != null) ctx.Response.Headers["Cache-Control"] = cacheControl;
        ctx.Response.ContentType = Path.GetExtension(file).ToLower() switch {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png"  => "image/png",
            ".gif"  => "image/gif",
            ".webp" => "image/webp",
            ".mp4"  => "video/mp4",
            ".webm" => "video/webm",
            _       => "application/octet-stream"
        };
        ApplyCorsIfAuthorized(ctx);
        ctx.Response.Headers.Add("Accept-Ranges", "bytes");

        var length = new FileInfo(file).Length;
        long start = 0, end = length - 1;
        var rangeHeader = ctx.Request.Headers["Range"];
        var partial = false;
        if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var spec = rangeHeader[6..].Split('-');
            if (spec.Length == 2)
            {
                var hasStart = long.TryParse(spec[0], out var s);
                var hasEnd   = long.TryParse(spec[1], out var e);
                if (hasStart)            { start = s; end = hasEnd ? e : length - 1; partial = true; }
                else if (hasEnd)         { start = Math.Max(0, length - e); end = length - 1; partial = true; }
            }
        }

        try
        {
            if (partial)
            {
                if (start < 0) start = 0;
                if (end >= length) end = length - 1;
                if (start > end || start >= length)
                {
                    ctx.Response.StatusCode = 416;
                    ctx.Response.Headers.Add("Content-Range", $"bytes */{length}");
                    return;
                }
                ctx.Response.StatusCode = 206;
                ctx.Response.Headers.Add("Content-Range", $"bytes {start}-{end}/{length}");
                ctx.Response.ContentLength64 = end - start + 1;
                using var fs = File.OpenRead(file);
                fs.Seek(start, SeekOrigin.Begin);
                await CopyRangeAsync(fs, ctx.Response.OutputStream, end - start + 1);
            }
            else
            {
                ctx.Response.StatusCode = 200;
                // Stream directly — NEVER load full file into RAM (videos can be multiple gigabytes)
                ctx.Response.ContentLength64 = length;
                using var fs = File.OpenRead(file);
                await fs.CopyToAsync(ctx.Response.OutputStream);
            }
        }
        catch (System.Net.HttpListenerException) { }
        catch (IOException) { }
    }

    private static async Task CopyRangeAsync(Stream src, Stream dst, long count)
    {
        var buffer = new byte[81920];
        while (count > 0)
        {
            var toRead = (int)Math.Min(buffer.Length, count);
            var read = await src.ReadAsync(buffer.AsMemory(0, toRead));
            if (read == 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, read));
            count -= read;
        }
    }

    private static readonly SemaphoreSlim _thumbSem = new(2, 2);
    private static int _thumbGenCount = 0;

    private const string ImgCacheControl = "public, max-age=31536000, immutable";

    private static string? ImgCacheControlFor(string? query)
    {
        if (string.IsNullOrEmpty(query)) return null;
        return query.Contains("?v=", StringComparison.Ordinal) || query.Contains("&v=", StringComparison.Ordinal)
            ? ImgCacheControl
            : null;
    }

    private static int ParseImgThumbSize(string? query)
    {
        if (string.IsNullOrEmpty(query)) return 0;
        var m = System.Text.RegularExpressions.Regex.Match(query, @"[?&]thumb=(\d+)");
        if (!m.Success) return 0;
        return int.TryParse(m.Groups[1].Value, out var s) && (s == 64 || s == 96 || s == 128 || s == 256) ? s : 64;
    }

    private static async Task ServeImgCacheThumbAsync(System.Net.HttpListenerContext ctx, string file, int maxSize, string? cacheControl = null)
    {
        if (!File.Exists(file)) { ctx.Response.StatusCode = 404; return; }
        var ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".gif"))
        {
            await ServeFileAsync(ctx, file, cacheControl);
            return;
        }
        var keepAlpha = ext is ".png" or ".webp" or ".gif";
        var thumbPath = Path.Combine(
            Path.GetDirectoryName(file)!, "Thumbs",
            Path.GetFileNameWithoutExtension(file) + "_" + maxSize + (keepAlpha ? ".png" : ".jpg"));

        if (!File.Exists(thumbPath) || File.GetLastWriteTimeUtc(thumbPath) < File.GetLastWriteTimeUtc(file))
        {
            await _thumbSem.WaitAsync();
            try
            {
                if (!File.Exists(thumbPath) || File.GetLastWriteTimeUtc(thumbPath) < File.GetLastWriteTimeUtc(file))
                {
                    var ok = await Task.Run(() => TryGenerateImgThumb(file, thumbPath, maxSize, keepAlpha));
                    if (!ok) { await ServeFileAsync(ctx, file); return; }
                }
            }
            finally { _thumbSem.Release(); }
        }
        await ServeFileAsync(ctx, thumbPath, cacheControl);
    }

    private static bool TryGenerateImgThumbSkia(string srcFile, string tmpPath, int maxSize, bool keepAlpha)
    {
        var rawBytes = File.ReadAllBytes(srcFile);
        using var codec = SkiaSharp.SKCodec.Create(new MemoryStream(rawBytes));
        if (codec == null) return false;
        var info = codec.Info;
        var scale = Math.Min(1.0, Math.Min(maxSize / (double)info.Width, maxSize / (double)info.Height));
        var w = Math.Max(1, (int)Math.Round(info.Width  * scale));
        var h = Math.Max(1, (int)Math.Round(info.Height * scale));
        using var src = SkiaSharp.SKBitmap.Decode(codec);
        if (src == null) return false;
        using var dst = new SkiaSharp.SKBitmap(w, h, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul);
        src.ScalePixels( dst, new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Nearest) );
        using var img  = SkiaSharp.SKImage.FromBitmap(dst);
        using var data = img.Encode(keepAlpha ? SkiaSharp.SKEncodedImageFormat.Png : SkiaSharp.SKEncodedImageFormat.Jpeg, 88);
        if (data == null) return false;
        using (var fsOut = File.Create(tmpPath))
            data.SaveTo(fsOut);
        return true;
    }

    private static bool TryGenerateImgThumb(string srcFile, string thumbPath, int maxSize, bool keepAlpha)
    {
        var tmpPath = thumbPath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(thumbPath)!);
            var srcExt = Path.GetExtension(srcFile).ToLowerInvariant();
            if (srcExt is ".webp" or ".gif")
            {
                if (!TryGenerateImgThumbSkia(srcFile, tmpPath, maxSize, keepAlpha)) return false;
                File.Move(tmpPath, thumbPath, overwrite: true);
                return true;
            }
#if WINDOWS
            var rawBytes = File.ReadAllBytes(srcFile);
            using var ms  = new MemoryStream(rawBytes);
            using var src = System.Drawing.Image.FromStream(ms, false, false);
            var scale = Math.Min(1.0, Math.Min(maxSize / (double)src.Width, maxSize / (double)src.Height));
            var w = Math.Max(1, (int)Math.Round(src.Width  * scale));
            var h = Math.Max(1, (int)Math.Round(src.Height * scale));
            using var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.CompositingMode   = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                g.DrawImage(src, 0, 0, w, h);
            }
            if (keepAlpha)
            {
                bmp.Save(tmpPath, System.Drawing.Imaging.ImageFormat.Png);
            }
            else
            {
                var jpegCodec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
                    .First(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
                var encParams = new System.Drawing.Imaging.EncoderParameters(1);
                encParams.Param[0] = new System.Drawing.Imaging.EncoderParameter(
                    System.Drawing.Imaging.Encoder.Quality, 88L);
                bmp.Save(tmpPath, jpegCodec, encParams);
            }
#else
            if (!TryGenerateImgThumbSkia(srcFile, tmpPath, maxSize, keepAlpha)) return false;
#endif
            File.Move(tmpPath, thumbPath, overwrite: true);
            return true;
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            return false;
        }
    }

    private static string? _cachedFfmpegPath;
    private static string? FindFfmpegPath()
    {
        if (!string.IsNullOrEmpty(_cachedFfmpegPath) && File.Exists(_cachedFfmpegPath)) return _cachedFfmpegPath;
        var exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var local = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, exeName);
        if (File.Exists(local)) { _cachedFfmpegPath = local; return local; }
        var sub = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg", exeName);
        if (File.Exists(sub)) { _cachedFfmpegPath = sub; return sub; }
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                var candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate)) { _cachedFfmpegPath = candidate; return candidate; }
            }
            catch { }
        }
        _cachedFfmpegPath = null;
        return null;
    }

    private bool GenerateVideoThumb(string srcFile, string thumbPath)
    {
        var ffmpeg = FindFfmpegPath();
        if (ffmpeg == null)
        {
            _core.SendToJS("log", new { msg = "[VideoThumb] ffmpeg not found — install it or place it next to the VRCNext executable", color = "err" });
            return false;
        }
        if (TryFfmpegThumb(ffmpeg, srcFile, thumbPath, useSeek: true))  return true;
        if (TryFfmpegThumb(ffmpeg, srcFile, thumbPath, useSeek: false)) return true;
        return false;
    }

    private bool TryFfmpegThumb(string ffmpeg, string srcFile, string thumbPath, bool useSeek)
    {
        try
        {
            var tmpPath = thumbPath + ".tmp";
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            var seek = useSeek ? "-ss 00:00:01 " : "";
            var psi = new System.Diagnostics.ProcessStartInfo(ffmpeg,
                $"-hide_banner -nostats -y {seek}-i \"{srcFile}\" -frames:v 1 -an -vf scale=400:-2 -q:v 5 -f image2 \"{tmpPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow  = true,
                RedirectStandardError  = true,
                RedirectStandardOutput = true,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null) return false;
            var errBuf = new System.Text.StringBuilder();
            proc.ErrorDataReceived  += (_, e) => { if (e.Data != null) lock (errBuf) errBuf.AppendLine(e.Data); };
            proc.OutputDataReceived += (_, _) => { };
            proc.BeginErrorReadLine();
            proc.BeginOutputReadLine();
            if (!proc.WaitForExit(15_000)) { try { proc.Kill(); } catch { } return false; }
            if (proc.ExitCode != 0 || !File.Exists(tmpPath))
            {
                string err; lock (errBuf) err = errBuf.ToString();
                var tail = err.Length > 800 ? "..." + err[^800..] : err;
                _core.SendToJS("log", new {
                    msg = $"[VideoThumb] ffmpeg exit={proc.ExitCode} seek={useSeek} file={Path.GetFileName(srcFile)}: {tail}",
                    color = "err"
                });
                return false;
            }
            File.Move(tmpPath, thumbPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            _core.SendToJS("log", new { msg = $"[VideoThumb] exception: {ex.Message}", color = "err" });
            return false;
        }
    }

    private async Task ServeThumbAsync(System.Net.HttpListenerContext ctx, string file)
    {
        if (!File.Exists(file)) { ctx.Response.StatusCode = 404; return; }
        var ext = Path.GetExtension(file).ToLower();
        bool isVideo = ext is ".mp4" or ".webm" or ".mov" or ".mkv";
        if (!isVideo && ext is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".gif"))
        {
            await ServeFileAsync(ctx, file);
            return;
        }

        var keyBytes  = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(file));
        var thumbPath = Path.Combine(_thumbCacheDir, Convert.ToHexString(keyBytes) + ".jpg");

        if (!File.Exists(thumbPath) || File.GetLastWriteTimeUtc(thumbPath) < File.GetLastWriteTimeUtc(file))
        {
            await _thumbSem.WaitAsync();
            try
            {
                if (!File.Exists(thumbPath) || File.GetLastWriteTimeUtc(thumbPath) < File.GetLastWriteTimeUtc(file))
                {
                    if (isVideo)
                    {
                        var ok = await Task.Run(() => GenerateVideoThumb(file, thumbPath));
                        if (!ok) { ctx.Response.StatusCode = 404; return; }
                    }
                    else
#if WINDOWS
                    await Task.Run(() =>
                    {
                        var tmpPath = thumbPath + ".tmp";
                        // FromStream instead of FromFile — releases file handle immediately after read
                        var rawBytes = File.ReadAllBytes(file);
                        using var ms  = new MemoryStream(rawBytes);
                        using var src = System.Drawing.Image.FromStream(ms, false, false);
                        const int maxSize = 400;
                        var scale = Math.Min(1.0, Math.Min(maxSize / (double)src.Width, maxSize / (double)src.Height));
                        var w = Math.Max(1, (int)(src.Width  * scale));
                        var h = Math.Max(1, (int)(src.Height * scale));
                        using var bmp = new System.Drawing.Bitmap(w, h);
                        using (var g = System.Drawing.Graphics.FromImage(bmp))
                        {
                            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                            g.DrawImage(src, 0, 0, w, h);
                        }
                        var jpegCodec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
                            .First(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
                        var encParams = new System.Drawing.Imaging.EncoderParameters(1);
                        encParams.Param[0] = new System.Drawing.Imaging.EncoderParameter(
                            System.Drawing.Imaging.Encoder.Quality, 72L);
                        // Atomic write: temp file then rename to prevent serving half-written files
                        bmp.Save(tmpPath, jpegCodec, encParams);
                        File.Move(tmpPath, thumbPath, overwrite: true);

                        // Periodic GC to prompt libgdiplus to release native memory
                        if (Interlocked.Increment(ref _thumbGenCount) % 10 == 0)
                            GC.Collect(1, GCCollectionMode.Optimized, false);
                    });
#else
                    await Task.Run(() =>
                    {
                        var tmpPath = thumbPath + ".tmp";
                        var rawBytes = File.ReadAllBytes(file);
                        using var codec = SkiaSharp.SKCodec.Create(new MemoryStream(rawBytes));
                        if (codec == null) throw new InvalidOperationException("Unsupported image format");
                        var info = codec.Info;
                        const int maxSize = 400;
                        var scale = Math.Min(1.0, Math.Min(maxSize / (double)info.Width, maxSize / (double)info.Height));
                        var w = Math.Max(1, (int)(info.Width  * scale));
                        var h = Math.Max(1, (int)(info.Height * scale));
                        using var src = SkiaSharp.SKBitmap.Decode(codec);
                        if (src == null) throw new InvalidOperationException("Image decode failed");
                        using var dst = new SkiaSharp.SKBitmap(w, h, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul);
                        src.ScalePixels(
                            dst,
                            new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear)
                        );
                        using var img  = SkiaSharp.SKImage.FromBitmap(dst);
                        using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 72);
                        using (var fsOut = File.Create(tmpPath))
                            data.SaveTo(fsOut);
                        File.Move(tmpPath, thumbPath, overwrite: true);

                        if (Interlocked.Increment(ref _thumbGenCount) % 10 == 0)
                            GC.Collect(1, GCCollectionMode.Optimized, false);
                    });
#endif
                }
            }
            finally { _thumbSem.Release(); }
        }

        ctx.Response.ContentType = "image/jpeg";
        ctx.Response.StatusCode  = 200;
        var thumbBytes = await File.ReadAllBytesAsync(thumbPath);
        ctx.Response.ContentLength64 = thumbBytes.Length;
        await ctx.Response.OutputStream.WriteAsync(thumbBytes);
    }
}
