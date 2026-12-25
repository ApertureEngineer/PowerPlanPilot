namespace PowerPlanPilot;

internal sealed class AutomationController(PowerPlanService powerPlans, AutomationSettings settings) : IDisposable
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15_000 };
    private AutomationRules _rules = CreateRules(settings);
    private CancellationTokenSource _generation = new();
    private bool _evaluating;
    public AutomationSettings Settings => _rules.Settings;
    public event EventHandler<string>? StatusChanged;
    public string StatusText { get; private set; } = "Automation disabled";

    private static AutomationRules CreateRules(AutomationSettings settings) =>
        new(settings, new ProcessCpuSampler(), new SystemCpuSampler(),
            () => SystemInformation.PowerStatus.PowerLineStatus, () => DateTimeOffset.UtcNow, IdleTimeService.GetIdleTime);

    public void Start()
    {
        _timer.Tick += OnTick;
        _timer.Start();
        _ = EvaluateAsync();
    }

    public void UpdateSettings(Action<AutomationSettings> update, Action<AutomationSettings> save)
    {
        var candidate = Settings.WithUpdate(update);
        save(candidate);
        _generation.Cancel();
        _generation.Dispose();
        _generation = new();
        _rules = CreateRules(candidate);
        _evaluating = false;
        _ = EvaluateAsync();
    }

    private void OnTick(object? sender, EventArgs e) => _ = EvaluateAsync();

    private async Task EvaluateAsync()
    {
        if (_evaluating)
            return;

        _evaluating = true;
        var token = _generation.Token;
        var rules = _rules;
        try
        {
            var decision = await Task.Run(rules.Evaluate, token);
            token.ThrowIfCancellationRequested();
            var status = decision.Reason;
            if (decision.Target is { } target)
            {
                var result = await powerPlans.ActivateIfNeededAsync(target, token);
                token.ThrowIfCancellationRequested();
                status = result.Switched
                    ? $"Switched to {result.PlanName}: {decision.Reason}"
                    : $"Target power plan already active ({decision.Reason})";
            }
            SetStatus(status);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // Settings changed or the tray is closing.
        }
        catch (Exception ex)
        {
            rules.Reset();
            SetStatus($"Automation error: {ex.Message}");
        }
        finally
        {
            if (!token.IsCancellationRequested)
                _evaluating = false;
        }
    }

    private void SetStatus(string status)
    {
        if (StatusText == status)
            return;
        StatusText = status;
        StatusChanged?.Invoke(this, status);
    }

    public void Dispose()
    {
        _timer.Dispose();
        _generation.Cancel();
        _generation.Dispose();
    }
}
