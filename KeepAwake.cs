using LoupixDeck.PluginSdk;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace LoupixDeck.Plugin.LinuxPower;

/// <summary>
/// Keeps the desktop from going idle: no screen blanking, no lock, no automatic suspend. Two
/// layers are taken, because desktops listen to different ones:
/// <list type="bullet">
/// <item>the logind idle inhibitor, honoured by logind itself and by idle daemons such as hypridle;</item>
/// <item>the desktop's own inhibitor, through the XDG portal, or the org.freedesktop.ScreenSaver
/// interface where no portal offers it.</item>
/// </list>
/// A deliberate suspend still works while the system is kept awake.
/// </summary>
internal sealed class KeepAwake : IDisposable
{
    private const string Who = "LoupixDeck";
    private const string Why = "Keep awake";

    private const string PortalService = "org.freedesktop.portal.Desktop";
    private const string PortalPath = "/org/freedesktop/portal/desktop";
    private const string PortalInhibit = "org.freedesktop.portal.Inhibit";
    private const string PortalRequest = "org.freedesktop.portal.Request";
    private const uint PortalSuspendAndIdle = 4 | 8;

    private const string ScreenSaverService = "org.freedesktop.ScreenSaver";
    private const string ScreenSaverPath = "/org/freedesktop/ScreenSaver";

    private readonly Logind _logind;
    private readonly Bus _session;
    private readonly IPluginLogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _state = new();

    private SafeFileHandle? _idle;
    private string? _portalRequest;
    private uint? _screenSaverCookie;

    public KeepAwake(Logind logind, Bus session, IPluginLogger logger)
    {
        _logind = logind;
        _session = session;
        _logger = logger;
        // Both desktop inhibitors end with the connection that took them.
        _session.Disconnected += OnSessionLost;
    }

    public bool IsActive
    {
        get
        {
            lock (_state)
                return _idle != null || _portalRequest != null || _screenSaverCookie != null;
        }
    }

    public async Task ToggleAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsActive)
                await ReleaseAsync().ConfigureAwait(false);
            else
                await AcquireAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _session.Disconnected -= OnSessionLost;
        // Closing the handle ends the logind inhibitor; the bus connections close with the plugin.
        lock (_state)
        {
            _idle?.Dispose();
            _idle = null;
            _portalRequest = null;
            _screenSaverCookie = null;
        }
    }

    private async Task AcquireAsync()
    {
        try
        {
            SafeFileHandle idle = await _logind.InhibitIdleAsync(Who, Why).ConfigureAwait(false);
            lock (_state)
                _idle = idle;
        }
        catch (Exception ex)
        {
            _logger.Warn($"Keep awake: the logind idle inhibitor is not available: {Describe(ex)}");
        }

        try
        {
            string request = await _session.CallAsync(
                PortalService,
                PortalPath,
                PortalInhibit,
                "Inhibit",
                static (message, _) => message.GetBodyReader().ReadObjectPathAsString(),
                "sua{sv}",
                static (ref MessageWriter writer) =>
                {
                    writer.WriteString(""); // no parent window
                    writer.WriteUInt32(PortalSuspendAndIdle);
                    ArrayStart options = writer.WriteDictionaryStart();
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("reason");
                    writer.WriteVariantString(Why);
                    writer.WriteDictionaryEnd(options);
                }).ConfigureAwait(false);
            lock (_state)
                _portalRequest = request;
            return;
        }
        catch (Exception ex)
        {
            _logger.Info($"Keep awake: no portal inhibitor ({Describe(ex)}), trying org.freedesktop.ScreenSaver.");
        }

        try
        {
            uint cookie = await _session.CallAsync(
                ScreenSaverService,
                ScreenSaverPath,
                ScreenSaverService,
                "Inhibit",
                static (message, _) => message.GetBodyReader().ReadUInt32(),
                "ss",
                static (ref MessageWriter writer) =>
                {
                    writer.WriteString(Who);
                    writer.WriteString(Why);
                }).ConfigureAwait(false);
            lock (_state)
                _screenSaverCookie = cookie;
        }
        catch (Exception ex)
        {
            _logger.Warn($"Keep awake: the desktop offers no idle inhibitor: {Describe(ex)}");
        }
    }

    private async Task ReleaseAsync()
    {
        SafeFileHandle? idle;
        string? request;
        uint? cookie;
        lock (_state)
        {
            idle = _idle;
            request = _portalRequest;
            cookie = _screenSaverCookie;
            _idle = null;
            _portalRequest = null;
            _screenSaverCookie = null;
        }

        idle?.Dispose();

        try
        {
            if (request != null)
                await _session.CallAsync(PortalService, request, PortalRequest, "Close").ConfigureAwait(false);
            if (cookie != null)
            {
                uint value = cookie.Value;
                await _session.CallAsync(
                    ScreenSaverService,
                    ScreenSaverPath,
                    ScreenSaverService,
                    "UnInhibit",
                    "u",
                    (ref MessageWriter writer) => writer.WriteUInt32(value)).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // The inhibitor may already be gone, for example after the desktop restarted.
            _logger.Info($"Keep awake: releasing the desktop inhibitor failed: {Describe(ex)}");
        }
    }

    private void OnSessionLost()
    {
        lock (_state)
        {
            _portalRequest = null;
            _screenSaverCookie = null;
        }
    }

    internal static string Describe(Exception ex) =>
        ex is DBusErrorReplyException reply ? $"{reply.ErrorName}: {reply.ErrorMessage}" : ex.Message;
}
