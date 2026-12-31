// ControlCenter: timed computer actions with tray icon.
// Build: csc /target:winexe /platform:x64 /optimize+ /out:ControlCenter.exe ControlCenter.cs
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program {
    internal const string ShowEventName = @"Local\ControlCenter.Show";

    [STAThread]
    static void Main(string[] args) {
        bool first;
        using (var mutex = new Mutex(true, @"Local\ControlCenter", out first)) {
            if (!first) {
                // A second launch must reopen the running instance instead of exiting silently.
                SignalRunningInstance();
                return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool autostart = false, simulate = false;
            foreach (var a in args) {
                if (a == "--autostart") autostart = true;
                if (a == "--simulate-power") simulate = true;
            }
            Application.Run(new TrayContext(autostart, simulate));
        }
    }

    static void SignalRunningInstance() {
        for (int i = 0; i < 40; i++) {
            try {
                using (var ev = EventWaitHandle.OpenExisting(ShowEventName)) {
                    ev.Set();
                    return;
                }
            } catch (WaitHandleCannotBeOpenedException) {
                Thread.Sleep(50);
            } catch {
                return;
            }
        }
    }
}

// Owns the message loop. The main window is not the application form, so hiding it
// after --autostart does not stop tray events.
sealed class TrayContext : ApplicationContext {
    readonly MainForm form;
    readonly EventWaitHandle showSignal;
    readonly Thread waiter;
    volatile bool stop;

    public TrayContext(bool autostart, bool simulate) {
        showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
        form = new MainForm(simulate, ExitThread);
        waiter = new Thread(WaitForShow);
        waiter.IsBackground = true;
        waiter.Start();
        if (!autostart) form.ShowUi();
    }

    void WaitForShow() {
        while (!stop) {
            showSignal.WaitOne();
            if (stop || form.IsDisposed) return;
            try { form.BeginInvoke(new Action(form.ShowUi)); } catch (Exception ex) {
                try { File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ControlCenter.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + "Show signal failed: " + ex.Message + Environment.NewLine); } catch { }
            }
        }
    }

    protected override void ExitThreadCore() {
        stop = true;
        showSignal.Set();
        form.DisposeTray();
        base.ExitThreadCore();
    }
}

sealed class ActionItem {
    public string Id;
    public string Label;
    public string Path;
    public bool Dangerous;
    public override string ToString() { return Label; }
}

sealed class MainForm : Form {
    const string RunName = "ControlCenter";
    static readonly Color Accent = Color.SeaGreen;
    static readonly Color Header = Color.FromArgb(22, 78, 72);
    static readonly Color Page = Color.FromArgb(244, 247, 246);
    static readonly string[] Protected = {
        "system", "idle", "registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "svchost",
        "fontdrvhost", "dwm", "explorer", "sihost", "taskhostw", "runtimebroker", "searchhost", "startmenuexperiencehost",
        "shellexperiencehost", "securityhealthservice", "securityhealthsystray", "msmpeng", "audiodg", "conhost",
        "dllhost", "ctfmon", "spoolsv", "lsm", "memory compression", "controlcenter", "audiomirror",
        "applicationframehost", "systemsettings", "textinputhost", "searchui", "lockapp", "logonui", "dwm"
    };

    [DllImport("user32.dll")] static extern bool LockWorkStation();
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, int m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("powrprof.dll")] static extern bool SetSuspendState(bool hibernate, bool force, bool disableWake);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr p, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool LookupPrivilegeValue(string sys, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool AdjustTokenPrivileges(IntPtr token, bool disable, ref TOKEN_PRIVILEGES neu, int len, IntPtr prev, IntPtr ret);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("user32.dll", SetLastError = true)] static extern bool ExitWindowsEx(uint flags, uint reason);
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] struct TOKEN_PRIVILEGES { public int Count; public long Luid; public int Attr; }

    readonly bool simulate;
    readonly string dir = AppDomain.CurrentDomain.BaseDirectory;
    readonly NotifyIcon tray;
    readonly Icon iconIdle, iconActive;
    readonly System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer();
    readonly List<ActionItem> actions = new List<ActionItem>();
    readonly List<string> history = new List<string>();

    NumericUpDown hours, minutes, seconds;
    CheckedListBox list;
    Label countdown, status, planned, emptyHint;
    ListBox historyBox;
    Button startBtn, cancelBtn;
    CheckBox autoStart;

    bool scheduleActive, executing, warned5, warned1, grace;
    DateTime deadlineUtc, graceUntilUtc;
    List<ActionItem> pending = new List<ActionItem>();
    volatile bool cancelRequested;
    Thread worker;
    string selectedAppPath, selectedAppName;
    bool allowExit;
    readonly Action exitApp;

    public MainForm(bool simulatePower, Action exit) {
        exitApp = exit;
        simulate = simulatePower;
        Text = "ControlCenter";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        ClientSize = new Size(580, 790);
        BackColor = Page;
        Font = new Font("Segoe UI", 9.5f);
        iconIdle = MakeIcon("C", Accent);
        iconActive = MakeIcon("C", Color.DarkOrange);
        Icon = iconIdle;

        BuildUi();
        LoadHistory();
        DiscardStaleSchedule();
        RefreshAutoStartBox();

        tray = new NotifyIcon();
        tray.Icon = iconIdle;
        tray.Text = "ControlCenter";
        tray.Visible = true;
        tray.MouseDoubleClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowUi(); };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Abrir ControlCenter", null, (s, e) => ShowUi());
        menu.Items.Add("Iniciar temporizador rápido de 30 minutos", null, (s, e) => QuickStart(30 * 60));
        menu.Items.Add("Iniciar temporizador rápido de 1 hora", null, (s, e) => QuickStart(60 * 60));
        menu.Items.Add("Cancelar programação atual", null, (s, e) => CancelSchedule("Cancelada pelo menu da bandeja."));
        menu.Items.Add("Consultar programação ativa", null, (s, e) => QuerySchedule());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Sair do programa", null, (s, e) => ExitApp());
        tray.ContextMenuStrip = menu;
        // Keep the strip assigned for accessibility, and force the menu open on right-click
        // because a window that was never shown does not reliably activate NotifyIcon menus.
        tray.MouseUp += (s, e) => { if (e.Button == MouseButtons.Right) ShowTrayMenu(); };

        uiTimer.Interval = 250;
        uiTimer.Tick += (s, e) => Tick();
        uiTimer.Start();

        FormClosing += OnClosing;
        FormClosed += OnClosed;
        ShowInTaskbar = false;
        // BeginInvoke from the second-instance listener requires a handle even while hidden.
        if (!IsHandleCreated) CreateHandle();
        UpdateUi();
        WriteState();
    }

    void BuildUi() {
        var head = new Panel { Dock = DockStyle.Top, Height = 78, BackColor = Header };
        head.Controls.Add(new Label { Text = "ControlCenter", ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 18f), Location = new Point(20, 12), AutoSize = true });
        head.Controls.Add(new Label { Text = "Automações temporizadas do computador", ForeColor = Color.FromArgb(210, 232, 226), Location = new Point(22, 46), AutoSize = true });
        Controls.Add(head);

        countdown = new Label { Location = new Point(20, 92), Size = new Size(540, 46), Font = new Font("Segoe UI Semibold", 26f), ForeColor = Header, TextAlign = ContentAlignment.MiddleLeft };
        status = new Label { Location = new Point(22, 138), Size = new Size(536, 22), ForeColor = Color.FromArgb(70, 86, 82) };
        emptyHint = new Label { Location = new Point(22, 158), Size = new Size(536, 20), ForeColor = Accent, Text = "Nenhuma programação ativa." };
        Controls.Add(countdown); Controls.Add(status); Controls.Add(emptyHint);

        Controls.Add(new Label { Text = "Tempo", Location = new Point(22, 188), AutoSize = true, Font = new Font("Segoe UI Semibold", 10f) });
        hours = Num(22, 212, 23); minutes = Num(130, 212, 59); seconds = Num(250, 212, 59);
        Controls.Add(hours); Controls.Add(minutes); Controls.Add(seconds);
        Controls.Add(Unit("h", 96, 216)); Controls.Add(Unit("min", 204, 216)); Controls.Add(Unit("s", 324, 216));

        int x = 22;
        foreach (var p in new[] { Tuple.Create("15 min", 15 * 60), Tuple.Create("30 min", 30 * 60), Tuple.Create("1 hora", 3600), Tuple.Create("1h30", 5400), Tuple.Create("2 horas", 7200) }) {
            var b = FlatButton(p.Item1, x, 248, 96);
            int sec = p.Item2;
            b.Click += (s, e) => SetSeconds(sec);
            Controls.Add(b); x += 104;
        }

        Controls.Add(new Label { Text = "Ações", Location = new Point(22, 290), AutoSize = true, Font = new Font("Segoe UI Semibold", 10f) });
        list = new CheckedListBox { Location = new Point(22, 314), Size = new Size(536, 236), CheckOnClick = true, BorderStyle = BorderStyle.FixedSingle, IntegralHeight = false };
        string[] labels = {
            "Fechar aplicativo selecionado", "Fechar navegador Opera", "Fechar Opera GX", "Fechar Google Chrome",
            "Fechar Microsoft Edge", "Fechar todos os navegadores", "Bloquear tela", "Suspender computador",
            "Hibernar computador", "Reiniciar computador", "Desligar computador"
        };
        string[] ids = { "app", "opera", "operagx", "chrome", "edge", "browsers", "lock", "suspend", "hibernate", "restart", "shutdown" };
        bool[] danger = { false, false, false, false, false, false, false, true, true, true, true };
        for (int i = 0; i < labels.Length; i++) {
            actions.Add(new ActionItem { Id = ids[i], Label = labels[i], Dangerous = danger[i] });
            list.Items.Add(labels[i], false);
        }
        list.ItemCheck += (s, e) => BeginInvoke(new Action(UpdatePlanned));
        Controls.Add(list);

        var pick = FlatButton("Escolher aplicativo em execução", 22, 560, 260);
        pick.Click += (s, e) => PickApp();
        Controls.Add(pick);

        planned = new Label { Location = new Point(22, 598), Size = new Size(536, 40), ForeColor = Color.FromArgb(40, 56, 52) };
        Controls.Add(planned);

        startBtn = AccentButton("Iniciar", 22, 644, 160);
        cancelBtn = FlatButton("Cancelar", 194, 644, 160);
        startBtn.Click += (s, e) => StartFromUi();
        cancelBtn.Click += (s, e) => CancelSchedule("Cancelada pelo usuário.");
        Controls.Add(startBtn); Controls.Add(cancelBtn);

        autoStart = new CheckBox { Text = "Iniciar com o Windows", Location = new Point(380, 650), AutoSize = true };
        autoStart.CheckedChanged += AutoStartChanged;
        Controls.Add(autoStart);

        Controls.Add(new Label { Text = "Últimas execuções", Location = new Point(22, 688), AutoSize = true, Font = new Font("Segoe UI Semibold", 10f) });
        historyBox = new ListBox { Location = new Point(22, 710), Size = new Size(536, 64), BorderStyle = BorderStyle.FixedSingle };
        Controls.Add(historyBox);
        SetSeconds(30 * 60);
        UpdatePlanned();
    }

    NumericUpDown Num(int x, int y, int max) {
        return new NumericUpDown { Location = new Point(x, y), Size = new Size(68, 26), Maximum = max, Minimum = 0, TextAlign = HorizontalAlignment.Center };
    }
    Label Unit(string t, int x, int y) { return new Label { Text = t, Location = new Point(x, y), AutoSize = true, ForeColor = Color.FromArgb(70, 86, 82) }; }
    Button FlatButton(string t, int x, int y, int w) {
        var b = new Button { Text = t, Location = new Point(x, y), Size = new Size(w, 30), FlatStyle = FlatStyle.Flat, BackColor = Color.White, ForeColor = Header, Cursor = Cursors.Hand };
        b.FlatAppearance.BorderColor = Color.FromArgb(190, 206, 201);
        return b;
    }
    Button AccentButton(string t, int x, int y, int w) {
        var b = new Button { Text = t, Location = new Point(x, y), Size = new Size(w, 30), FlatStyle = FlatStyle.Flat, BackColor = Accent, ForeColor = Color.White, Cursor = Cursors.Hand };
        b.FlatAppearance.BorderSize = 0;
        return b;
    }
    void SetSeconds(int total) {
        hours.Value = total / 3600; minutes.Value = (total % 3600) / 60; seconds.Value = total % 60;
    }
    int ChosenSeconds() { return (int)hours.Value * 3600 + (int)minutes.Value * 60 + (int)seconds.Value; }

    void UpdatePlanned() {
        var sel = SelectedActions();
        planned.Text = sel.Count == 0 ? "Nenhuma ação selecionada." : "Será executado: " + JoinLabels(sel);
    }
    List<ActionItem> SelectedActions() {
        var r = new List<ActionItem>();
        for (int i = 0; i < list.Items.Count; i++) if (list.GetItemChecked(i)) {
            var a = actions[i];
            if (a.Id == "app") r.Add(new ActionItem { Id = "app", Label = selectedAppPath == null ? a.Label : "Fechar " + selectedAppName, Path = selectedAppPath, Dangerous = false });
            else r.Add(a);
        }
        return r;
    }
    static string JoinLabels(List<ActionItem> sel) {
        var sb = new StringBuilder();
        for (int i = 0; i < sel.Count; i++) { if (i > 0) sb.Append(" + "); sb.Append(sel[i].Label); }
        return sb.ToString();
    }

    void PickApp() {
        var apps = RunningApps();
        if (apps.Count == 0) { MessageBox.Show(this, "Nenhum aplicativo com janela foi encontrado.", "ControlCenter"); return; }
        using (var d = new Form()) {
            d.Text = "Escolher aplicativo"; d.StartPosition = FormStartPosition.CenterParent; d.ClientSize = new Size(460, 360);
            d.FormBorderStyle = FormBorderStyle.FixedDialog; d.MaximizeBox = false; d.MinimizeBox = false; d.Font = Font;
            var lb = new ListBox { Location = new Point(12, 12), Size = new Size(436, 290) };
            foreach (var a in apps) lb.Items.Add(a);
            var ok = new Button { Text = "Selecionar", DialogResult = DialogResult.OK, Location = new Point(252, 314), Size = new Size(96, 30) };
            var no = new Button { Text = "Cancelar", DialogResult = DialogResult.Cancel, Location = new Point(352, 314), Size = new Size(96, 30) };
            d.Controls.Add(lb); d.Controls.Add(ok); d.Controls.Add(no); d.AcceptButton = ok; d.CancelButton = no;
            if (d.ShowDialog(this) == DialogResult.OK && lb.SelectedItem is ActionItem) {
                var a = (ActionItem)lb.SelectedItem;
                selectedAppPath = a.Path; selectedAppName = a.Label;
                list.SetItemChecked(0, true);
                UpdatePlanned();
            }
        }
    }

    List<ActionItem> RunningApps() {
        var seen = new Dictionary<string, ActionItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses()) {
            try {
                if (p.MainWindowHandle == IntPtr.Zero || string.IsNullOrEmpty(p.MainWindowTitle)) continue;
                string path = null; try { path = p.MainModule.FileName; } catch { }
                if (path == null || IsProtected(p.ProcessName, path)) continue;
                if (seen.ContainsKey(path)) continue;
                seen[path] = new ActionItem { Label = p.MainWindowTitle + "  (" + p.ProcessName + ")", Path = path };
            } catch { } finally { p.Dispose(); }
        }
        var listApps = new List<ActionItem>(seen.Values);
        listApps.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.CurrentCultureIgnoreCase));
        return listApps;
    }

    void StartFromUi() {
        var sel = SelectedActions();
        if (ChosenSeconds() <= 0) { MessageBox.Show(this, "Informe um tempo maior que zero.", "ControlCenter"); return; }
        if (sel.Count == 0) { MessageBox.Show(this, "Selecione pelo menos uma ação.", "ControlCenter"); return; }
        foreach (var a in sel) if (a.Id == "app" && string.IsNullOrEmpty(a.Path)) { MessageBox.Show(this, "Escolha o aplicativo que deve ser fechado.", "ControlCenter"); return; }
        if (!ConfirmDanger(sel)) return;
        BeginSchedule(ChosenSeconds(), sel);
    }

    void QuickStart(int totalSeconds) {
        var sel = SelectedActions();
        if (sel.Count == 0) {
            ShowUi();
            tray.ShowBalloonTip(4000, "ControlCenter", "Escolha as ações e inicie a programação.", ToolTipIcon.Info);
            return;
        }
        if (scheduleActive || executing) {
            tray.ShowBalloonTip(4000, "ControlCenter", "Já existe uma programação ativa.", ToolTipIcon.Warning);
            return;
        }
        if (!ConfirmDanger(sel)) return;
        BeginSchedule(totalSeconds, sel);
    }

    bool ConfirmDanger(List<ActionItem> sel) {
        bool danger = false;
        foreach (var a in sel) if (a.Dangerous) danger = true;
        if (!danger) return true;
        var text = "A programação inclui uma ação de energia:\n\n" + JoinLabels(sel) + "\n\nConfirma o início? O computador poderá ser desligado, reiniciado ou hibernado quando o tempo terminar.";
        return MessageBox.Show(this.Visible ? this : null, text, "Confirmar programação", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    void BeginSchedule(int totalSeconds, List<ActionItem> sel) {
        if (scheduleActive || executing) return;
        pending = sel;
        pendingDuration = totalSeconds;
        cancelRequested = false;
        warned5 = warned1 = grace = false;
        deadlineUtc = DateTime.UtcNow.AddSeconds(totalSeconds);
        scheduleActive = true;
        SavePendingMarker();
        SaveLastActions(sel);
        Log("Programação iniciada: " + Format(totalSeconds) + " → " + JoinLabels(sel));
        AddHistory(DateTime.Now.ToString("HH:mm") + "  Iniciada (" + Format(totalSeconds) + "): " + JoinLabels(sel));
        tray.ShowBalloonTip(3000, "ControlCenter", "Programação iniciada. Tempo: " + Format(totalSeconds) + ".", ToolTipIcon.Info);
        UpdateUi();
    }

    void CancelSchedule(string reason) {
        if (!scheduleActive && !executing && !grace) return;
        cancelRequested = true;
        if (worker != null && worker.IsAlive) return; // worker finishes the cancellation record
        scheduleActive = false; grace = false; executing = false;
        ClearPendingMarker();
        Log(reason);
        AddHistory(DateTime.Now.ToString("HH:mm") + "  " + reason);
        tray.ShowBalloonTip(3000, "ControlCenter", "Programação cancelada. Nenhuma ação pendente será executada.", ToolTipIcon.Info);
        UpdateUi();
    }

    void QuerySchedule() {
        if (!scheduleActive && !executing && !grace) {
            tray.ShowBalloonTip(4000, "ControlCenter", "Nenhuma programação ativa.", ToolTipIcon.Info);
            return;
        }
        tray.ShowBalloonTip(5000, "ControlCenter", StatusText(), ToolTipIcon.Info);
    }

    void Tick() {
        if (scheduleActive && !executing && !grace) {
            var left = deadlineUtc - DateTime.UtcNow;
            if (left.TotalSeconds <= 0) { OnDeadline(); return; }
            if (!warned5 && pendingDuration > 300 && left.TotalSeconds <= 300 && left.TotalSeconds > 60) {
                warned5 = true; tray.ShowBalloonTip(4000, "ControlCenter", "A programação será executada em cerca de 5 minutos.", ToolTipIcon.Info);
            }
            if (!warned1 && pendingDuration > 60 && left.TotalSeconds <= 60) {
                warned1 = true; tray.ShowBalloonTip(4000, "ControlCenter", "A programação será executada em cerca de 1 minuto.", ToolTipIcon.Warning);
            }
        }
        if (grace) {
            if (cancelRequested) { FinishCancel("Cancelada durante a contagem final."); return; }
            if (DateTime.UtcNow >= graceUntilUtc) { grace = false; StartWorker(); }
        }
        UpdateUi();
        WriteState();
    }

    int pendingDuration;

    void OnDeadline() {
        if (cancelRequested) { FinishCancel("Cancelada antes da execução."); return; }
        scheduleActive = false;
        if (HasPowerAction(pending)) {
            grace = true;
            graceUntilUtc = DateTime.UtcNow.AddSeconds(15);
            tray.ShowBalloonTip(5000, "ControlCenter", "As ações de energia começam em 15 segundos. Cancele agora se não quiser continuar.", ToolTipIcon.Warning);
            ShowUi();
        } else StartWorker();
        UpdateUi();
    }

    static bool HasPowerAction(List<ActionItem> sel) {
        foreach (var a in sel) if (a.Id == "shutdown" || a.Id == "restart" || a.Id == "hibernate" || a.Id == "suspend") return true;
        return false;
    }

    void StartWorker() {
        if (executing) return;
        executing = true;
        var copy = new List<ActionItem>(pending);
        worker = new Thread(() => ExecuteAll(copy));
        worker.IsBackground = true;
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    void ExecuteAll(List<ActionItem> sel) {
        var results = new List<string>();
        bool stopped = false;
        try {
            foreach (var a in Ordered(sel)) {
                if (cancelRequested) { stopped = true; break; }
                results.Add(RunAction(a));
            }
        } catch (Exception e) { results.Add("Falha inesperada: " + e.Message); }
        BeginInvoke(new Action(() => {
            executing = false;
            ClearPendingMarker();
            if (stopped || cancelRequested) {
                AddHistory(DateTime.Now.ToString("HH:mm") + "  Interrompida. " + string.Join(" | ", results.ToArray()));
                tray.ShowBalloonTip(4000, "ControlCenter", "Programação interrompida. As ações restantes não foram executadas.", ToolTipIcon.Warning);
            } else {
                AddHistory(DateTime.Now.ToString("HH:mm") + "  Concluída: " + string.Join(" | ", results.ToArray()));
                tray.ShowBalloonTip(5000, "ControlCenter", "Programação concluída.", ToolTipIcon.Info);
            }
            Log(string.Join(" | ", results.ToArray()));
            UpdateUi();
            WriteState();
        }));
    }

    static List<ActionItem> Ordered(List<ActionItem> sel) {
        var close = new List<ActionItem>(); var rest = new List<ActionItem>(); var power = new List<ActionItem>();
        foreach (var a in sel) {
            if (a.Id == "shutdown" || a.Id == "restart" || a.Id == "hibernate" || a.Id == "suspend") power.Add(a);
            else if (a.Id == "lock") rest.Add(a);
            else close.Add(a);
        }
        close.AddRange(rest); close.AddRange(power);
        return close;
    }

    string RunAction(ActionItem a) {
        if (a.Id == "app") return CloseByPath(a.Path, a.Label);
        if (a.Id == "opera") return CloseBrowsers("opera");
        if (a.Id == "operagx") return CloseBrowsers("operagx");
        if (a.Id == "chrome") return CloseBrowsers("chrome");
        if (a.Id == "edge") return CloseBrowsers("edge");
        if (a.Id == "browsers") return CloseBrowsers("all");
        if (a.Id == "lock") return DoLock();
        if (a.Id == "suspend") return DoPower("suspend");
        if (a.Id == "hibernate") return DoPower("hibernate");
        if (a.Id == "restart") return DoPower("restart");
        if (a.Id == "shutdown") return DoPower("shutdown");
        return "Ação desconhecida.";
    }

    string DoLock() {
        if (simulate) return "Bloqueio de tela simulado.";
        return LockWorkStation() ? "Tela bloqueada." : "Não foi possível bloquear a tela.";
    }

    string DoPower(string kind) {
        if (simulate) return "Ação de energia simulada: " + kind + ".";
        if (cancelRequested) return "Ação de energia cancelada: " + kind + ".";
        try {
            if (kind == "suspend" || kind == "hibernate") {
                bool hibernate = kind == "hibernate";
                if (!SetSuspendState(hibernate, false, false))
                    return (hibernate ? "Hibernação" : "Suspensão") + " recusada pelo Windows (código " + Marshal.GetLastWin32Error() + ").";
                return hibernate ? "Hibernação solicitada." : "Suspensão solicitada.";
            }
            EnableShutdownPrivilege();
            uint flag = kind == "restart" ? 2u : 1u; // reboot : shutdown
            if (!ExitWindowsEx(flag | 0x00000004u, 0)) // EWX_FORCEIFHUNG keeps hung apps from blocking forever, after our own close attempts
                return "O Windows recusou " + (kind == "restart" ? "a reinicialização" : "o desligamento") + " (código " + Marshal.GetLastWin32Error() + ").";
            return kind == "restart" ? "Reinicialização solicitada." : "Desligamento solicitado.";
        } catch (Exception e) { return "Falha de energia: " + e.Message; }
    }

    static void EnableShutdownPrivilege() {
        IntPtr token;
        if (!OpenProcessToken(GetCurrentProcess(), 0x0020 | 0x0008, out token)) return;
        try {
            long luid;
            if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out luid)) return;
            var tp = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attr = 2 };
            AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        } finally { CloseHandle(token); }
    }

    string CloseBrowsers(string which) {
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses()) {
            try {
                string path = null; try { path = p.MainModule.FileName; } catch { continue; }
                string kind = ClassifyBrowser(path);
                if (kind == null) continue;
                if (which != "all" && kind != which) continue;
                paths[path] = kind;
            } catch { } finally { p.Dispose(); }
        }
        if (paths.Count == 0) return NameOfBrowser(which) + " não estava em execução.";
        var parts = new List<string>();
        foreach (var kv in paths) parts.Add(CloseByPath(kv.Key, NameOfBrowser(kv.Value)));
        return string.Join(" ", parts.ToArray());
    }

    static string NameOfBrowser(string kind) {
        if (kind == "opera") return "Opera";
        if (kind == "operagx") return "Opera GX";
        if (kind == "chrome") return "Google Chrome";
        if (kind == "edge") return "Microsoft Edge";
        if (kind == "firefox") return "Firefox";
        if (kind == "brave") return "Brave";
        if (kind == "vivaldi") return "Vivaldi";
        return "Navegadores";
    }

    public static string ClassifyBrowser(string path) {
        if (string.IsNullOrEmpty(path)) return null;
        string file = Path.GetFileName(path);
        string p = path.Replace('/', '\\');
        if (file.Equals("opera.exe", StringComparison.OrdinalIgnoreCase)) {
            if (p.IndexOf("\\Opera GX\\", StringComparison.OrdinalIgnoreCase) >= 0) return "operagx";
            if (p.IndexOf("\\Opera\\", StringComparison.OrdinalIgnoreCase) >= 0) return "opera";
            return null;
        }
        if (file.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase) && p.IndexOf("\\Google\\Chrome\\", StringComparison.OrdinalIgnoreCase) >= 0) return "chrome";
        if (file.Equals("msedge.exe", StringComparison.OrdinalIgnoreCase) && p.IndexOf("\\Microsoft\\Edge\\", StringComparison.OrdinalIgnoreCase) >= 0) return "edge";
        if (file.Equals("firefox.exe", StringComparison.OrdinalIgnoreCase)) return "firefox";
        if (file.Equals("brave.exe", StringComparison.OrdinalIgnoreCase)) return "brave";
        if (file.Equals("vivaldi.exe", StringComparison.OrdinalIgnoreCase)) return "vivaldi";
        return null;
    }

    string CloseByPath(string path, string label) {
        if (string.IsNullOrEmpty(path)) return label + ": aplicativo não selecionado.";
        var procs = ProcessesByPath(path);
        if (procs.Count == 0) return label + " já estava fechado.";
        foreach (var p in procs) {
            if (IsProtected(p.ProcessName, path)) return label + " é um processo protegido e não foi encerrado.";
        }
        CloseWindows(procs);
        if (WaitExit(path, 8000)) return label + " fechado normalmente.";
        if (cancelRequested) return label + " ainda estava aberto e o encerramento forçado foi cancelado.";
        foreach (var p in ProcessesByPath(path)) {
            try { if (!p.HasExited) p.Kill(); } catch { }
            finally { p.Dispose(); }
        }
        if (WaitExit(path, 4000)) return label + " encerrado à força depois de não responder ao fechamento normal.";
        return label + " não pôde ser encerrado.";
    }

    static List<Process> ProcessesByPath(string path) {
        var r = new List<Process>();
        foreach (var p in Process.GetProcesses()) {
            try {
                string cur = null; try { cur = p.MainModule.FileName; } catch { p.Dispose(); continue; }
                if (string.Equals(cur, path, StringComparison.OrdinalIgnoreCase)) r.Add(p); else p.Dispose();
            } catch { try { p.Dispose(); } catch { } }
        }
        return r;
    }

    static void CloseWindows(List<Process> procs) {
        var ids = new HashSet<uint>();
        foreach (var p in procs) { try { ids.Add((uint)p.Id); } catch { } try { p.CloseMainWindow(); } catch { } }
        EnumWindows((h, l) => {
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (ids.Contains(pid) && IsWindowVisible(h) && GetWindow(h, 4) == IntPtr.Zero) PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);
    }

    bool WaitExit(string path, int ms) {
        int waited = 0;
        while (waited < ms) {
            if (ProcessesByPath(path).Count == 0) return true;
            if (cancelRequested) return false;
            Thread.Sleep(200); waited += 200;
        }
        return ProcessesByPath(path).Count == 0;
    }

    static bool IsProtected(string name, string path) {
        if (name == null) return true;
        string n = name.ToLowerInvariant();
        foreach (var s in Protected) if (n == s) return true;
        if (path != null) {
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (path.StartsWith(win, StringComparison.OrdinalIgnoreCase)) {
                string file = Path.GetFileName(path).ToLowerInvariant();
                if (file != "notepad.exe" && file != "mspaint.exe" && file != "calc.exe" && file != "write.exe") return true;
            }
        }
        return false;
    }

    void FinishCancel(string reason) {
        grace = false; scheduleActive = false; executing = false; cancelRequested = true;
        ClearPendingMarker();
        AddHistory(DateTime.Now.ToString("HH:mm") + "  " + reason);
        tray.ShowBalloonTip(3000, "ControlCenter", "Programação cancelada.", ToolTipIcon.Info);
        UpdateUi();
    }

    void UpdateUi() {
        bool busy = scheduleActive || executing || grace;
        startBtn.Enabled = !busy;
        cancelBtn.Enabled = busy;
        hours.Enabled = minutes.Enabled = seconds.Enabled = list.Enabled = !busy;
        if (grace) {
            int left = Math.Max(0, (int)Math.Ceiling((graceUntilUtc - DateTime.UtcNow).TotalSeconds));
            countdown.Text = "00:00:" + left.ToString("00");
            status.Text = "Contagem final antes das ações de energia. Ainda é possível cancelar.";
            emptyHint.Text = "";
            Text = "ControlCenter — final " + left + "s";
        } else if (scheduleActive) {
            int left = Math.Max(0, (int)Math.Ceiling((deadlineUtc - DateTime.UtcNow).TotalSeconds));
            countdown.Text = Format(left);
            status.Text = "Programação ativa.";
            emptyHint.Text = "";
            Text = "ControlCenter — " + Format(left);
        } else if (executing) {
            countdown.Text = "Executando";
            status.Text = "As ações estão sendo executadas.";
            emptyHint.Text = "";
            Text = "ControlCenter — executando";
        } else {
            countdown.Text = Format(ChosenSeconds());
            status.Text = "Defina o tempo, escolha as ações e inicie.";
            emptyHint.Text = "Nenhuma programação ativa.";
            Text = "ControlCenter";
        }
        tray.Icon = busy ? iconActive : iconIdle;
        tray.Text = busy ? "ControlCenter: programação ativa" : "ControlCenter";
        if (!busy) UpdatePlanned();
        else planned.Text = "Em andamento: " + JoinLabels(pending);
    }

    string StatusText() {
        if (grace) return "Contagem final: " + Math.Max(0, (int)Math.Ceiling((graceUntilUtc - DateTime.UtcNow).TotalSeconds)) + " s. " + JoinLabels(pending);
        if (scheduleActive) return "Restam " + Format(Math.Max(0, (int)Math.Ceiling((deadlineUtc - DateTime.UtcNow).TotalSeconds))) + ". " + JoinLabels(pending);
        if (executing) return "Executando: " + JoinLabels(pending);
        return "Nenhuma programação ativa.";
    }

    static string Format(int total) {
        if (total < 0) total = 0;
        return (total / 3600).ToString("00") + ":" + ((total % 3600) / 60).ToString("00") + ":" + (total % 60).ToString("00");
    }

    public void ShowUi() {
        if (IsDisposed) return;
        if (!IsHandleCreated) CreateHandle();
        ShowInTaskbar = true;
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        ShowWindow(Handle, 9); // SW_RESTORE
        Activate();
        BringToFront();
        SetForegroundWindow(Handle);
    }

    void ShowTrayMenu() {
        if (tray.ContextMenuStrip == null) return;
        // NotifyIcon menus fail to stay open unless a window of this process is foreground.
        NativeForeground();
        tray.ContextMenuStrip.Show(Cursor.Position);
    }

    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    void NativeForeground() {
        if (!IsHandleCreated) CreateHandle();
        SetForegroundWindow(Handle);
    }

    public void DisposeTray() {
        if (tray != null) tray.Visible = false;
    }

    void OnClosing(object sender, FormClosingEventArgs e) {
        if (allowExit) return;
        // O botão X e o Alt+F4 chegam como UserClosing. Fechar a janela só oculta o programa.
        // TaskManagerClosing, desligamento do Windows e Application.Exit continuam encerrando.
        if (e.CloseReason != CloseReason.UserClosing && e.CloseReason != CloseReason.None) return;
        e.Cancel = true;
        Hide();
        ShowInTaskbar = false;
        tray.ShowBalloonTip(2500, "ControlCenter", "O programa continua na bandeja. A contagem não foi interrompida.", ToolTipIcon.Info);
    }

    void OnClosed(object sender, FormClosedEventArgs e) {
        if (allowExit) return;
        // Sem a janela, a bandeja deixa de existir. Encerrar o processo libera o mutex para uma nova abertura.
        Log("Main window closed unexpectedly: " + e.CloseReason);
        DisposeTray();
        if (exitApp != null) exitApp();
    }

    void ExitApp() {
        if (scheduleActive || executing || grace) {
            if (MessageBox.Show("Há uma programação ativa. Sair cancela as ações pendentes. Deseja sair?", "ControlCenter", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            cancelRequested = true;
            ClearPendingMarker();
        }
        allowExit = true;
        tray.Visible = false;
        if (exitApp != null) exitApp();
        else Application.Exit();
    }

    void RefreshAutoStartBox() {
        autoStart.CheckedChanged -= AutoStartChanged;
        autoStart.Checked = IsAutoStart();
        autoStart.CheckedChanged += AutoStartChanged;
    }
    void AutoStartChanged(object sender, EventArgs e) { SetAutoStart(autoStart.Checked); }

    bool IsAutoStart() {
        using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false)) {
            return k != null && k.GetValue(RunName) != null;
        }
    }
    void SetAutoStart(bool on) {
        using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true)) {
            if (k == null) return;
            if (on) k.SetValue(RunName, "\"" + Path.Combine(dir, "ControlCenter.exe") + "\" --autostart");
            else if (k.GetValue(RunName) != null) k.DeleteValue(RunName);
        }
    }

    void SaveLastActions(List<ActionItem> sel) {
        try {
            var sb = new StringBuilder();
            foreach (var a in sel) sb.Append(a.Id).Append('\t').Append(a.Path ?? "").Append('\t').Append(a.Label).AppendLine();
            File.WriteAllText(Path.Combine(dir, "ControlCenter.last"), sb.ToString(), Encoding.UTF8);
        } catch { }
    }
    void SavePendingMarker() {
        try { File.WriteAllText(Path.Combine(dir, "ControlCenter.pending"), DateTime.UtcNow.ToString("o"), Encoding.UTF8); } catch { }
    }
    void ClearPendingMarker() {
        try { var f = Path.Combine(dir, "ControlCenter.pending"); if (File.Exists(f)) File.Delete(f); } catch { }
    }
    void DiscardStaleSchedule() {
        var f = Path.Combine(dir, "ControlCenter.pending");
        if (!File.Exists(f)) return;
        try { File.Delete(f); } catch { }
        AddHistory(DateTime.Now.ToString("dd/MM HH:mm") + "  Programação anterior descartada após reinício. Nada foi executado.");
        Log("Stale schedule discarded.");
    }

    void LoadHistory() {
        try {
            var f = Path.Combine(dir, "ControlCenter.history");
            if (File.Exists(f)) history.AddRange(File.ReadAllLines(f, Encoding.UTF8));
        } catch { }
        RenderHistory();
    }
    void AddHistory(string line) {
        history.Insert(0, line);
        while (history.Count > 30) history.RemoveAt(history.Count - 1);
        try { File.WriteAllLines(Path.Combine(dir, "ControlCenter.history"), history.ToArray(), Encoding.UTF8); } catch { }
        RenderHistory();
    }
    void RenderHistory() {
        historyBox.Items.Clear();
        foreach (var h in history) historyBox.Items.Add(h);
    }
    void Log(string s) {
        try { File.AppendAllText(Path.Combine(dir, "ControlCenter.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + s + Environment.NewLine, Encoding.UTF8); } catch { }
    }
    void WriteState() {
        try {
            string state = grace ? "grace" : executing ? "executing" : scheduleActive ? "active" : "idle";
            int left = 0;
            if (grace) left = Math.Max(0, (int)Math.Ceiling((graceUntilUtc - DateTime.UtcNow).TotalSeconds));
            else if (scheduleActive) left = Math.Max(0, (int)Math.Ceiling((deadlineUtc - DateTime.UtcNow).TotalSeconds));
            File.WriteAllText(Path.Combine(dir, "ControlCenter.state"),
                "state=" + state + Environment.NewLine +
                "left=" + left + Environment.NewLine +
                "simulate=" + simulate + Environment.NewLine +
                "actions=" + (pending.Count == 0 ? "" : JoinLabels(pending)) + Environment.NewLine +
                "visible=" + Visible + Environment.NewLine,
                Encoding.UTF8);
        } catch { }
    }

    static Icon MakeIcon(string letter, Color color) {
        using (var bmp = new Bitmap(32, 32))
        using (var g = Graphics.FromImage(bmp))
        using (var back = new SolidBrush(color))
        using (var font = new Font("Segoe UI", 20, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.FillEllipse(back, 0, 0, 31, 31);
            g.DrawString(letter, font, Brushes.White, new RectangleF(0, 0, 32, 32), fmt);
            return Icon.FromHandle(bmp.GetHicon());
        }
    }

    protected override void Dispose(bool disposing) {
        if (disposing) { uiTimer.Dispose(); tray.Dispose(); }
        base.Dispose(disposing);
    }
}
