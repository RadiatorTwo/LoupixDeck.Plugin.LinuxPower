using Tmds.DBus.Protocol;

namespace LoupixDeck.Plugin.LinuxPower;

/// <summary>
/// The system battery as UPower sums it up in its display device, which combines several
/// batteries and leaves out peripherals such as a mouse. Cached like <see cref="PowerProfiles"/>.
/// </summary>
internal sealed class Battery(Bus system)
{
    private const string Service = "org.freedesktop.UPower";
    private const string DisplayDevicePath = "/org/freedesktop/UPower/devices/DisplayDevice";
    private const string DeviceInterface = "org.freedesktop.UPower.Device";

    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(10);

    private readonly Lock _lock = new();
    private int? _state;
    private DateTime _readAt = DateTime.MinValue;
    private bool _refreshing;

    /// <summary>The battery level in percent, or null when there is no battery or UPower is not running.</summary>
    public int? Percent
    {
        get
        {
            lock (_lock)
            {
                if (!_refreshing && DateTime.UtcNow - _readAt > MaxAge)
                {
                    _refreshing = true;
                    _ = RefreshAsync();
                }
                return _state;
            }
        }
    }

    private async Task RefreshAsync()
    {
        int? state = null;
        try
        {
            Dictionary<string, VariantValue> properties =
                await system.GetAllAsync(Service, DisplayDevicePath, DeviceInterface).ConfigureAwait(false);
            if (properties["IsPresent"].GetBool())
                state = (int)Math.Round(properties["Percentage"].GetDouble());
        }
        catch (Exception)
        {
            // No UPower: shown as no battery.
        }

        lock (_lock)
        {
            _state = state;
            _readAt = DateTime.UtcNow;
            _refreshing = false;
        }
    }
}
