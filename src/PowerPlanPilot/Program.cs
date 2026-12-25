namespace PowerPlanPilot;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        using var tray = new TrayApplicationContext(new PowerPlanService());
        Application.Run(tray);
    }
}
