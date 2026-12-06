using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace LoupixDeck.Plugin.LinuxPower;

/// <summary>
/// systemd-logind on the system bus: power actions, the idle inhibitor and the backlight. logind
/// lets the user of the active local session do all of this without root, and asks polkit when
/// the policy says so.
/// </summary>
internal sealed class Logind(Bus system)
{
    private const string Service = "org.freedesktop.login1";
    private const string ManagerPath = "/org/freedesktop/login1";
    private const string ManagerInterface = "org.freedesktop.login1.Manager";

    // "auto" is the session of the caller, or the display session of its user.
    private const string SessionPath = "/org/freedesktop/login1/session/auto";
    private const string SessionInterface = "org.freedesktop.login1.Session";

    // A polkit password prompt can be open for a while; the call waits for the user's answer.
    private static readonly TimeSpan InteractiveTimeout = TimeSpan.FromMinutes(2);

    public Task SuspendAsync() => PowerActionAsync("Suspend");

    public Task RebootAsync() => PowerActionAsync("Reboot");

    public Task PowerOffAsync() => PowerActionAsync("PowerOff");

    /// <summary>
    /// Takes an idle inhibitor. It holds as long as the returned handle stays open. Only idle is
    /// blocked, so a deliberate suspend still works while the system is kept awake.
    /// </summary>
    public Task<SafeFileHandle> InhibitIdleAsync(string who, string why) =>
        system.CallAsync(
            Service,
            ManagerPath,
            ManagerInterface,
            "Inhibit",
            static (message, _) =>
            {
                Reader reader = message.GetBodyReader();
                return reader.ReadHandle<SafeFileHandle>();
            },
            "ssss",
            (ref MessageWriter writer) =>
            {
                writer.WriteString("idle");
                writer.WriteString(who);
                writer.WriteString(why);
                writer.WriteString("block");
            });

    /// <summary>Sets a backlight to a raw value between 0 and its max_brightness.</summary>
    public Task SetBrightnessAsync(string device, uint value) =>
        system.CallAsync(
            Service,
            SessionPath,
            SessionInterface,
            "SetBrightness",
            "ssu",
            (ref MessageWriter writer) =>
            {
                writer.WriteString("backlight");
                writer.WriteString(device);
                writer.WriteUInt32(value);
            });

    // The argument is "interactive": polkit may ask for a password instead of refusing.
    private Task PowerActionAsync(string member) =>
        system.CallAsync(
            Service,
            ManagerPath,
            ManagerInterface,
            member,
            "b",
            static (ref MessageWriter writer) => writer.WriteBool(true),
            InteractiveTimeout);
}
