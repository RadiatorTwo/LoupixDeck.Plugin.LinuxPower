using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.LinuxPower;

/// <summary>
/// Power controls for a Linux desktop, through the system services' own D-Bus APIs: logind,
/// power-profiles-daemon, UPower and the desktop's idle inhibitor. No command-line tool is needed.
/// </summary>
public sealed class LinuxPowerPlugin : LoupixPlugin
{
    private const string Group = "Linux Power";
    private const string ProfileCommand = "LinuxPower.Profile";
    private const string KeepAwakeCommand = "LinuxPower.KeepAwake";
    private const string Summary = "Suspend, reboot, power off, power profiles, keep-awake, battery and display brightness.";

    private Bus? _system;
    private Bus? _session;
    private Logind? _logind;
    private PowerProfiles? _profiles;
    private Battery? _battery;
    private Backlight? _backlight;
    private KeepAwake? _keepAwake;
    private IPluginHost? _host;

    public override PluginMetadata Metadata { get; } = new()
    {
        Id = "linuxpower",
        Name = "Linux Power",
        Version = new Version(1, 0, 0),
        SdkVersion = SdkInfo.Version,
        Author = "RadiatorTwo",
        Description = Summary,
        Icon = LoadIcon()
    };

    private static byte[]? LoadIcon()
    {
        using Stream? stream = typeof(LinuxPowerPlugin).Assembly.GetManifestResourceStream("LoupixDeck.Plugin.LinuxPower.icon.png");
        if (stream == null)
            return null;
        using MemoryStream buffer = new();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    public override void Initialize(IPluginHost host)
    {
        _host = host;
        _system = Bus.System();
        _session = Bus.Session();
        _logind = new Logind(_system);
        _profiles = new PowerProfiles(_system);
        _battery = new Battery(_system);
        _backlight = new Backlight(_logind);
        _keepAwake = new KeepAwake(_logind, _session, host.Logger);
        _profiles.Changed += () => host.RequestButtonRefresh(ProfileCommand);
    }

    public override IEnumerable<IPluginCommand> GetCommands()
    {
        Logind logind = _logind!;
        PowerProfiles profiles = _profiles!;
        return
        [
            new ActionCommand("LinuxPower.Suspend", "Suspend", Icons.Suspend, logind.SuspendAsync),
            new ActionCommand("LinuxPower.Reboot", "Reboot", Icons.Reboot, logind.RebootAsync),
            new ActionCommand("LinuxPower.PowerOff", "Power off", Icons.PowerOff, logind.PowerOffAsync),
            new KeepAwakeToggle(_keepAwake!),
            new ActionCommand("LinuxPower.ProfilePowerSaver", "Power saver", Icons.PowerSaver, () => profiles.SetAsync(PowerProfiles.PowerSaver)),
            new ActionCommand("LinuxPower.ProfileBalanced", "Balanced", Icons.Balanced, () => profiles.SetAsync(PowerProfiles.Balanced)),
            new ActionCommand("LinuxPower.ProfilePerformance", "Performance", Icons.Performance, () => profiles.SetAsync(PowerProfiles.Performance)),
            new ProfileDisplay(profiles),
            new BatteryDisplay(_battery!),
            new BrightnessDial(_backlight!),
        ];
    }

    public override IReadOnlyList<CommandGroupDescriptor> GetCommandGroups() =>
    [
        new CommandGroupDescriptor
        {
            Group = Group,
            Icon = Icons.Group,
            Description = Summary,
            Section = CommandGroupSection.Plugins
        }
    ];

    public override void Shutdown()
    {
        _keepAwake?.Dispose();
        _session?.Dispose();
        _system?.Dispose();
    }

    private static CommandDescriptor Describe(string name, string label, string icon) =>
        new() { CommandName = name, DisplayName = label, Group = Group, Icon = icon };

    /// <summary>Runs an action and logs why it failed. Execute must never throw into the host.</summary>
    private static async Task Guard(CommandContext ctx, string name, Func<Task> run)
    {
        try
        {
            await run().ConfigureAwait(false);
        }
        catch (ProfileNotOfferedException ex)
        {
            ctx.Host.Logger.Warn($"{name}: {ex.Message}");
        }
        catch (Exception ex)
        {
            ctx.Host.Logger.Warn($"{name} failed: {KeepAwake.Describe(ex)}");
        }
    }

    private sealed class ActionCommand(string name, string label, string icon, Func<Task> run) : IPluginCommand
    {
        public CommandDescriptor Descriptor { get; } = Describe(name, label, icon);
        public ButtonTargets SupportedTargets => ButtonTargets.All;
        public Task Execute(CommandContext ctx) => Guard(ctx, name, run);
    }

    private sealed class KeepAwakeToggle(KeepAwake keepAwake) : IDisplayCommand
    {
        public CommandDescriptor Descriptor { get; } = Describe(KeepAwakeCommand, "Keep awake", Icons.KeepAwake);
        public ButtonTargets SupportedTargets => ButtonTargets.All;
        public TimeSpan UpdateInterval => TimeSpan.FromSeconds(5);

        public async Task Execute(CommandContext ctx)
        {
            await Guard(ctx, KeepAwakeCommand, keepAwake.ToggleAsync).ConfigureAwait(false);
            ctx.Host.RequestButtonRefresh(KeepAwakeCommand);
        }

        public string GetText(CommandContext ctx) => ctx.Host.Tr(keepAwake.IsActive ? "On" : "Off");
    }

    private sealed class ProfileDisplay(PowerProfiles profiles) : IDisplayCommand
    {
        public CommandDescriptor Descriptor { get; } = Describe(ProfileCommand, "Power profile", Icons.Profile);
        public ButtonTargets SupportedTargets => ButtonTargets.TouchButton;
        public TimeSpan UpdateInterval => TimeSpan.FromSeconds(5);
        public Task Execute(CommandContext ctx) => Task.CompletedTask;

        public string GetText(CommandContext ctx) => profiles.Active switch
        {
            PowerProfiles.PowerSaver => ctx.Host.Tr("Power saver"),
            PowerProfiles.Balanced => ctx.Host.Tr("Balanced"),
            PowerProfiles.Performance => ctx.Host.Tr("Performance"),
            string other => other,
        };
    }

    private sealed class BatteryDisplay(Battery battery) : IDisplayCommand
    {
        public CommandDescriptor Descriptor { get; } = Describe("LinuxPower.Battery", "Battery", Icons.Battery);
        public ButtonTargets SupportedTargets => ButtonTargets.TouchButton;
        public TimeSpan UpdateInterval => TimeSpan.FromSeconds(10);
        public Task Execute(CommandContext ctx) => Task.CompletedTask;

        public string GetText(CommandContext ctx) => battery.Percent is int percent ? percent + "%" : "";
    }

    private sealed class BrightnessDial(Backlight backlight) : IAdjustmentCommand
    {
        private const string Name = "LinuxPower.Brightness";
        private const int ResetPercent = 50;

        public CommandDescriptor Descriptor { get; } = Describe(Name, "Display brightness", Icons.Brightness);
        public ButtonTargets SupportedTargets => ButtonTargets.RotaryEncoder;

        public Task ApplyAdjustment(CommandContext ctx, int ticks) =>
            Set(ctx, Backlight.Step(Backlight.Percent() ?? ResetPercent, ticks));

        public Task ApplyReset(CommandContext ctx) => Set(ctx, ResetPercent);

        // Off a dial there is no direction, so act as the press does.
        public Task Execute(CommandContext ctx) => ApplyReset(ctx);

        public AdjustmentValue? GetValue(CommandContext ctx) =>
            Backlight.Percent() is int percent ? new AdjustmentValue(percent / 100.0, percent + "%") : null;

        private Task Set(CommandContext ctx, int percent) => Guard(ctx, Name, async () =>
        {
            if (!await backlight.SetPercentAsync(percent).ConfigureAwait(false))
                ctx.Host.Logger.Warn($"{Name}: this machine has no display backlight.");
        });
    }
}
