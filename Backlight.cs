namespace LoupixDeck.Plugin.LinuxPower;

/// <summary>
/// The display backlight. It is read from sysfs, which needs no privileges, and written through
/// logind, which allows it for the active session without a udev rule.
/// </summary>
internal sealed class Backlight(Logind logind)
{
    private const string Root = "/sys/class/backlight";

    /// <summary>One dial tick moves the backlight by this many percent.</summary>
    public const int StepPercent = 5;

    /// <summary>The brightness in percent, or null when the machine has no backlight.</summary>
    public static int? Percent()
    {
        Device? device = Find();
        return device == null ? null : (int)Math.Round((100.0 * device.Value.Current) / device.Value.Max);
    }

    /// <summary>Sets the brightness. False when the machine has no backlight.</summary>
    public async Task<bool> SetPercentAsync(int percent)
    {
        Device? device = Find();
        if (device == null)
            return false;
        uint value = (uint)Math.Round(device.Value.Max * (Math.Clamp(percent, 0, 100) / 100.0));
        await logind.SetBrightnessAsync(device.Value.Name, value).ConfigureAwait(false);
        return true;
    }

    public static int Step(int percent, int ticks) => Math.Clamp(percent + (ticks * StepPercent), 0, 100);

    /// <summary>
    /// Picks the device the way systemd-backlight does: a firmware interface first, then a
    /// platform driver, then the raw GPU register.
    /// </summary>
    private static Device? Find()
    {
        if (!Directory.Exists(Root))
            return null;

        Device? best = null;
        int bestRank = int.MaxValue;
        foreach (string dir in Directory.GetDirectories(Root))
        {
            int rank = ReadText(Path.Combine(dir, "type")) switch
            {
                "firmware" => 0,
                "platform" => 1,
                "raw" => 2,
                _ => 3,
            };
            if (rank >= bestRank)
                continue;
            if (!int.TryParse(ReadText(Path.Combine(dir, "max_brightness")), out int max) || max <= 0)
                continue;
            if (!int.TryParse(ReadText(Path.Combine(dir, "brightness")), out int current))
                continue;
            best = new Device(Path.GetFileName(dir), Math.Clamp(current, 0, max), max);
            bestRank = rank;
        }
        return best;
    }

    private static string ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private readonly record struct Device(string Name, int Current, int Max);
}
