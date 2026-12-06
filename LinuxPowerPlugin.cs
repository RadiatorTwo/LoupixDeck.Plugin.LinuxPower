using System.Diagnostics;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.LinuxPower;

public sealed class LinuxPowerPlugin : LoupixPlugin
{
    private const string Group = "Linux Power";

    private readonly PowerClient _power = new();
    private readonly Lock _awakeLock = new();
    private Process? _awake;
    private IPluginHost? _host;

    public override PluginMetadata Metadata { get; } = new()
    {
        Id = "linuxpower",
        Name = "Linux Power",
        Version = new Version(1, 0, 0),
        SdkVersion = SdkInfo.Version,
        Author = "RadiatorTwo",
        Description = "Suspend, reboot, power off, power profiles, keep-awake, battery and display brightness."
    };

    public override void Initialize(IPluginHost host) => _host = host;

    public override IEnumerable<IPluginCommand> GetCommands() =>
    [
        new ActionCommand("LinuxPower.Suspend", "Suspend", _power.Suspend),
        new ActionCommand("LinuxPower.Reboot", "Reboot", _power.Reboot),
        new ActionCommand("LinuxPower.PowerOff", "Power off", _power.PowerOff),
        new KeepAwakeCommand(this),
        new ActionCommand("LinuxPower.ProfilePowerSaver", "Power saver", () => _power.SetProfile("power-saver")),
        new ActionCommand("LinuxPower.ProfileBalanced", "Balanced", () => _power.SetProfile("balanced")),
        new ActionCommand("LinuxPower.ProfilePerformance", "Performance", () => _power.SetProfile("performance")),
        new ProfileDisplay(_power),
        new BatteryDisplay(),
        new BrightnessDial(),
    ];

    public override void Shutdown() => ReleaseAwake();

    private bool IsAwake
    {
        get
        {
            lock (_awakeLock)
                return _awake is { HasExited: false };
        }
    }

    private void ToggleAwake()
    {
        lock (_awakeLock)
        {
            if (_awake is { HasExited: false })
            {
                ReleaseAwake();
                return;
            }
            _awake?.Dispose();
            _awake = PowerClient.KeepAwake();
            if (_awake == null)
                _host?.Logger.Warn("Keep awake needs systemd-inhibit, which was not found.");
        }
    }

    private void ReleaseAwake()
    {
        lock (_awakeLock)
        {
            if (_awake == null)
                return;
            try
            {
                if (!_awake.HasExited)
                    _awake.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // The inhibitor already exited.
            }
            _awake.Dispose();
            _awake = null;
        }
    }

    private static CommandDescriptor Describe(string name, string label) =>
        new() { CommandName = name, DisplayName = label, Group = Group };

    private static async Task Guard(CommandContext ctx, string name, Func<Task<bool>> run)
    {
        try
        {
            if (!await run())
                ctx.Host.Logger.Warn($"{name} failed or its tool was not found.");
        }
        catch (Exception ex)
        {
            ctx.Host.Logger.Error($"{name} failed", ex);
        }
    }

    private sealed class ActionCommand(string name, string label, Func<Task<bool>> run) : IPluginCommand
    {
        public CommandDescriptor Descriptor { get; } = Describe(name, label);
        public ButtonTargets SupportedTargets => ButtonTargets.All;
        public Task Execute(CommandContext ctx) => Guard(ctx, name, run);
    }

    private sealed class KeepAwakeCommand(LinuxPowerPlugin plugin) : IDisplayCommand
    {
        public CommandDescriptor Descriptor { get; } = Describe("LinuxPower.KeepAwake", "Keep awake");
        public ButtonTargets SupportedTargets => ButtonTargets.All;
        public TimeSpan UpdateInterval => TimeSpan.FromSeconds(2);

        public Task Execute(CommandContext ctx)
        {
            try
            {
                plugin.ToggleAwake();
                ctx.Host.RequestButtonRefresh(Descriptor.CommandName);
            }
            catch (Exception ex)
            {
                ctx.Host.Logger.Error("Keep awake failed", ex);
            }
            return Task.CompletedTask;
        }

        public string GetText(CommandContext ctx) => ctx.Host.Tr(plugin.IsAwake ? "On" : "Off");
    }

    private sealed class ProfileDisplay(PowerClient power) : IDisplayCommand
    {
        public CommandDescriptor Descriptor { get; } = Describe("LinuxPower.Profile", "Power profile");
        public ButtonTargets SupportedTargets => ButtonTargets.TouchButton;
        public TimeSpan UpdateInterval => TimeSpan.FromSeconds(5);
        public Task Execute(CommandContext ctx) => Task.CompletedTask;
        public string GetText(CommandContext ctx) => power.Profile();
    }

    private sealed class BatteryDisplay : IDisplayCommand
    {
        public CommandDescriptor Descriptor { get; } = Describe("LinuxPower.Battery", "Battery");
        public ButtonTargets SupportedTargets => ButtonTargets.TouchButton;
        public TimeSpan UpdateInterval => TimeSpan.FromSeconds(10);
        public Task Execute(CommandContext ctx) => Task.CompletedTask;

        public string GetText(CommandContext ctx)
        {
            int? percent = PowerClient.BatteryPercent();
            return percent == null ? "" : percent + "%";
        }
    }

    private sealed class BrightnessDial : IAdjustmentCommand
    {
        public CommandDescriptor Descriptor { get; } = Describe("LinuxPower.Brightness", "Display brightness");
        public ButtonTargets SupportedTargets => ButtonTargets.RotaryEncoder;

        public Task ApplyAdjustment(CommandContext ctx, int ticks) =>
            Guard(ctx, Descriptor.CommandName, () => PowerClient.SetBrightness(PowerClient.Step(PowerClient.BrightnessPercent() ?? 0, ticks)));

        public Task ApplyReset(CommandContext ctx) =>
            Guard(ctx, Descriptor.CommandName, () => PowerClient.SetBrightness(50));

        // Off a dial there is no direction, so act as the press does.
        public Task Execute(CommandContext ctx) => ApplyReset(ctx);

        public AdjustmentValue? GetValue(CommandContext ctx)
        {
            int? percent = PowerClient.BrightnessPercent();
            return percent == null ? null : new AdjustmentValue(percent.Value / 100.0, percent + "%");
        }
    }
}
