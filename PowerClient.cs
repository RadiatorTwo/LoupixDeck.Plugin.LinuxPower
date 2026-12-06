using System.Diagnostics;

namespace LoupixDeck.Plugin.LinuxPower;

/// <summary>
/// Reads and changes Linux power state through systemctl, powerprofilesctl, systemd-inhibit,
/// brightnessctl and sysfs. A missing tool or a machine without a battery or backlight gives an
/// empty answer instead of an error.
/// </summary>
internal sealed class PowerClient
{
    private const string PowerSupplyRoot = "/sys/class/power_supply";
    private const string BacklightRoot = "/sys/class/backlight";
    private static readonly TimeSpan ProfileMaxAge = TimeSpan.FromSeconds(4);

    private readonly Lock _profileLock = new();
    private string _profile = "";
    private DateTime _profileReadAt = DateTime.MinValue;
    private bool _profileRefreshing;

    public Task<bool> Suspend() => Run("systemctl", "suspend");
    public Task<bool> Reboot() => Run("systemctl", "reboot");
    public Task<bool> PowerOff() => Run("systemctl", "poweroff");

    public async Task<bool> SetProfile(string profile)
    {
        bool ok = await Run("powerprofilesctl", "set", profile);
        if (ok)
        {
            lock (_profileLock)
            {
                _profile = profile;
                _profileReadAt = DateTime.UtcNow;
            }
        }
        return ok;
    }

    /// <summary>Holds an idle and sleep inhibitor until the returned process is killed.</summary>
    public static Process? KeepAwake()
    {
        string? path = FindTool("systemd-inhibit");
        if (path == null)
            return null;
        ProcessStartInfo info = new(path) { UseShellExecute = false };
        foreach (string arg in (string[])["--what=idle:sleep", "--who=LoupixDeck", "--why=Keep awake", "--mode=block", "sleep", "infinity"])
            info.ArgumentList.Add(arg);
        return Process.Start(info);
    }

    /// <summary>
    /// The active power profile. Cached, so it is safe on the render path: a stale value starts a
    /// background read and the next call sees the result.
    /// </summary>
    public string Profile()
    {
        lock (_profileLock)
        {
            if (!_profileRefreshing && DateTime.UtcNow - _profileReadAt > ProfileMaxAge)
            {
                _profileRefreshing = true;
                _ = Task.Run(RefreshProfile);
            }
            return _profile;
        }
    }

    private async Task RefreshProfile()
    {
        string text = "";
        try
        {
            text = await Capture("powerprofilesctl", "get");
        }
        catch (Exception)
        {
            // An unreadable profile shows as empty text.
        }
        lock (_profileLock)
        {
            _profile = ProfileName(text);
            _profileReadAt = DateTime.UtcNow;
            _profileRefreshing = false;
        }
    }

    /// <summary>The system battery in percent. A device-scope battery, such as a mouse or a headset, is skipped.</summary>
    public static int? BatteryPercent()
    {
        if (!Directory.Exists(PowerSupplyRoot))
            return null;
        foreach (string dir in Directory.GetDirectories(PowerSupplyRoot))
        {
            if (!string.Equals(ReadText(Path.Combine(dir, "type")), "Battery", StringComparison.Ordinal))
                continue;
            string scopePath = Path.Combine(dir, "scope");
            if (File.Exists(scopePath) && !string.Equals(ReadText(scopePath), "System", StringComparison.Ordinal))
                continue;
            if (int.TryParse(ReadText(Path.Combine(dir, "capacity")), out int percent) && percent is >= 0 and <= 100)
                return percent;
        }
        return null;
    }

    /// <summary>Display brightness in percent, read from sysfs. Reading the backlight needs no privileges.</summary>
    public static int? BrightnessPercent()
    {
        string? dir = BacklightDir();
        if (dir == null)
            return null;
        int? current = ReadNumber(Path.Combine(dir, "brightness"));
        int? max = ReadNumber(Path.Combine(dir, "max_brightness"));
        if (current == null || max is not > 0)
            return null;
        return (int)Math.Round((100.0 * current.Value) / max.Value);
    }

    /// <summary>Sets display brightness through brightnessctl, or by writing the backlight when it is missing.</summary>
    public static async Task<bool> SetBrightness(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        if (FindTool("brightnessctl") != null)
            return await Run("brightnessctl", "set", percent + "%");

        string? dir = BacklightDir();
        int? max = dir == null ? null : ReadNumber(Path.Combine(dir, "max_brightness"));
        if (dir == null || max is not > 0)
            return false;
        int value = (int)Math.Round(max.Value * (percent / 100.0));
        // Throws UnauthorizedAccessException without a udev rule that opens the backlight to the user.
        await File.WriteAllTextAsync(Path.Combine(dir, "brightness"), value.ToString());
        return true;
    }

    /// <summary>One dial tick moves the backlight by five percent, and the result stays inside 0–100.</summary>
    public static int Step(int currentPercent, int ticks) => Math.Clamp(currentPercent + (ticks * 5), 0, 100);

    public static string ProfileName(string getOutput) =>
        string.IsNullOrWhiteSpace(getOutput) ? "" : getOutput.Trim().Split('\n', 2)[0].Trim();

    private static string? BacklightDir() =>
        Directory.Exists(BacklightRoot) ? Directory.GetDirectories(BacklightRoot).FirstOrDefault() : null;

    private static string ReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
        }
        catch (IOException)
        {
            return "";
        }
        catch (UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static int? ReadNumber(string path) => int.TryParse(ReadText(path), out int value) ? value : null;

    /// <summary>Runs a tool and waits for it to exit. False when the tool is missing or fails.</summary>
    private static async Task<bool> Run(string file, params string[] args)
    {
        using Process? process = StartTool(file, args, redirect: false);
        if (process == null)
            return false;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync(timeout.Token);
        return process.ExitCode == 0;
    }

    private static async Task<string> Capture(string file, params string[] args)
    {
        using Process? process = StartTool(file, args, redirect: true);
        if (process == null)
            return "";
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(3));
        string text = await process.StandardOutput.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        return text;
    }

    private static Process? StartTool(string file, string[] args, bool redirect)
    {
        string? path = FindTool(file);
        if (path == null)
            return null;
        ProcessStartInfo info = new(path)
        {
            UseShellExecute = false,
            RedirectStandardOutput = redirect,
        };
        foreach (string arg in args)
            info.ArgumentList.Add(arg);
        return Process.Start(info);
    }

    private static string? FindTool(string file)
    {
        string pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(dir, file);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }
}
