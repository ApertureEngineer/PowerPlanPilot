using System.Globalization;
using System.Text.RegularExpressions;

namespace PowerPlanPilot;

internal sealed partial class PowerPlanService
{
    private readonly SemaphoreSlim _commandLock = new(1, 1);
    private readonly IPowerCfgRunner _powerCfgRunner;

    public PowerPlanService(IPowerCfgRunner? powerCfgRunner = null)
    {
        _powerCfgRunner = powerCfgRunner ?? new PowerCfgRunner();
    }

    public async Task<IReadOnlyList<PowerPlan>> GetPowerPlansAsync(CancellationToken token)
    {
        await _commandLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(GetPowerPlans, token).ConfigureAwait(false);
        }
        finally
        {
            _commandLock.Release();
        }
    }

    private IReadOnlyList<PowerPlan> GetPowerPlans()
    {
        var result = RunPowerCfg("/L");
        return ParsePowerPlans(result.Output);
    }

    public async Task<(bool Switched, string PlanName)> ActivateIfNeededAsync(Guid id, CancellationToken token)
    {
        await _commandLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var plan = GetPowerPlans().FirstOrDefault(plan => plan.Id == id);
                token.ThrowIfCancellationRequested();
                if (plan?.IsActive == true)
                    return (false, plan.Name);

                RunPowerCfg($"/S {id:D}");
                return (true, plan?.Name ?? "target power plan");
            }, token).ConfigureAwait(false);
        }
        finally
        {
            _commandLock.Release();
        }
    }

    internal static IReadOnlyList<PowerPlan> ParsePowerPlans(string output)
    {
        var plans = new List<PowerPlan>();

        foreach (var rawLine in output.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var line = rawLine.Trim();
            var match = PowerPlanLineRegex().Match(line);
            if (!match.Success)
            {
                continue;
            }

            if (!Guid.TryParse(match.Groups["id"].Value, out var id))
            {
                continue;
            }

            var label = match.Groups["label"].Value.Trim();
            var isActive = line.EndsWith('*');
            plans.Add(new PowerPlan(id, label, isActive));
        }

        return plans
            .OrderByDescending(plan => plan.IsActive)
            .ThenBy(plan => plan.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private PowerCfgResult RunPowerCfg(string arguments)
    {
        var result = _powerCfgRunner.Run(arguments);
        if (result.ExitCode == 0)
        {
            return result;
        }

        var message = string.Format(
            CultureInfo.CurrentCulture,
            "powercfg {0} failed with exit code {1}.",
            arguments,
            result.ExitCode);

        throw new PowerPlanCommandException(message, result.ExitCode, result.Output, result.Error);
    }

    [GeneratedRegex(@"(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}).*?\((?<label>.+)\)\s*\*?$")]
    private static partial Regex PowerPlanLineRegex();
}
