namespace PowerPlanPilot.Tests;

public sealed class PowerPlanServiceTests
{
    [Fact]
    public async Task ConcurrentSwitchesCheckTheActivePlanInsideTheLock()
    {
        using var runner = new ControlledPowerCfg();
        var service = new PowerPlanService(runner);
        var first = service.ActivateIfNeededAsync(runner.Target, CancellationToken.None);
        await runner.ListStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = service.ActivateIfNeededAsync(runner.Target, CancellationToken.None);
        runner.AllowList.Set();

        Assert.True((await first).Switched);
        var result = await second;
        Assert.False(result.Switched);
        Assert.Equal("Höchstleistung (ÄÖÜ äöü ß + #)", result.PlanName);
        Assert.Equal(1, runner.SwitchCount);
    }

    [Fact]
    public async Task TrayRefreshDuringSwitchReadsTheNewActivePlan()
    {
        using var runner = new ControlledPowerCfg();
        var service = new PowerPlanService(runner);
        var switching = service.ActivateIfNeededAsync(runner.Target, CancellationToken.None);
        await runner.ListStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var refresh = service.GetPowerPlansAsync(CancellationToken.None);
        runner.AllowList.Set();

        await switching;
        var plan = Assert.Single(await refresh);
        Assert.True(plan.IsActive);
        Assert.Equal(runner.Target, plan.Id);
    }

    [Fact]
    public async Task CancelledDecisionCannotActivateAfterSlowListCompletes()
    {
        using var runner = new ControlledPowerCfg();
        using var cancellation = new CancellationTokenSource();
        var service = new PowerPlanService(runner);
        var pending = service.ActivateIfNeededAsync(runner.Target, cancellation.Token);
        await runner.ListStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        runner.AllowList.Set();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, runner.SwitchCount);
    }

    private sealed class ControlledPowerCfg : IPowerCfgRunner, IDisposable
    {
        public Guid Target { get; } = Guid.NewGuid();
        public TaskCompletionSource ListStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim AllowList { get; } = new(false);
        public int SwitchCount { get; private set; }

        public PowerCfgResult Run(string arguments)
        {
            if (arguments == "/L")
            {
                ListStarted.TrySetResult();
                if (!AllowList.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("The calling thread was blocked listing plans.");
                var marker = SwitchCount == 0 ? "" : "*";
                return new(0, $"{Target} (Höchstleistung (ÄÖÜ äöü ß + #)) {marker}", "");
            }

            Assert.Equal($"/S {Target:D}", arguments);
            SwitchCount++;
            return new(0, "", "");
        }

        public void Dispose() => AllowList.Dispose();
    }
}
