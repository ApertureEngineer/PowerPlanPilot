namespace PowerPlanPilot.Tests;

public sealed class SettingsTests
{
    [Fact]
    public void FailedSavePreservesLiveNumbersAndProcessSelections()
    {
        var original = new AutomationSettings { IdleMinutes = 17, ProcessNames = ["worker.exe"] };
        using var controller = new AutomationController(new PowerPlanService(), original);

        Assert.Throws<IOException>(() => controller.UpdateSettings(candidate =>
        {
            candidate.IdleMinutes = 20;
            candidate.ProcessNames.Clear();
        }, _ => throw new IOException("Disk full")));

        Assert.Same(original, controller.Settings);
        Assert.Equal(17, controller.Settings.IdleMinutes);
        Assert.Equal(["worker.exe"], controller.Settings.ProcessNames);
    }

    [Fact]
    public void SavedEditsSurviveRestartAndMigrateLegacySelection()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "automation.json");
            File.WriteAllText(path, """{"ProcessName":"worker.exe","IdleMinutes":17}""");
            var store = new AutomationSettingsStore(path);
            var original = store.Load().Settings;
            using var controller = new AutomationController(new PowerPlanService(), original);
            controller.UpdateSettings(candidate =>
            {
                candidate.IdleMinutes = 20;
                candidate.ProcessNames.Add("helper.exe");
            }, store.Save);

            var reloaded = new AutomationSettingsStore(path).Load();
            Assert.Null(reloaded.WarningMessage);
            Assert.Equal(20, reloaded.Settings.IdleMinutes);
            Assert.Equal(controller.Settings.ProcessNames, reloaded.Settings.ProcessNames);
            Assert.Equal(["worker.exe", "helper.exe"], reloaded.Settings.ProcessNames);
            Assert.Equal(17, original.IdleMinutes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
