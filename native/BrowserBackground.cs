namespace OinziBrowser;

// `oinzi.exe --background`: workers and scheduled jobs start Oinzi without a window. It lives in the tray, agents work as
// usual (their tabs are never on screen anyway), and the tray icon, a shortcut click or a finished-task notice shows it.
public sealed partial class BrowserForm
{
    internal static bool StartInBackground { get; set; }
    private bool revealed;
    private bool initializeStarted;
    private bool backgroundStarted;

    // Application.Run makes the form visible; in background mode it gets a handle (WebView2 needs one) but stays hidden.
    // Shown never fires then, so initialization is started here instead.
    protected override void SetVisibleCore(bool value)
    {
        if (value && StartInBackground && !revealed)
        {
            if (!backgroundStarted)
            {
                backgroundStarted = true;
                if (!IsHandleCreated) CreateHandle();
                // A hidden TabControl never gets a handle, so its pages keep the default 200x100 and agent tabs render tiny.
                _ = viewport.Handle;
                _ = tabs.Handle;
                PerformLayout();
                BeginInvoke(new Action(() =>
                {
                    EnsureTrayIcon();
                    _ = StartInitializeAsync();
                }));
            }
            value = false;
        }
        base.SetVisibleCore(value);
    }

    private Task StartInitializeAsync()
    {
        if (initializeStarted) return Task.CompletedTask;
        initializeStarted = true;
        return InitializeAsync();
    }

    // Brings Oinzi on screen, whether it was hidden in the tray or minimized.
    private void RevealWindow()
    {
        if (!revealed) { revealed = true; Show(); }
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    private void EnsureTrayIcon()
    {
        if (notifyIcon != null) return;
        notifyIcon = new NotifyIcon { Icon = Icon, Text = StartInBackground && !revealed ? "Oinzi (백그라운드)" : "Oinzi", Visible = true };
        notifyIcon.BalloonTipClicked += (_, _) => RevealConversation(notifiedChat);
        notifyIcon.Click += (_, e) => { if (e is MouseEventArgs { Button: MouseButtons.Left }) RevealConversation(null); };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Oinzi 열기", null, (_, _) => RevealConversation(null));
        menu.Items.Add("종료", null, (_, _) => Close());
        notifyIcon.ContextMenuStrip = menu;
        FormClosed += (_, _) => notifyIcon.Dispose();
    }
}
