using OrbKit_Quest_Completer.CDPENGINE;
using OrbKit_Quest_Completer.CORE;
using OrbKit_Quest_Completer.GUI;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Text.Json;

namespace OrbKit_Quest_Completer;

public partial class Main : Form
{
    private readonly string _appDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OrbKit");

    private readonly GameRegistry _registry;
    private readonly DummyExe _runner;
    private readonly CdpScriptProvider _scripts;
    private readonly DiscordCdpBridge _cdp;
    private List<DetectableGame> _allGames = [];
    private List<DiscordQuestInfo> _cdpQuests = [];
    private CancellationTokenSource? _activeCts;

    private readonly System.Windows.Forms.Timer _autoTimer = new();
    private readonly HashSet<string> _autoSkippedQuestIds = [];
    private bool _isAutoQueueRunning;
    private string _currentTaskLabel = string.Empty;

    private int DurationMinutes => Math.Max(1, (int)Math.Round(_sldDuration.Value));
    private int TailMaxMinutes => Math.Max(0, (int)Math.Round(_sldTail.Value));
    private int AutoIntervalMinutes => Math.Max(1, (int)Math.Round(_sldAutoInterval.Value));
    private int AutoDelayBetweenSec => Math.Max(5, (int)Math.Round(_sldAutoDelay.Value));

    public Main()
    {
        InitializeComponent();

        _txtSearch.Base.PlaceholderText = "Search Discord detectable games (e.g. Where Winds Meet, Marvel Rivals, Rust)...";
        EnableDoubleBuffering(_lvGames);
        EnableDoubleBuffering(_lvQuests);

        _registry = new GameRegistry(Path.Combine(_appDataDir, "Cache"));
        string stubPath = Path.Combine(AppContext.BaseDirectory, "STUB", "StubHost.exe");
        EnsureStubExtracted(stubPath);
        _runner = new DummyExe(Path.Combine(_appDataDir, "Games"), stubPath);
        _scripts = new CdpScriptProvider(Path.Combine(AppContext.BaseDirectory, "Scripts"));
        _cdp = new DiscordCdpBridge(_scripts, 9222);
        _autoTimer.Tick += AutoTimer_Tick;
    }

    private static void EnableDoubleBuffering(Control ctrl)
    {
        typeof(Control).GetProperty("DoubleBuffered", BindingFlags.NonPublic | BindingFlags.Instance)
            ?.SetValue(ctrl, true, null);
    }

    private static void EnsureStubExtracted(string stubPath)
    {
        try
        {
            using Stream? resStream = Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("OrbKit.StubHost.exe");

            if (resStream is null)
                return;

            if (File.Exists(stubPath) && new FileInfo(stubPath).Length == resStream.Length)
                return;

            string? dir = Path.GetDirectoryName(stubPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tempPath = stubPath + ".tmp";
            using (FileStream fs = File.Create(tempPath))
            {
                resStream.CopyTo(fs);
            }

            File.Move(tempPath, stubPath, overwrite: true);
        }
        catch
        {
            // Do nothing
        }
    }

    private async void Form1_Load(object? sender, EventArgs e)
    {
        Version? ver = Assembly.GetExecutingAssembly().GetName().Version;
        string verText = ver is null ? "v1.0.0" : $"v{ver.Major}.{ver.Minor}.{ver.Build}";
        Text = $"OrbKit Quest Completer {verText}";
        themeContainer.SubHeader = $"{verText}";
        LoadSettings();
        UpdateSliderLabels();
        navManual.Selected = true;
        SyncRightRailPanel();
        await InitializeAsync();
    }

    private void btnWinMin_Click(object? sender, EventArgs e)
    {
        WindowState = FormWindowState.Minimized;
    }
    private void btnWinClose_Click(object? sender, EventArgs e)
    {
        Close();
    }

    private void sldDuration_ValueChanged(object? sender, EventArgs e)
    {
        UpdateSliderLabels();
    }

    private void sldTail_ValueChanged(object? sender, EventArgs e)
    {
        UpdateSliderLabels();
    }

    private void UpdateSliderLabels()
    {
        _lblDurValue.Text = $"{DurationMinutes} min";
        _lblTailValue.Text = TailMaxMinutes == 0 ? "Off" : $"{TailMaxMinutes} min";
    }
    private void NavTab_Click(object? sender, EventArgs e)
    {
        SyncRightRailPanel();
    }
    private void SyncRightRailPanel()
    {
        bool showGame = navManual.Selected;
        bool showVideo = navQuests.Selected;

        grpControls.Visible = showGame;
        grpVideoControls.Visible = showVideo;
        pnlControlsHost.Visible = showGame || showVideo;
        pnlRailGap.Visible = showGame || showVideo;
    }

    private void tglVideoAutoEnroll_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loadingSettings) return;
        _settings.AutoEnrollVideo = _tglVideoAutoEnroll.Checked;
        SaveSettings();
    }

    private void btnFooterSite_Click(object? sender, EventArgs e)
    {
        OpenExternalUrl("https://voidtechstudios.us/");
    }

    private void btnFooterCoffee_Click(object? sender, EventArgs e)
    {
        OpenExternalUrl("https://buymeacoffee.com/rustforgedev");
    }

    private void OpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log($"Could not open link: {ex.Message}", FDPalette.AccentOrange);
        }
    }

    private void tglAutoRun_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loadingSettings) return;
        _settings.AutoRunEnabled = _tglAutoRun.Checked;
        SaveSettings();
        SyncAutoTimer();

        if (_settings.AutoRunEnabled)
        {
            _autoSkippedQuestIds.Clear();
            Log($"Auto-Quest enabled (checking every {_settings.AutoRunIntervalMinutes} min).", FDPalette.HudGreen);
            if (_pillCdp.Text == "Connected" && _activeCts == null && !_lblWarning.Visible)
                _ = TryRunAutoQueueAsync(manualTrigger: true);
            else if (_pillCdp.Text != "Connected")
                Log("Auto-Quest is waiting for CDP connection. Click Relaunch Discord -> Connect CDP.", FDPalette.TextMuted);
        }
        else
        {
            Log("Auto-Quest disabled.", FDPalette.TextSecondary);
        }
    }


    private void chkAutoQuestType_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loadingSettings) return;
        _settings.AutoRunVideo = _chkAutoVideo.Checked;
        _settings.AutoRunGame = _chkAutoGame.Checked;
        _autoSkippedQuestIds.Clear();
        SaveSettings();
    }

    private void sldAutoInterval_ValueChanged(object? sender, EventArgs e)
    {
        UpdateAutoSliderLabels();
    }

    private void sldAutoDelay_ValueChanged(object? sender, EventArgs e)
    {
        UpdateAutoSliderLabels();
    }

    private void sldAutoSettings_MouseUp(object? sender, MouseEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.AutoRunIntervalMinutes = AutoIntervalMinutes;
        _settings.AutoRunDelayBetweenSec = AutoDelayBetweenSec;
        SaveSettings();
        SyncAutoTimer();
    }

    private void UpdateAutoSliderLabels()
    {
        _lblAutoIntervalValue.Text = $"{AutoIntervalMinutes} min";
        _lblAutoDelayValue.Text = $"{AutoDelayBetweenSec} s";
    }

    private void SyncAutoTimer()
    {
        _autoTimer.Interval = Math.Max(1, _settings.AutoRunIntervalMinutes) * 60_000;
        if (_settings.AutoRunEnabled && !_lblWarning.Visible)
            _autoTimer.Start();
        else
            _autoTimer.Stop();
    }

    private async void AutoTimer_Tick(object? sender, EventArgs e)
    {
        await TryRunAutoQueueAsync(manualTrigger: false);
    }
    private async void btnConnectCdp_Click(object? sender, EventArgs e)
    {
        await RefreshCdpQuestsAsync();
        if (_settings.AutoRunEnabled && _pillCdp.Text == "Connected" && _activeCts == null && !_lblWarning.Visible)
            _ = TryRunAutoQueueAsync(manualTrigger: false);
    }

    private void btnLaunchCdp_Click(object? sender, EventArgs e)
    {
        if (MessageBox.Show("Restart Discord with local CDP debugging enabled (127.0.0.1:9222)?",
            "Relaunch Discord", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
        {
            DiscordCdpBridge.TryRelaunchDiscordWithCdp(out string msg, 9222);
            Log(msg, FDPalette.AccentOrange);
        }
    }

    private void btnStop_Click(object? sender, EventArgs e)
    {
        StopActiveTask();
    }
    private void txtSearch_TextChanged(object? sender, EventArgs e)
    {
        FilterGamesList();
    }
    private async void btnRefreshReg_Click(object? sender, EventArgs e)
    {
        await LoadRegistryAsync(force: true);
    }
    private void lvGames_SelectedIndexChanged(object? sender, EventArgs e)
    {
        UpdateResolvedPreview();
    }
    private async void btnRunManual_Click(object? sender, EventArgs e)
    {
        await StartManualGameAsync();
    }
    private async void btnRefreshQuests_Click(object? sender, EventArgs e)
    {
        _autoSkippedQuestIds.Clear();
        await RefreshCdpQuestsAsync();
    }
    private async void btnRunQuest_Click(object? sender, EventArgs e)
    {
        await StartSelectedCdpQuestAsync();
    }

    private void ListView_DrawColumnHeader(object? sender, DrawListViewColumnHeaderEventArgs e)
    {
        using var bg = new SolidBrush(FDPalette.SurfaceCard);
        using var border = new Pen(FDPalette.BorderSubtle, 1f);
        e.Graphics.FillRectangle(bg, e.Bounds);
        e.Graphics.DrawLine(border, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        e.Graphics.DrawLine(border, e.Bounds.Right - 1, e.Bounds.Top + 4, e.Bounds.Right - 1, e.Bounds.Bottom - 4);

        using var hdrFont = new Font("Consolas", 8.25F, FontStyle.Bold);
        var textRect = new Rectangle(e.Bounds.X + 8, e.Bounds.Y, Math.Max(1, e.Bounds.Width - 12), e.Bounds.Height);
        TextRenderer.DrawText(e.Graphics, (e.Header?.Text ?? "").ToUpperInvariant(), hdrFont, textRect, FDPalette.TextSecondary,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
    }

    private void ListView_DrawSubItem(object? sender, DrawListViewSubItemEventArgs e)
    {
        if (e.Item is null) return;

        bool selected = e.Item.Selected;
        Color rowBg = selected
            ? FDPalette.SurfaceHover
            : (e.ItemIndex % 2 == 0 ? FDPalette.SurfaceInput : FDPalette.SurfaceDark);

        using var bg = new SolidBrush(rowBg);
        e.Graphics.FillRectangle(bg, e.Bounds);

        if (selected && e.ColumnIndex == 0)
        {
            using var accentBar = new SolidBrush(FDPalette.AccentBlurple);
            e.Graphics.FillRectangle(accentBar, new Rectangle(e.Bounds.X, e.Bounds.Y, 2, e.Bounds.Height));
        }

        Color textCol = selected
            ? FDPalette.TextPrimary
            : (e.ColumnIndex == 0 ? FDPalette.TextPrimary : FDPalette.TextSecondary);

        var textRect = new Rectangle(e.Bounds.X + 8, e.Bounds.Y, Math.Max(1, e.Bounds.Width - 12), e.Bounds.Height);
        TextRenderer.DrawText(e.Graphics, e.SubItem?.Text ?? "", e.Item.Font, textRect, textCol,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
    }

    private async Task InitializeAsync()
    {
        if (!_runner.StubExists)
        {
            _pillStub.Text = "Missing";
            Log($"WARNING: StubHost.exe missing at {_runner.ExpectedStubPath}", FDPalette.AccentOrange);
            Log("Make sure the STUB folder exists and contains StubHost.exe.", FDPalette.AccentOrange);
        }
        else
        {
            _pillStub.Text = "Ready";
            Log("StubHost.exe is verified and ready.", FDPalette.HudGreen);
        }

        _ = _scripts.GetActiveScript(out string? scriptWarn);
        UpdateScriptStatusUi();
        if (!string.IsNullOrEmpty(scriptWarn))
            Log(scriptWarn, FDPalette.AccentCrimson);
        else if (_scripts.IsUsingValidCustomScript)
            Log($"Loaded custom patch script from Scripts\\cdp_patch.js (v{_scripts.ActiveVersion}, SHA-256: {_scripts.ActiveShortHash}...).", FDPalette.AccentOrange);

        await LoadRegistryAsync(force: false);

        if (_settings.AutoConnectCdp)
        {
            if (await _cdp.FindDiscordWebSocketUrl() != null)
                await RefreshCdpQuestsAsync();
        }
        else
        {
            Log("Auto-CDP is OFF (safe mode). Click Connect CDP anytime to sync quests, orbs, and complete video quests.", FDPalette.TextMuted);
        }

        SyncAutoTimer();
        if (_settings.AutoRunEnabled && !_lblWarning.Visible)
        {
            if (_pillCdp.Text == "Connected")
                _ = TryRunAutoQueueAsync(manualTrigger: false);
            else
                Log("Auto-Quest is enabled and waiting for CDP connection.", FDPalette.TextMuted);
        }
    }

    private async Task LoadRegistryAsync(bool force)
    {
        try
        {
            Log(force ? "Refreshing Discord detectable games list..." : "Loading Discord detectable games list...", FDPalette.TextSecondary);
            _allGames = await _registry.GetGames(force);
            Log($"Loaded {_allGames.Count:N0} detectable games.", FDPalette.HudGreen);
            FilterGamesList();
        }
        catch (Exception ex)
        {
            Log($"Failed to load detectable games: {ex.Message}", FDPalette.AccentOrange);
        }
    }

    private void FilterGamesList()
    {
        string q = _txtSearch.Text.Trim();
        var matches = string.IsNullOrEmpty(q)
            ? _allGames.Take(150)
            : _allGames.Where(g => g.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || g.Id.Contains(q)).Take(150);

        _lvGames.BeginUpdate();
        _lvGames.Items.Clear();
        foreach (var g in matches)
        {
            var resolved = ExePicker.Pick(g.Executables, g.Name);
            var item = new ListViewItem(g.Name) { Tag = g };
            item.SubItems.Add(g.Id);
            item.SubItems.Add(resolved.RelativePath);
            _lvGames.Items.Add(item);
        }
        _lvGames.EndUpdate();
    }

    private void UpdateResolvedPreview()
    {
        _cmbExecutables.Items.Clear();
        if (_lvGames.SelectedItems.Count == 0 || _lvGames.SelectedItems[0].Tag is not DetectableGame g)
            return;

        foreach (var exe in ExePicker.GetAllWin32(g.Executables, g.Name))
            _cmbExecutables.Items.Add(exe);

        if (_cmbExecutables.Items.Count > 0)
            _cmbExecutables.SelectedIndex = 0;
    }

    private async Task RefreshCdpQuestsAsync()
    {
        try
        {
            var snap = await _cdp.FetchQuestSnapshot(new Progress<string>(m => Log(m, FDPalette.AccentOrange)));
            UpdateScriptStatusUi();
            _pillCdp.Text = "Connected";
            _pillOrbs.Text = snap.OrbBalance.HasValue ? $"{snap.OrbBalance.Value:N0}" : "N/A";

            bool flagged = IsFutureTimestamp(snap.SuspendedUntil) || IsFutureTimestamp(snap.EnrollmentBlockedUntil);
            if (flagged)
            {
                string until = snap.SuspendedUntil ?? snap.EnrollmentBlockedUntil ?? "unknown";
                _lblWarning.Text = $"STOPPED: Discord flagged quest access/enrollment until {until}. Temporarily disabled for account safety.";
                _lblWarning.Visible = true;
                _btnRunQuest.Enabled = false;
                _btnRunManual.Enabled = false;
                Log(_lblWarning.Text, FDPalette.AccentOrange);
            }
            else
            {
                _lblWarning.Visible = false;
            }

            _cdpQuests = snap.Quests;
            _lvQuests.BeginUpdate();
            _lvQuests.Items.Clear();
            foreach (var q in _cdpQuests)
            {
                var item = new ListViewItem(q.Name) { Tag = q };
                item.SubItems.Add(q.TaskType);
                item.SubItems.Add($"{Math.Floor(q.Progress)}s / {Math.Floor(q.Target)}s");
                item.SubItems.Add(q.RewardLabel);
                item.SubItems.Add(q.Enrolled ? "Yes" : "No");
                item.SubItems.Add(q.AppId ?? "N/A");
                _lvQuests.Items.Add(item);
            }
            _lvQuests.EndUpdate();

            Log($"CDP synced: {_cdpQuests.Count} active eligible quest(s) found.", FDPalette.HudGreen);
        }
        catch (Exception ex)
        {
            _pillCdp.Text = "Disconnected";
            Log($"CDP sync failed: {ex.Message}", FDPalette.AccentOrange);
        }
    }

    private async Task StartManualGameAsync()
    {
        if (_activeCts != null) { Log("A task is already running.", FDPalette.AccentOrange); return; }
        if (_lvGames.SelectedItems.Count == 0 || _lvGames.SelectedItems[0].Tag is not DetectableGame game)
        {
            Log("Select a game from the list first.", FDPalette.AccentOrange);
            return;
        }

        var selectedExe = _cmbExecutables.SelectedItem as ResolvedExecutable;

        await RunTrackedAsync(async (log, prog, ct) =>
        {
            await _runner.RunQuestSession(
                game,
                TimeSpan.FromMinutes(DurationMinutes),
                TailMaxMinutes,
                log,
                prog,
                ct,
                selectedExe);
        }, $"Playing {game.Name}");
    }

    private async Task StartSelectedCdpQuestAsync()
    {
        if (_activeCts != null) { Log("A task is already running.", FDPalette.AccentOrange); return; }
        if (_lvQuests.SelectedItems.Count == 0 || _lvQuests.SelectedItems[0].Tag is not DiscordQuestInfo quest)
        {
            Log("Select a quest from the Live Quests list first.", FDPalette.AccentOrange);
            return;
        }

        string label = quest.TaskType == "VIDEO" ? $"Video: {quest.Name}" : $"Playing {quest.Name}";
        await RunTrackedAsync((log, prog, ct) => ExecuteQuestAsync(quest, log, prog, ct), label);
    }

    private async Task ExecuteQuestAsync(
        DiscordQuestInfo quest,
        IProgress<string> log,
        IProgress<SessionProgress> prog,
        CancellationToken ct)
    {
        if (quest.TaskType == "VIDEO")
        {
            await _cdp.RunVideoQuest(quest, log, prog, ct, _tglVideoAutoEnroll.Checked);
        }
        else if (quest.TaskType == "GAME")
        {
            if (string.IsNullOrEmpty(quest.AppId))
                throw new InvalidOperationException($"Quest \"{quest.Name}\" has no application ID.");

            var game = _allGames.FirstOrDefault(g => g.Id == quest.AppId)
                ?? await _registry.FetchSingleApp(quest.AppId, ct)
                ?? new DetectableGame { Id = quest.AppId, Name = quest.Name };

            double remainingSec = Math.Max(30, quest.Target - quest.Progress);

            if (!quest.Enrolled)
            {
                if (!_tglVideoAutoEnroll.Checked)
                    throw new InvalidOperationException($"Quest \"{quest.Name}\" is not enrolled and Auto-Enroll is OFF.");

                log.Report($"Enrolling in \"{quest.Name}\"...");
                await _cdp.EnrollQuestAsync(quest, log, ct);
                await Task.Delay(Random.Shared.Next(1000, 1800), ct);
            }

            await _runner.RunQuestSession(
                game,
                TimeSpan.FromSeconds(remainingSec),
                TailMaxMinutes,
                log,
                prog,
                ct);
        }
        else
        {
            log.Report($"Task type \"{quest.TaskType}\" ({quest.TaskKey}) is intentionally skipped for account safety.");
        }
    }

    private async Task TryRunAutoQueueAsync(bool manualTrigger)
    {
        if (_activeCts != null || _isAutoQueueRunning || _lblWarning.Visible)
            return;

        if (!_settings.AutoRunVideo && !_settings.AutoRunGame)
            return;

        if (await _cdp.FindDiscordWebSocketUrl() == null)
        {
            if (manualTrigger)
                Log("Auto-Quest skipped: Discord CDP is not connected.", FDPalette.TextMuted);
            return;
        }

        await RefreshCdpQuestsAsync();

        if (_lblWarning.Visible)
        {
            _loadingSettings = true;
            _tglAutoRun.Checked = false;
            _loadingSettings = false;
            _settings.AutoRunEnabled = false;
            SaveSettings();
            SyncAutoTimer();
            Log("Auto-Quest disabled due to account flag warning.", FDPalette.AccentCrimson);
            return;
        }

        var queue = _cdpQuests
            .Where(q => q.Target > 0 && q.Progress < q.Target)
            .Where(q => !_autoSkippedQuestIds.Contains(q.Id))
            .Where(q => (q.TaskType == "VIDEO" && _settings.AutoRunVideo) ||
                        (q.TaskType == "GAME" && _settings.AutoRunGame))
            .OrderBy(q => q.TaskType == "VIDEO" ? 0 : 1)
            .ToList();

        if (queue.Count == 0)
        {
            if (manualTrigger)
                Log("Auto-Quest: no eligible quests found to queue.", FDPalette.TextMuted);
            return;
        }

        _isAutoQueueRunning = true;
        Log($"Auto-Quest: queued {queue.Count} eligible quest(s).", FDPalette.HudGreen);

        try
        {
            await RunTrackedAsync(async (log, prog, ct) =>
            {
                for (int i = 0; i < queue.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var quest = queue[i];
                    _currentTaskLabel = $"[Auto {i + 1}/{queue.Count}] {quest.Name}";

                    try
                    {
                        await ExecuteQuestAsync(quest, log, prog, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _autoSkippedQuestIds.Add(quest.Id);
                        log.Report($"Auto-Quest skipped \"{quest.Name}\": {ex.Message}");
                    }

                    if (i < queue.Count - 1 && _settings.AutoRunDelayBetweenSec > 0)
                    {
                        int delaySec = _settings.AutoRunDelayBetweenSec;
                        _currentTaskLabel = $"[Auto {i + 1}/{queue.Count}] Next quest";
                        for (int s = 0; s < delaySec; s++)
                        {
                            ct.ThrowIfCancellationRequested();
                            prog.Report(new SessionProgress(s, delaySec, 0, "Cooldown"));
                            await Task.Delay(1000, ct);
                        }
                    }
                }
            }, $"[Auto 1/{queue.Count}] {queue[0].Name}");
        }
        finally
        {
            _isAutoQueueRunning = false;
        }

        if (_pillCdp.Text == "Connected")
            await RefreshCdpQuestsAsync();
    }

    private async Task RunTrackedAsync(
        Func<IProgress<string>, IProgress<SessionProgress>, CancellationToken, Task> work,
        string label)
    {
        _activeCts = new CancellationTokenSource();
        _currentTaskLabel = label;
        SetRunningState(true, label);

        var logProg = new Progress<string>(msg => Log(msg, FDPalette.TextPrimary));
        var sessionProg = new Progress<SessionProgress>(p =>
        {
            double total = Math.Max(1, p.TargetSeconds + p.TailSeconds);
            int pct = (int)Math.Clamp((p.ElapsedSeconds / total) * 100.0, 0, 100);
            _progressBar.Value = pct;
            _lblActiveStatus.Text = $"{_currentTaskLabel} - {p.Phase}";
            lblTimeRemaining.Text = $"Time Remaining: {TimeSpan.FromSeconds(p.ElapsedSeconds):mm\\:ss} / {TimeSpan.FromSeconds(p.TargetSeconds):mm\\:ss}" + (p.TailSeconds > 0 ? $" (+{p.TailSeconds:F0}s tail)" : "");
        });

        try
        {
            await work(logProg, sessionProg, _activeCts.Token);
            Log($"Finished: {_currentTaskLabel}. Claim your reward manually in Discord.", FDPalette.HudGreen);
        }
        catch (OperationCanceledException)
        {
            Log("Task stopped by user.", FDPalette.AccentOrange);
        }
        catch (Exception ex)
        {
            Log($"Error: {ex.Message}", FDPalette.AccentOrange);
        }
        finally
        {
            _activeCts?.Dispose();
            _activeCts = null;
            SetRunningState(false, "Idle | Ready");
        }
    }

    private void SetRunningState(bool running, string status)
    {
        _btnStop.Enabled = running;
        _btnRunManual.Enabled = !running && !_lblWarning.Visible;
        _btnRunQuest.Enabled = !running && !_lblWarning.Visible;
        _lblActiveStatus.Text = status;
        if (!running) _progressBar.Value = 0;
    }

    private void StopActiveTask(bool pauseAutoRun = true)
    {
        if (pauseAutoRun && _isAutoQueueRunning && _settings.AutoRunEnabled)
        {
            _loadingSettings = true;
            _tglAutoRun.Checked = false;
            _loadingSettings = false;
            _settings.AutoRunEnabled = false;
            SaveSettings();
            SyncAutoTimer();
            Log("Auto-Quest paused because queue was stopped.", FDPalette.AccentOrange);
        }

        _activeCts?.Cancel();
        _runner.StopAndCleanup(new Progress<string>(m => Log(m, FDPalette.AccentOrange)));
    }

    private static bool IsFutureTimestamp(string? raw) =>
        DateTimeOffset.TryParse(raw, out var dto) && dto > DateTimeOffset.UtcNow;

    private void Log(string message, Color color)
    {
        if (InvokeRequired) { BeginInvoke(() => Log(message, color)); return; }
        _rtbLog.AppendLog($"[{DateTime.Now:HH:mm:ss}] ", message, color);
    }

    private sealed class AppSettings
    {
        public bool AutoConnectCdp { get; set; } = false;
        public bool AutoEnrollVideo { get; set; } = true;
        public bool AutoRunEnabled { get; set; } = false;
        public bool AutoRunVideo { get; set; } = true;
        public bool AutoRunGame { get; set; } = true;
        public int AutoRunIntervalMinutes { get; set; } = 15;
        public int AutoRunDelayBetweenSec { get; set; } = 15;
    }

    private string SettingsPath => Path.Combine(_appDataDir, "settings.json");
    private AppSettings _settings = new();
    private bool _loadingSettings;

    private void LoadSettings()
    {
        _loadingSettings = true;
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                _settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch
        {
            _settings = new AppSettings();
        }

        _tglAutoCdp.Checked = _settings.AutoConnectCdp;
        _tglVideoAutoEnroll.Checked = _settings.AutoEnrollVideo;
        _tglAutoRun.Checked = _settings.AutoRunEnabled;
        _chkAutoVideo.Checked = _settings.AutoRunVideo;
        _chkAutoGame.Checked = _settings.AutoRunGame;
        _sldAutoInterval.Value = Math.Clamp(_settings.AutoRunIntervalMinutes, 1, 120);
        _sldAutoDelay.Value = Math.Clamp(_settings.AutoRunDelayBetweenSec, 5, 120);
        UpdateAutoSliderLabels();
        _loadingSettings = false;
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(_appDataDir);
            string json = JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch (Exception ex)
        {
            Log($"Could not save settings: {ex.Message}", FDPalette.AccentOrange);
        }
    }

    private async void tglAutoCdp_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loadingSettings) return;

        _settings.AutoConnectCdp = _tglAutoCdp.Checked;
        SaveSettings();

        Log($"Auto-connect CDP on startup: {(_settings.AutoConnectCdp ? "Enabled" : "Disabled")}.", FDPalette.TextSecondary);

        if (_settings.AutoConnectCdp && _pillCdp.Text != "Connected")
        {
            if (await _cdp.FindDiscordWebSocketUrl() != null)
                await RefreshCdpQuestsAsync();
        }
    }

    private void UpdateScriptStatusUi()
    {
        _lblScriptStatus.Text = _scripts.StatusSummary;
        _lblScriptStatus.ForeColor = _scripts.IsUsingValidCustomScript
            ? FDPalette.AccentOrange
            : FDPalette.TextSecondary;
        btnResetScript.Enabled = _scripts.HasCustomFile;
    }

    private async void btnImportScript_Click(object? sender, EventArgs e)
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Import CDP Patch Script",
            Filter = "JavaScript Files (*.js)|*.js|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dlg.ShowDialog(this) != DialogResult.OK)
            return;

        string content;
        try
        {
            content = File.ReadAllText(dlg.FileName);
        }
        catch (Exception ex)
        {
            Log($"Could not read patch script file: {ex.Message}", FDPalette.AccentCrimson);
            return;
        }

        var staticCheck = CdpScriptValidator.ValidateStatic(content);
        if (!staticCheck.IsValid)
        {
            string report = string.Join(Environment.NewLine + "• ", staticCheck.Errors);
            Log($"Import rejected ({staticCheck.Errors.Count} issue(s)):\n• {report}", FDPalette.AccentCrimson);
            MessageBox.Show($"Patch script failed validation and was NOT imported:\n\n• {report}",
                "Validation Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        bool v8Checked = false;
        if (await _cdp.FindDiscordWebSocketUrl() != null)
        {
            var (ok, v8Error) = await _cdp.CompileCheck(content);
            if (!ok)
            {
                Log($"V8 compilation check failed: {v8Error}", FDPalette.AccentCrimson);
                MessageBox.Show($"Discord's V8 engine rejected the patch script syntax:\n\n{v8Error}",
                    "JavaScript Syntax Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            v8Checked = true;
        }

        string confirmMsg =
            $"File: {Path.GetFileName(dlg.FileName)}\n" +
            $"Patch Script Version: v{staticCheck.Version}\n" +
            $"Security Scan: PASSED\n" +
            $"Syntax Check: {(v8Checked ? "PASSED (security check success)" : "Skipped (CDP not connected)")}\n\n" +
            $"SHA-256:\n{staticCheck.Sha256}\n\n" +
            $"This patch script will be saved to:\n{_scripts.CustomScriptPath}\n\n" +
            "Only import scripts from trusted sources! Activate this script?";

        if (MessageBox.Show(confirmMsg, "Confirm Patch Script Import", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            return;

        try
        {
            _scripts.ImportValidatedContent(content);
            UpdateScriptStatusUi();
            Log($"Activated custom CDP patch script v{staticCheck.Version} (SHA-256: {staticCheck.Sha256[..12]}...).", FDPalette.HudGreen);

            if (_pillCdp.Text == "Connected")
                await RefreshCdpQuestsAsync();
        }
        catch (Exception ex)
        {
            Log($"Failed to save custom patch script: {ex.Message}", FDPalette.AccentCrimson);
            MessageBox.Show(ex.Message, "Save Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void btnExportScript_Click(object? sender, EventArgs e)
    {
        using var dlg = new SaveFileDialog
        {
            Title = "Export CDP Patch Script",
            Filter = "JavaScript Files (*.js)|*.js",
            InitialDirectory = Directory.Exists(_scripts.ScriptsDirectory) ? _scripts.ScriptsDirectory : AppContext.BaseDirectory,
            FileName = "cdp_patch.js"
        };

        if (dlg.ShowDialog(this) != DialogResult.OK)
            return;

        try
        {
            _scripts.ExportTemplateTo(dlg.FileName, builtInOnly: false);
            Log($"Exported CDP patch script to {dlg.FileName}.", FDPalette.HudGreen);
        }
        catch (Exception ex)
        {
            Log($"Failed to export patch script: {ex.Message}", FDPalette.AccentCrimson);
        }
    }

    private void btnScriptsFolder_Click(object? sender, EventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_scripts.ScriptsDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", _scripts.ScriptsDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log($"Could not open Scripts folder: {ex.Message}", FDPalette.AccentOrange);
        }
    }

    private async void btnResetScript_Click(object? sender, EventArgs e)
    {
        _scripts.ResetToDefault();
        UpdateScriptStatusUi();
        Log("Removed custom Scripts\\cdp_patch.js and reverted to built-in patch script.", FDPalette.TextSecondary);

        if (_pillCdp.Text == "Connected")
            await RefreshCdpQuestsAsync();
    }
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _autoTimer.Stop();
        _autoTimer.Dispose();
        StopActiveTask(pauseAutoRun: false);
        _runner.Dispose();
        base.OnFormClosing(e);
    }
}