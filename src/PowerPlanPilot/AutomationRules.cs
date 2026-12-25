namespace PowerPlanPilot;

internal sealed record AutomationDecision(string Reason, Guid? Target = null);

internal sealed class AutomationRules(AutomationSettings settings, ProcessCpuSampler processCpuSampler,
    SystemCpuSampler systemCpuSampler, Func<PowerLineStatus> getPowerLineStatus,
    Func<DateTimeOffset> getUtcNow, Func<TimeSpan> getIdleTime)
{
    public AutomationSettings Settings { get; } = settings;
    private DateTimeOffset? _lowUsageSince;
    private DateTimeOffset? _highUsageSince;

    public AutomationDecision Evaluate()
    {
        if (!Settings.IsEnabled)
            return new("Automation disabled");

        if (EvaluatePowerSourceSwitch() is { } decision)
        {
            Reset();
            return decision;
        }

        return Settings.Mode switch
        {
            AutomationMode.IdleTime => EvaluateIdleTime(),
            AutomationMode.ProcessCpu => EvaluateProcessCpu(),
            AutomationMode.SystemCpu => EvaluateSystemCpu(),
            _ => new("Unknown automation mode"),
        };
    }

    public void Reset()
    {
        processCpuSampler.Reset();
        ResetSystemCpuState();
    }

    private void ResetSystemCpuState()
    {
        systemCpuSampler.Reset();
        _lowUsageSince = null;
        _highUsageSince = null;
    }

    private AutomationDecision EvaluateSystemCpu()
    {
        var cpu = systemCpuSampler.GetCpuUsagePercent();
        if (cpu is null)
        {
            _lowUsageSince = null;
            _highUsageSince = null;
            return new("Collecting system CPU baseline");
        }

        if (Settings.ScaleUpPowerPlanId is null && Settings.TargetPowerPlanId is null)
        {
            return new("System CPU automation needs a power plan");
        }

        var now = getUtcNow();
        if (cpu >= Settings.SystemHighCpuThresholdPercent)
        {
            _highUsageSince ??= now;
            _lowUsageSince = null;
        }
        else if (cpu <= Settings.SystemLowCpuThresholdPercent)
        {
            _lowUsageSince ??= now;
            _highUsageSince = null;
        }
        else
        {
            _lowUsageSince = null;
            _highUsageSince = null;
        }

        var highDuration = _highUsageSince is null ? TimeSpan.Zero : now - _highUsageSince.Value;
        var lowDuration = _lowUsageSince is null ? TimeSpan.Zero : now - _lowUsageSince.Value;
        if (Settings.ScaleUpPowerPlanId is { } scaleUp && highDuration >= TimeSpan.FromMinutes(Settings.SystemHighUsageMinutes))
        {
            return new($"System CPU high at {cpu:F1}% for {FormatDuration(highDuration)}", scaleUp);
        }

        if (Settings.TargetPowerPlanId is not null && lowDuration >= TimeSpan.FromMinutes(Settings.SystemLowUsageMinutes))
        {
            return new($"System CPU low at {cpu:F1}% for {FormatDuration(lowDuration)}", Settings.TargetPowerPlanId);
        }

        if (Settings.TargetPowerPlanId is not null && Settings.SystemIdleScaleDown &&
            lowDuration >= TimeSpan.FromMinutes(1) && getIdleTime() >= TimeSpan.FromMinutes(Settings.IdleMinutes))
        {
            return new($"Idle with low system CPU ({cpu:F1}%)", Settings.TargetPowerPlanId);
        }

        return new($"System CPU: {cpu:F1}%; high {FormatDuration(highDuration)} / {Settings.SystemHighUsageMinutes}m; low {FormatDuration(lowDuration)} / {Settings.SystemLowUsageMinutes}m");
    }

    private AutomationDecision? EvaluatePowerSourceSwitch()
    {
        var powerLineStatus = getPowerLineStatus();

        if (powerLineStatus == PowerLineStatus.Online && Settings.SwitchOnAcPower)
        {
            if (Settings.AcPowerPlanId is not { } targetPlanId)
            {
                return new("AC automation needs a power plan");
            }

            return new("On AC power", targetPlanId);
        }

        if (powerLineStatus == PowerLineStatus.Offline && Settings.SwitchOnBattery)
        {
            if (Settings.BatteryPowerPlanId is not { } targetPlanId)
            {
                return new("Battery automation needs a power plan");
            }

            return new("On battery", targetPlanId);
        }

        return null;
    }

    private AutomationDecision EvaluateIdleTime()
    {
        if (Settings.TargetPowerPlanId is null)
        {
            return new("Idle automation needs a scale-down plan");
        }

        var idleTime = getIdleTime();
        var threshold = TimeSpan.FromMinutes(Settings.IdleMinutes);

        if (idleTime >= threshold)
        {
            return new($"Idle for {FormatDuration(idleTime)}", Settings.TargetPowerPlanId);
        }

        return new($"Waiting for idle time: {FormatDuration(idleTime)} / {Settings.IdleMinutes}m");
    }

    private AutomationDecision EvaluateProcessCpu()
    {
        if (Settings.ProcessNames.Count == 0)
        {
            return new("Automation needs a process");
        }

        var usage = processCpuSampler.GetCpuUsagePercent(Settings.ProcessNames);
        if (!usage.HasRunningProcess)
        {
            _lowUsageSince = null;
            _highUsageSince = null;
            return new("Waiting for a selected process to start");
        }

        if (!usage.HasBaseline)
        {
            _lowUsageSince = null;
            _highUsageSince = null;
            return new("Collecting CPU baseline for selected processes");
        }

        if (Settings.TargetPowerPlanId is null && Settings.ScaleUpPowerPlanId is null)
        {
            return new("Process automation needs a power plan");
        }

        var canScaleDown = Settings.TargetPowerPlanId is not null;
        var canScaleUp = Settings.ScaleUpPowerPlanId is not null;
        var isHighUsage = canScaleUp && usage.Percent >= Settings.ProcessHighCpuThresholdPercent;
        var isLowUsage = canScaleDown && usage.Percent <= Settings.ProcessCpuThresholdPercent;
        var now = getUtcNow();

        if (isHighUsage)
        {
            _highUsageSince ??= now;
            _lowUsageSince = null;
        }
        else if (isLowUsage)
        {
            _lowUsageSince ??= now;
            _highUsageSince = null;
        }
        else
        {
            _lowUsageSince = null;
            _highUsageSince = null;
        }

        var lowUsageDuration = _lowUsageSince is null ? TimeSpan.Zero : now - _lowUsageSince.Value;
        var highUsageDuration = _highUsageSince is null ? TimeSpan.Zero : now - _highUsageSince.Value;
        var requiredLowDuration = TimeSpan.FromMinutes(Settings.ProcessLowUsageMinutes);
        var requiredHighDuration = TimeSpan.FromMinutes(Settings.ProcessHighUsageMinutes);

        if (canScaleUp && highUsageDuration >= requiredHighDuration)
        {
            return new($"Selected processes high at {usage.Percent:F1}% CPU for {FormatDuration(highUsageDuration)}", Settings.ScaleUpPowerPlanId);
        }

        if (canScaleDown && lowUsageDuration >= requiredLowDuration)
        {
            return new(
                $"Selected processes low at {usage.Percent:F1}% CPU for {FormatDuration(lowUsageDuration)}", Settings.TargetPowerPlanId);
        }

        return new(FormatProcessStatus(usage.Percent, lowUsageDuration, highUsageDuration));
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1)
        {
            return $"{(int)duration.TotalHours}h {duration.Minutes}m";
        }

        if (duration.TotalMinutes >= 1)
        {
            return $"{(int)duration.TotalMinutes}m {duration.Seconds}s";
        }

        return $"{Math.Max(0, duration.Seconds)}s";
    }

    private string FormatProcessStatus(double cpuPercent, TimeSpan lowUsageDuration, TimeSpan highUsageDuration)
    {
        var status = $"Selected processes: {cpuPercent:F1}% CPU";

        if (Settings.ScaleUpPowerPlanId is not null)
        {
            status += $"; high {FormatDuration(highUsageDuration)} / {Settings.ProcessHighUsageMinutes}m";
        }

        if (Settings.TargetPowerPlanId is not null)
        {
            status += $"; low {FormatDuration(lowUsageDuration)} / {Settings.ProcessLowUsageMinutes}m";
        }

        return status;
    }
}
