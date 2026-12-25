using System.Windows.Forms;

namespace PowerPlanPilot.Tests;

public sealed class AutomationRulesTests
{
    private readonly Guid _eco = Guid.NewGuid();
    private readonly Guid _boost = Guid.NewGuid();
    private readonly Workers _workers = new();
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
    private TimeSpan _idle;
    private PowerLineStatus _power = PowerLineStatus.Unknown;
    private SystemCpuTimes _times;

    private AutomationRules CreateRules(AutomationMode mode)
    {
        var settings = new AutomationSettings
        {
            Mode = mode,
            IsEnabled = true,
            TargetPowerPlanId = _eco,
            ScaleUpPowerPlanId = _boost,
            ProcessNames = ["worker.exe", "helper.exe"],
            ProcessHighUsageMinutes = 1,
            ProcessLowUsageMinutes = 1,
        };
        return new(settings, new ProcessCpuSampler(_workers, () => _now),
            new SystemCpuSampler(() => _times), () => _power, () => _now, () => _idle);
    }

    [Fact]
    public void IdleRuleWaitsUntilThresholdAndRespectsDisabledAutomation()
    {
        var rules = CreateRules(AutomationMode.IdleTime);
        _idle = TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1);
        Assert.Null(rules.Evaluate().Target);
        _idle += TimeSpan.FromSeconds(1);
        Assert.Equal(_eco, rules.Evaluate().Target);
        rules.Settings.IsEnabled = false;
        Assert.Null(rules.Evaluate().Target);
    }

    [Theory]
    [InlineData(PowerLineStatus.Online)]
    [InlineData(PowerLineStatus.Offline)]
    public void EnabledPowerSourceTakesPriorityEvenWhenItsPlanIsMissing(PowerLineStatus source)
    {
        var rules = CreateRules(AutomationMode.IdleTime);
        rules.Settings.SwitchOnAcPower = rules.Settings.SwitchOnBattery = true;
        _idle = TimeSpan.FromHours(2);
        _power = source;
        Assert.Null(rules.Evaluate().Target);

        rules.Settings.AcPowerPlanId = Guid.NewGuid();
        rules.Settings.BatteryPowerPlanId = Guid.NewGuid();
        var expected = source == PowerLineStatus.Online ? rules.Settings.AcPowerPlanId : rules.Settings.BatteryPowerPlanId;
        Assert.Equal(expected, rules.Evaluate().Target);
        _power = PowerLineStatus.Unknown;
        Assert.Equal(_eco, rules.Evaluate().Target);
    }

    private Guid? SystemSample(AutomationRules rules, uint percent, int seconds)
    {
        _now += TimeSpan.FromSeconds(seconds);
        _times = new(_times.Idle + (100 - percent), _times.Kernel + 100, 0);
        return rules.Evaluate().Target;
    }

    [Fact]
    public void SystemCpuRequiresContinuousHighAndLowWindows()
    {
        var rules = CreateRules(AutomationMode.SystemCpu);
        Assert.Null(rules.Evaluate().Target);
        Assert.Null(SystemSample(rules, 50, 15));
        Assert.Null(SystemSample(rules, 49, 59));
        Assert.Null(SystemSample(rules, 50, 15));
        Assert.Null(SystemSample(rules, 50, 59));
        Assert.Equal(_boost, SystemSample(rules, 50, 1));
        Assert.Null(SystemSample(rules, 10, 15));
        Assert.Null(SystemSample(rules, 11, 299));
        Assert.Null(SystemSample(rules, 10, 15));
        Assert.Null(SystemSample(rules, 10, 299));
        Assert.Equal(_eco, SystemSample(rules, 10, 1));
    }

    [Fact]
    public void EarlyIdleScaleDownNeedsBothIdleTimeAndOneMinuteOfLowCpu()
    {
        var rules = CreateRules(AutomationMode.SystemCpu);
        rules.Settings.SystemIdleScaleDown = true;
        _idle = TimeSpan.FromHours(1);
        Assert.Null(rules.Evaluate().Target);
        Assert.Null(SystemSample(rules, 20, 120));
        Assert.Null(SystemSample(rules, 5, 15));
        Assert.Null(SystemSample(rules, 5, 59));
        _idle = TimeSpan.Zero;
        Assert.Null(SystemSample(rules, 5, 1));
        _idle = TimeSpan.FromMinutes(30);
        Assert.Equal(_eco, SystemSample(rules, 5, 15));
    }

    [Fact]
    public void CombinedWorkerLoadScalesUpAndExitResetsLowUsageWindow()
    {
        var rules = CreateRules(AutomationMode.ProcessCpu);
        Assert.Null(rules.Evaluate().Target);
        _workers.SetBoth(TimeSpan.Zero);
        Assert.Null(rules.Evaluate().Target);
        var load = TimeSpan.FromSeconds(15 * Environment.ProcessorCount * 0.30);
        _now += TimeSpan.FromSeconds(15);
        _workers.SetBoth(load);
        Assert.Null(rules.Evaluate().Target);
        _now += TimeSpan.FromMinutes(1);
        _workers.SetBoth(load * 5);
        Assert.Equal(_boost, rules.Evaluate().Target);

        _now += TimeSpan.FromSeconds(15);
        Assert.Null(rules.Evaluate().Target);
        _now += TimeSpan.FromHours(1);
        _workers.Samples.Clear();
        Assert.Null(rules.Evaluate().Target);
        _workers.SetBoth(TimeSpan.Zero);
        Assert.Null(rules.Evaluate().Target);
        _now += TimeSpan.FromMinutes(1);
        Assert.Null(rules.Evaluate().Target);
        _now += TimeSpan.FromMinutes(1);
        Assert.Equal(_eco, rules.Evaluate().Target);
    }

    private sealed class Workers : IProcessCpuSampleSource
    {
        public Dictionary<string, ProcessSample> Samples { get; } = [];

        public void SetBoth(TimeSpan cpuTime)
        {
            Samples["worker.exe"] = new(1, cpuTime);
            Samples["helper.exe"] = new(2, cpuTime);
        }

        public IReadOnlyList<ProcessSample> GetCurrentSamples(string name) =>
            Samples.TryGetValue(name, out var sample) ? [sample] : [];
    }
}
