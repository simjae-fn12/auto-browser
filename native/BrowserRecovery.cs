using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace OinziBrowser;

// The chrome page and every tab share one msedgewebview2 browser process. When it dies, every WebView2 control is
// closed for good and the window is left empty, so Oinzi builds a new environment and chrome page, and puts the
// open tabs back to sleep on their last address; the tab in view reloads at once, the rest when they are used.
public sealed partial class BrowserForm
{
    private const string EngineRestartedNotice = "브라우저 엔진이 멈춰서 다시 시작했어요. 열려 있던 탭은 다시 불러옵니다.";
    private readonly List<DateTime> engineExits = [];
    private bool shuttingDown;
    private bool recovering;
    private string? recoveryNotice;

    private async Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        var created = await CoreWebView2Environment.CreateAsync(null, Path.Combine(dataDir, "profile"),
            new CoreWebView2EnvironmentOptions { AreBrowserExtensionsEnabled = true });
        created.BrowserProcessExited += (_, e) => QueueEngineRecovery(created, $"{e.BrowserProcessExitKind} pid {e.BrowserProcessId}");
        return created;
    }

    private WebView2 NewChromeView(Color background)
    {
        var view = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = background };
        view.KeyDown += OnShortcut;
        return view;
    }

    private PageView NewPageView()
    {
        var view = new PageView { Dock = DockStyle.Fill };
        view.KeyDown += OnShortcut;
        return view;
    }

    // The chrome page's own failures: its renderer alone can be reloaded, a dead browser process needs everything rebuilt.
    private void WatchChromeProcess(CoreWebView2 core, CoreWebView2Environment owner)
    {
        core.ProcessFailed += (_, e) =>
        {
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) QueueEngineRecovery(owner, "ProcessFailed " + e.Reason);
            else if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited && !shuttingDown && !IsDisposed)
                BeginInvoke(() =>
                {
                    if (chromeView.CoreWebView2 != core) return;
                    LogEngine("chrome renderer exited: " + e.Reason);
                    ResetChromeState();
                    recoveryNotice = "화면을 다시 불러왔어요.";
                    try { core.Reload(); }
                    catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
                });
        };
    }

    // Both ProcessFailed and BrowserProcessExited report the same death; whichever comes first starts the recovery.
    private void QueueEngineRecovery(CoreWebView2Environment failed, string reason)
    {
        if (shuttingDown || IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() => _ = RecoverEngineAsync(failed, reason));
    }

    private async Task RecoverEngineAsync(CoreWebView2Environment failed, string reason)
    {
        if (shuttingDown || IsDisposed || recovering || environment != failed) return;
        recovering = true;
        try
        {
            LogEngine("browser process exited: " + reason);
            var now = DateTime.UtcNow;
            engineExits.RemoveAll(time => now - time > TimeSpan.FromMinutes(2));
            engineExits.Add(now);
            // Until the new environment exists, tab and agent calls fail with "Browser is not ready" instead of starting a stray one.
            environment = null;
            ResetChromeState();
            extensionPopup?.Close();
            foreach (var tab in browserTabs.Values.ToArray()) SleepAfterEngineExit(tab);
            if (engineExits.Count > 3)
            {
                LogEngine("giving up: the browser process keeps exiting");
                MessageBox.Show(this, "브라우저 엔진이 계속 종료되고 있어요. Oinzi를 닫았다가 다시 열어 주세요.\n기록: " + EngineLogPath,
                    "Oinzi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            for (var attempt = 0; ; attempt++)
            {
                // The old process may still be letting go of the profile folder; creating a controller then fails for a moment.
                await Task.Delay(attempt == 0 ? 300 : 800);
                if (shuttingDown || IsDisposed) return;
                try
                {
                    var created = await CreateEnvironmentAsync();
                    ReplaceChromeView();
                    environment = created;
                    await InitializeChromeAsync();
                    break;
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException && attempt < 8)
                {
                    environment = null;
                    LogEngine($"restart attempt {attempt + 1} failed: {ex.Message}");
                }
            }
            ApplyProfilePrefs();
            recoveryNotice = EngineRestartedNotice;
            LogEngine("recovered");
            if (Active() is { } shown) await WakeShownAsync(shown);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or ObjectDisposedException)
        {
            LogEngine("recovery failed: " + ex);
            if (!IsDisposed)
                MessageBox.Show(this, "브라우저 엔진을 다시 시작하지 못했어요. Oinzi를 닫았다가 다시 열어 주세요.\n" + ex.Message,
                    "Oinzi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { recovering = false; }
    }

    // The chrome page starts over, so whatever it had open (palette, settings, sidebar animation) is gone with it.
    private void ResetChromeState()
    {
        chromeReady = false;
        paletteOpen = false;
        sidebarPreparing = false;
        sidebarMotion = false;
        viewport.Visible = true;
    }

    private void ReplaceChromeView()
    {
        var old = chromeView;
        chromeView = NewChromeView(old.DefaultBackgroundColor);
        Controls.Add(chromeView);
        Controls.Remove(old);
        try { old.Dispose(); }
        catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
        viewport.BringToFront();
    }

    // A tab that had a WebView2 gets a fresh control and waits asleep on the last address it showed.
    private void SleepAfterEngineExit(BrowserTab tab)
    {
        if (tab.Asleep && tab.Waking == null) return;
        var old = tab.View;
        var view = NewPageView();
        tab.Page.Controls.Add(view);
        tab.Page.Controls.Remove(old);
        try { old.Dispose(); }
        catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
        tab.View = view;
        if (tab.Restore == null)
        {
            var known = Uri.TryCreate(tab.LastUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "file";
            // A page that never had an address has nothing to reload: the person gets the home page, an agent a blank tab.
            if (known || !tab.Agent)
                tab.Restore = new SavedTab(known ? tab.LastUrl : HomeUrl, tab.Space, false, tab.Profile, known ? tab.LastTitle : "", known ? tab.LastFavicon : "");
        }
        tab.Asleep = true;
        tab.RestoreStarted = false;
        tab.Waking = null;
        tab.Restoring = null;
        tab.ThumbCapture = null;
        tab.Loading = false;
        tab.Frames.Clear();
        tab.LoginSecrets.Clear();
        tab.DocumentSerial++;
        UpdateTitle(tab);
    }

    private string EngineLogPath => Path.Combine(dataDir, "logs", "engine.log");

    private void LogEngine(string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(EngineLogPath)!);
            File.AppendAllText(EngineLogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
