using Tmds.DBus.Protocol;

namespace LoupixDeck.Plugin.LinuxPower;

/// <summary>
/// The power-profiles-daemon D-Bus API, also offered by tuned-ppd. Reads are cached so the render
/// path never waits for the bus: a stale value starts a background read and the next call sees it.
/// </summary>
internal sealed class PowerProfiles(Bus system)
{
    public const string PowerSaver = "power-saver";
    public const string Balanced = "balanced";
    public const string Performance = "performance";

    // The current name first; daemons before 0.20 only know the legacy one.
    private static readonly (string Service, string Path)[] Endpoints =
    [
        ("org.freedesktop.UPower.PowerProfiles", "/org/freedesktop/UPower/PowerProfiles"),
        ("net.hadess.PowerProfiles", "/net/hadess/PowerProfiles"),
    ];

    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(3);

    private readonly Lock _lock = new();
    private string _active = "";
    private DateTime _readAt = DateTime.MinValue;
    private bool _refreshing;
    private int _endpoint;

    /// <summary>Raised after a read changed the active profile.</summary>
    public event Action? Changed;

    /// <summary>The active profile, or empty while it is unknown.</summary>
    public string Active
    {
        get
        {
            lock (_lock)
            {
                if (!_refreshing && DateTime.UtcNow - _readAt > MaxAge)
                {
                    _refreshing = true;
                    _ = RefreshInBackgroundAsync();
                }
                return _active;
            }
        }
    }

    /// <summary>
    /// Switches the profile. A profile the system does not offer, such as performance on hardware
    /// without a platform driver for it, is refused with the list that is offered.
    /// </summary>
    public async Task SetAsync(string profile)
    {
        (string active, string[] offered) = await ReadAsync().ConfigureAwait(false);
        if (!offered.Contains(profile, StringComparer.Ordinal))
            throw new ProfileNotOfferedException(profile, offered);

        if (!string.Equals(active, profile, StringComparison.Ordinal))
        {
            (string service, string path) = Endpoints[Volatile.Read(ref _endpoint)];
            await system.SetStringAsync(service, path, service, "ActiveProfile", profile).ConfigureAwait(false);
        }
        Store(profile);
    }

    private async Task RefreshInBackgroundAsync()
    {
        string active = "";
        try
        {
            (active, _) = await ReadAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // No daemon, no bus: the display stays empty, and an action reports the reason.
        }
        Store(active);
    }

    private async Task<(string Active, string[] Offered)> ReadAsync()
    {
        int start = Volatile.Read(ref _endpoint);
        for (int i = 0; ; i++)
        {
            int index = (start + i) % Endpoints.Length;
            (string service, string path) = Endpoints[index];
            try
            {
                Dictionary<string, VariantValue> properties =
                    await system.GetAllAsync(service, path, service).ConfigureAwait(false);
                Volatile.Write(ref _endpoint, index);
                return (properties["ActiveProfile"].GetString(), OfferedProfiles(properties["Profiles"]));
            }
            catch (DBusErrorReplyException ex) when (i < Endpoints.Length - 1 && IsMissingService(ex))
            {
                // Try the other name.
            }
        }
    }

    private static string[] OfferedProfiles(VariantValue profiles)
    {
        string[] names = new string[profiles.Count];
        for (int i = 0; i < names.Length; i++)
            names[i] = Unwrap(profiles.GetItem(i).GetDictionary<string, VariantValue>()["Profile"]).GetString();
        return names;
    }

    // A value inside a nested a{sv} can arrive still wrapped in its variant.
    private static VariantValue Unwrap(VariantValue value) =>
        value.Type == VariantValueType.Variant ? value.GetVariantValue() : value;

    private static bool IsMissingService(DBusErrorReplyException ex) =>
        ex.ErrorName is "org.freedesktop.DBus.Error.ServiceUnknown"
            or "org.freedesktop.DBus.Error.UnknownObject"
            or "org.freedesktop.DBus.Error.UnknownInterface";

    private void Store(string active)
    {
        bool changed;
        lock (_lock)
        {
            changed = !string.Equals(_active, active, StringComparison.Ordinal);
            _active = active;
            _readAt = DateTime.UtcNow;
            _refreshing = false;
        }
        if (changed)
            Changed?.Invoke();
    }
}

internal sealed class ProfileNotOfferedException(string profile, string[] offered)
    : Exception($"The power profile '{profile}' is not offered on this system. Offered: {string.Join(", ", offered)}.");
