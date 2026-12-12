using System.Runtime.InteropServices;
using VRCNext.Services;

namespace VRCNext;

static class Program
{
    // Stable AUMID
    // so the pin survives Velopack updates that move the exe to a new versioned folder.
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appID);

    [DllImport("libc", EntryPoint = "setenv", SetLastError = true)]
    private static extern int LibcSetenv(string name, string value, int overwrite);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint allowedProcessId);
    private const uint ASFW_ANY = 0xFFFFFFFF;

    [STAThread]
    static void Main(string[] args)
    {
        ApplyLinuxRenderingEnvironment();
        EnsureConfigRootExists();

        if (args.Length >= 4 && args[0] == "--watchdog")
        {
            if (!AcquireMutex("Global\\VRCNext_Watchdog", out var wdMutex)) return;
            using (wdMutex) WatchdogRunner.Run(args);
            return;
        }

        if (args.Length >= 1 && args[0] == "--vr-subprocess")
        {
            if (!AcquireMutex("Global\\VRCNext_VROverlay", out var vrMutex)) return;
            using (vrMutex) VRSubprocess.Run();
            return;
        }

        string? deepLink = Array.Find(args, a => a.StartsWith(DeepLinkService.Scheme + "://", StringComparison.OrdinalIgnoreCase));

        bool isRelaunch = false;
        int waitPidIdx = Array.IndexOf(args, "--waitpid");
        if (waitPidIdx >= 0 && waitPidIdx + 1 < args.Length &&
            int.TryParse(args[waitPidIdx + 1], out int waitPid))
        {
            isRelaunch = true;
            try { System.Diagnostics.Process.GetProcessById(waitPid).WaitForExit(10000); } catch { }
        }

        if (!AcquireMutex("Global\\VRCNext", out var mainMutex, waitMs: isRelaunch ? 10000 : 0))
        {
            if (deepLink != null) { DeepLinkService.Forward(deepLink); return; }
            // When running VRCNext for the second time it hands the permission to focus window to the first instance of VRCNext, otherwise Windows only flashes the taskbar button
            if (OperatingSystem.IsWindows())
                AllowSetForegroundWindow(ASFW_ANY);
            if (DeepLinkService.Forward(DeepLinkService.ShowWindowCommand))
            {
                return;
            }
            // Fallback so that when VRCNext is launched again and the already running one can't be reached in 3 sec (is starting or crashing) the user gets at least "already running"
            ShowAlreadyRunningMessage();
            return;
        }
        using (mainMutex)
        {
            if (OperatingSystem.IsWindows())
                SetCurrentProcessExplicitAppUserModelID("com.shinyflvre.vrcnext");
            CrashHandler.Register();
            Velopack.VelopackApp.Build().Run();
            new AppShell(args).Run();
        }
    }

    static void ApplyLinuxRenderingEnvironment()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string key = "WEBKIT_DISABLE_DMABUF_RENDERER";
        var current = Environment.GetEnvironmentVariable(key);
        if (File.Exists("/proc/driver/nvidia/version"))
        {
            if (current != "1") SetNativeEnvironmentVariable(key, "1");
        }
        else if (string.IsNullOrEmpty(current) && IsLinuxSoftwareRenderingEnabled())
        {
            SetNativeEnvironmentVariable(key, "1");
        }
    }

    static void SetNativeEnvironmentVariable(string key, string value)
    {
        try { LibcSetenv(key, value, 1); } catch { }
        Environment.SetEnvironmentVariable(key, value);
    }

    static bool IsLinuxSoftwareRenderingEnabled()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VRCNext", "settings.json");
            if (!File.Exists(path)) return false;
            var json = File.ReadAllText(path);
            return System.Text.RegularExpressions.Regex.IsMatch(json, "\"[Ll]inuxSoftwareRendering\"\\s*:\\s*true");
        }
        catch { return false; }
    }

    static void EnsureConfigRootExists()
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            if (!string.IsNullOrEmpty(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)))
                return;
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var home = Environment.GetEnvironmentVariable("HOME");
            var cfg = !string.IsNullOrEmpty(xdg) ? xdg
                : !string.IsNullOrEmpty(home) ? Path.Combine(home, ".config") : "";
            if (!string.IsNullOrEmpty(cfg)) Directory.CreateDirectory(cfg);
        }
        catch { }
    }

    static bool AcquireMutex(string name, out Mutex mutex, int waitMs = 0)
    {
        mutex = new Mutex(initiallyOwned: true, name: name, out bool createdNew);
        if (createdNew) return true;

        if (waitMs > 0)
        {
            try { if (mutex.WaitOne(waitMs)) return true; }
            catch (AbandonedMutexException) { return true; }
        }

        mutex.Dispose();
        return false;
    }

    static void ShowAlreadyRunningMessage()
    {
        var text = GetAlreadyRunningMessage();
#if WINDOWS
        MessageBox.Show(text, "VRCNext", MessageBoxButtons.OK, MessageBoxIcon.Information);
#else
        Console.Error.WriteLine(text);
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "notify-send",
                ArgumentList = { "VRCNext", text.Replace('\n', ' ') },
                UseShellExecute = false,
            });
        }
        catch { }
#endif
    }

    static string GetAlreadyRunningMessage()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VRCNext", "settings.json");
            var json = File.ReadAllText(path);
            var match = System.Text.RegularExpressions.Regex.Match(json, "\"[Ll]anguage\"\\s*:\\s*\"([^\"]+)\"");
            var lang = match.Success ? match.Groups[1].Value : "en";
            return lang switch
            {
                "de"    => "VRCNext läuft bereits.\nBitte schließe die laufende Instanz zuerst.",
                "es"    => "VRCNext ya está en ejecución.\nCierra la instancia en ejecución primero.",
                "fr"    => "VRCNext est déjà en cours d'exécution.\nVeuillez d'abord fermer l'instance en cours.",
                "ja"    => "VRCNextはすでに起動しています。\n実行中のインスタンスを先に閉じてください。",
                "zh-CN" => "VRCNext已在运行。\n请先关闭正在运行的实例。",
                _       => "VRCNext is already running.\nPlease close the running instance first.",
            };
        }
        catch
        {
            return "VRCNext is already running.\nPlease close the running instance first.";
        }
    }
}
