using System.IO.Pipes;
#if WINDOWS
using Microsoft.Win32;
#endif

namespace VRCNext.Services;

public static class DeepLinkService
{
    public const string Scheme = "vrcn";
    // ShowWindowCommand is in plain text so a deep link can never send it and Parse won't mistake it for a deep link
    public const string ShowWindowCommand = "show-window";
    private const string PipeName = "VRCNext_DeepLink";

    private static bool IsUuid(string s) => Guid.TryParseExact(s, "D", out _);

    public static bool IsValidUserId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length < 10) return false;
        if (id.StartsWith("usr_", StringComparison.Ordinal)) return IsUuid(id.Substring(4));
        return id.Length == 10 && id.All(char.IsAsciiLetterOrDigit);
    }

    public static bool IsValidAvatarId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length < 12) return false;
        if (id.StartsWith("avtr_", StringComparison.Ordinal)) return IsUuid(id.Substring(5));
        if (id.StartsWith("b_", StringComparison.Ordinal))
        {
            var rest = id.Substring(2);
            if (rest.StartsWith("blp_", StringComparison.Ordinal)) return IsUuid(rest.Substring(4));
            if (rest.Length == 10) return rest.All(char.IsAsciiLetterOrDigit);
            return IsUuid(rest);
        }
        return false;
    }

    public static bool IsValidWorldId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("wrld_", StringComparison.Ordinal) && IsUuid(id.Substring(5));

    public static bool IsValidGroupId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("grp_", StringComparison.Ordinal) && IsUuid(id.Substring(4));

    public static bool IsValidInstanceLocation(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        var colon = id.IndexOf(':');
        if (colon <= 0 || colon >= id.Length - 1) return false;
        return IsValidWorldId(id.Substring(0, colon));
    }

    private static string ParseAction(string rest)
    {
        var a = rest.Trim().Trim('/').ToLowerInvariant();
        if (!a.StartsWith("put/fav", StringComparison.Ordinal)) return "";
        var slot = a.Substring("put/fav".Length);
        return slot.Length == 1 && slot[0] >= '1' && slot[0] <= '6' ? a : "";
    }

    public static (string prefix, string id, string action)? Parse(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var s = url.Trim();
        if (!s.StartsWith(Scheme + "://", StringComparison.OrdinalIgnoreCase)) return null;
        s = s.Substring((Scheme + "://").Length).Trim().TrimEnd('/');

        var slash = s.IndexOf('/');
        if (slash <= 0 || slash >= s.Length - 1) return null;

        var type = s.Substring(0, slash).ToLowerInvariant();
        var id   = s.Substring(slash + 1);

        var action = "";
        var cut = id.IndexOfAny(new[] { '/', '?', '#' });
        if (cut >= 0)
        {
            if (id[cut] == '/')
            {
                var rest = id.Substring(cut + 1);
                var q = rest.IndexOfAny(new[] { '?', '#' });
                if (q >= 0) rest = rest.Substring(0, q);
                action = ParseAction(rest);
            }
            id = id.Substring(0, cut);
        }
        try { id = Uri.UnescapeDataString(id); } catch { }
        id = id.Trim();

        return type switch
        {
            "user"    or "users"   => IsValidUserId(id)   ? ("usr",  id, action) : null,
            "avatar"  or "avatars" => IsValidAvatarId(id) ? ("avtr", id, action) : null,
            "world"   or "worlds"  => IsValidWorldId(id)  ? ("wrld", id, action) : null,
            "group"   or "groups"  => IsValidGroupId(id)  ? ("grp",  id, action) : null,
            "instance"             => IsValidInstanceLocation(id) ? ("inst",     id, action) : null,
            "instance-join"        => IsValidInstanceLocation(id) ? ("instjoin", id, action) : null,
            _ => ((string, string, string)?)null,
        };
    }

    public static void RegisterProtocol()
    {
#if WINDOWS
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;

            using var root = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{Scheme}");
            root.SetValue("", "URL:VRCNext Protocol");
            root.SetValue("URL Protocol", "");
            using (var icon = root.CreateSubKey("DefaultIcon"))
                icon.SetValue("", $"\"{exe}\",0");
            using var cmd = root.CreateSubKey(@"shell\open\command");
            cmd.SetValue("", $"\"{exe}\" \"%1\"");
        }
        catch { }
#endif
    }

    public static bool Forward(string url)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(3000);
            using var w = new StreamWriter(client) { AutoFlush = true };
            // When VRCNext that was already running freezes and doesn't respond within 3 seconds new instance will not try to open it and instead shows the message "VRCNext is already running"
            bool finished = w.WriteLineAsync(url).Wait(3000);
            return finished;
        }
        catch { return false; }
    }

    public static void StartServer(Action<string> onLink, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        PipeName, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(ct);
                    using var r = new StreamReader(server);
                    var line = await r.ReadLineAsync(ct);
                    if (!string.IsNullOrWhiteSpace(line)) onLink(line);
                }
                catch (OperationCanceledException) { break; }
                catch { try { await Task.Delay(500, ct); } catch { break; } }
            }
        }, ct);
    }
}
