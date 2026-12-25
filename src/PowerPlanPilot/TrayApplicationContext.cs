using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PowerPlanPilot;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private static readonly Padding MenuItemPadding = new(2, 3, 8, 3);
    private static readonly Padding HeaderPadding = new(2, 4, 8, 4);

    private readonly AutomationController _automationController;
    private readonly AutomationMenuBuilder _automationMenuBuilder;
    private readonly AutomationSettingsStore _settingsStore = new();
    private readonly PowerPlanService _powerPlanService;
    private readonly IProcessNameProvider _processNameProvider;
    private readonly ContextMenuStrip _menu = new();
    private readonly NativeWindow _menuOwnerWindow = new();
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _trayIcon;
    private readonly Font _headerFont;
    private readonly string? _settingsWarning;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _refresh;
    private StatusToastForm? _statusToast;

    public TrayApplicationContext(PowerPlanService powerPlanService)
        : this(powerPlanService, new SystemProcessService())
    {
    }

    private TrayApplicationContext(PowerPlanService powerPlanService, IProcessNameProvider processNameProvider)
    {
        _powerPlanService = powerPlanService;
        _processNameProvider = processNameProvider;

        var loadResult = _settingsStore.Load();
        _settingsWarning = loadResult.WarningMessage;
        _automationController = new AutomationController(_powerPlanService, loadResult.Settings);
        _automationController.StatusChanged += OnAutomationStatusChanged;
        _trayIcon = TrayIconFactory.CreateIcon();

        ConfigureMenu();
        _menuOwnerWindow.CreateHandle(new CreateParams());
        _headerFont = new Font(_menu.Font, FontStyle.Bold);
        _automationMenuBuilder = new AutomationMenuBuilder(
            _menu,
            _automationController,
            AddHeaderItem,
            AddDisabledItem,
            CreateMenuItem,
            CreateCheckedMenuItem,
            UpdateAutomationSetting,
            PromptForInteger,
            PromptForDouble,
            _settingsWarning);

        _notifyIcon = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = "PowerPlanPilot",
            Visible = true,
        };

        _notifyIcon.MouseUp += OnTrayMouseUp;
        _automationController.Start();

        if (!string.IsNullOrWhiteSpace(_settingsWarning))
        {
            ShowStatus(_settingsWarning);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_lifetime.IsCancellationRequested)
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
            _notifyIcon.MouseUp -= OnTrayMouseUp;
            _automationController.StatusChanged -= OnAutomationStatusChanged;
            CloseStatusToast();
            _automationController.Dispose();
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _trayIcon.Dispose();
            _menu.Dispose();
            _menuOwnerWindow.DestroyHandle();
            _headerFont.Dispose();
        }

        base.Dispose(disposing);
    }

    private void OnTrayMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button is not (MouseButtons.Left or MouseButtons.Right))
        {
            return;
        }

        ShowTrayMenu();
    }

    private void ShowTrayMenu()
    {
        _ = RefreshMenuAsync();
        NativeMethods.SetForegroundWindow(_menuOwnerWindow.Handle);
        _menu.Show(Cursor.Position);
        NativeMethods.PostMessage(_menuOwnerWindow.Handle, NativeMethods.WmNull, IntPtr.Zero, IntPtr.Zero);
    }

    private async Task RefreshMenuAsync()
    {
        _refresh?.Cancel();
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _refresh = refresh;
        var token = refresh.Token;
        ClearMenuItems();
        AddDisabledItem("Loading power plans…");
        AddUtilityItems();

        IReadOnlyList<PowerPlan> plans;
        IReadOnlyList<string> openProcesses;
        try
        {
            plans = await _powerPlanService.GetPowerPlansAsync(token);
            openProcesses = await Task.Run(_processNameProvider.GetOpenProcessNames, token);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ClearMenuItems();
            AddDisabledItem("Could not load tray menu");
            AddDisabledItem(ex.Message);
            AddSeparator();
            _automationMenuBuilder.AddAutomationItems([], []);
            AddUtilityItems();
            return;
        }
        finally
        {
            if (_refresh == refresh)
                _refresh = null;
        }

        ClearMenuItems();
        AddHeaderItem("Power plans");
        if (plans.Count == 0)
        {
            AddDisabledItem("No Windows power plans found");
        }
        else
        {
            foreach (var plan in plans)
            {
                _menu.Items.Add(CreateCheckedMenuItem(plan.Name, plan.IsActive, OnPowerPlanClick, plan));
            }
        }

        AddSeparator();
        _automationMenuBuilder.AddAutomationItems(plans, openProcesses);
        AddSeparator();
        AddUtilityItems();
    }

    private async void OnPowerPlanClick(object? sender, EventArgs e)
    {
        if (sender is not ToolStripMenuItem { Tag: PowerPlan plan })
        {
            return;
        }

        try
        {
            await _powerPlanService.ActivateIfNeededAsync(plan.Id, _lifetime.Token);
            if (_lifetime.IsCancellationRequested)
                return;
            ShowStatus($"Switched to {plan.Name}");
        }
        catch (Exception) when (_lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.Message,
                "PowerPlanPilot",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        if (_menu.Visible && !_lifetime.IsCancellationRequested)
            await RefreshMenuAsync();
    }

    private void AddUtilityItems()
    {
        AddHeaderItem("Tools");
        AddPaddedItem(_menu.Items, CreateMenuItem("Refresh", async (_, _) => await RefreshMenuAsync()));
        AddPaddedItem(_menu.Items, CreateMenuItem("Windows power options", (_, _) => OpenWindowsPowerOptions()));
        AddPaddedItem(_menu.Items, CreateCheckedMenuItem("Start with Windows", AutostartManager.IsEnabled(), (_, _) => ToggleAutostart()));
        AddPaddedItem(_menu.Items, CreateMenuItem("Info", (_, _) => ShowInfo()));
        AddPaddedItem(_menu.Items, CreateMenuItem("Exit", (_, _) => ExitThread()));
    }

    private void OpenWindowsPowerOptions()
    {
        try
        {
            StartShellProcess("control.exe", "powercfg.cpl");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.Message,
                "PowerPlanPilot",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private async void ToggleAutostart()
    {
        try
        {
            AutostartManager.SetEnabled(!AutostartManager.IsEnabled());
            ShowStatus(AutostartManager.IsEnabled() ? "Autostart enabled" : "Autostart disabled");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.Message,
                "PowerPlanPilot",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        if (_menu.Visible && !_lifetime.IsCancellationRequested)
            await RefreshMenuAsync();
    }

    private void ShowInfo()
    {
        using var aboutForm = new AboutForm();
        aboutForm.ShowDialog();
    }

    private static void StartShellProcess(string fileName, string arguments)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = true,
        });
    }

    private void AddHeaderItem(string text)
    {
        var header = new ToolStripLabel(text)
        {
            Enabled = false,
            Font = _headerFont,
            ForeColor = Color.FromArgb(83, 95, 110),
            Padding = HeaderPadding,
            TextAlign = ContentAlignment.MiddleLeft,
        };

        _menu.Items.Add(header);
        AddSeparator();
    }

    private void AddDisabledItem(string text)
    {
        AddPaddedItem(_menu.Items, CreateMenuItem(text, enabled: false));
    }

    private static ToolStripMenuItem CreateMenuItem(string text, EventHandler? onClick = null, object? tag = null, bool enabled = true)
    {
        var item = new ToolStripMenuItem(text)
        {
            DisplayStyle = ToolStripItemDisplayStyle.Text,
            Enabled = enabled,
            Padding = MenuItemPadding,
            Tag = tag,
        };

        if (onClick is not null)
        {
            item.Click += onClick;
        }

        return item;
    }

    private static ToolStripMenuItem CreateCheckedMenuItem(string text, bool isChecked, EventHandler? onClick = null, object? tag = null)
    {
        var item = CreateMenuItem(text, onClick, tag);
        item.Checked = isChecked;
        item.CheckOnClick = false;
        return item;
    }

    private static void AddPaddedItem(ToolStripItemCollection items, ToolStripMenuItem item)
    {
        item.Padding = MenuItemPadding;
        items.Add(item);
    }

    private void AddSeparator() => _menu.Items.Add(new ToolStripSeparator());

    private void ClearMenuItems()
    {
        while (_menu.Items.Count > 0)
        {
            var item = _menu.Items[0];
            _menu.Items.RemoveAt(0);
            item.Dispose();
        }
    }

    private void ConfigureMenu()
    {
        _menu.BackColor = Color.White;
        _menu.ForeColor = Color.FromArgb(28, 35, 45);
        _menu.Font = SystemFonts.MenuFont;
        _menu.Padding = new Padding(2, 8, 2, 8);
        _menu.Renderer = new ModernMenuRenderer();
        _menu.ShowCheckMargin = true;
        _menu.ShowImageMargin = false;
    }

    private void UpdateAutomationSetting(Action<AutomationSettings> update)
    {
        try
        {
            _automationController.UpdateSettings(update, _settingsStore.Save);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not save automation settings.\n{ex.Message}",
                "PowerPlanPilot", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void PromptForInteger(string title, string prompt, int currentValue, int minimum, int maximum, Action<AutomationSettings, int> apply)
    {
        if (NumberInputDialog.TryGetInteger(title, prompt, currentValue, minimum, maximum, out var value))
        {
            UpdateAutomationSetting(candidate => apply(candidate, value));
        }
    }

    private void PromptForDouble(string title, string prompt, double currentValue, double minimum, double maximum, Action<AutomationSettings, double> apply)
    {
        if (NumberInputDialog.TryGetDouble(title, prompt, currentValue, minimum, maximum, out var value))
        {
            UpdateAutomationSetting(candidate => apply(candidate, value));
        }
    }

    private void OnAutomationStatusChanged(object? sender, string status)
    {
        _notifyIcon.Text = status.Length > 63 ? status[..63] : status;

        if (status.StartsWith("Switched to ", StringComparison.Ordinal))
        {
            ShowStatus(status);
            if (_menu.Visible)
                _ = RefreshMenuAsync();
        }
    }

    private void ShowStatus(string message)
    {
        CloseStatusToast();

        _statusToast = new StatusToastForm(_trayIcon, message);
        _statusToast.FormClosed += OnStatusToastClosed;
        _statusToast.Show();
        _statusToast.BringToFront();
    }

    private void CloseStatusToast()
    {
        if (_statusToast is null)
        {
            return;
        }

        _statusToast.FormClosed -= OnStatusToastClosed;
        _statusToast.Close();
        _statusToast.Dispose();
        _statusToast = null;
    }

    private void OnStatusToastClosed(object? sender, FormClosedEventArgs e)
    {
        if (sender is not StatusToastForm statusToast)
        {
            return;
        }

        statusToast.FormClosed -= OnStatusToastClosed;
        statusToast.Dispose();

        if (ReferenceEquals(_statusToast, statusToast))
        {
            _statusToast = null;
        }
    }

    private static partial class NativeMethods
    {
        public const int WmNull = 0x0000;

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    }
}
