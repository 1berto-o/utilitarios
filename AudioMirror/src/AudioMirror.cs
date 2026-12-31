// AudioMirror: copies the audio of the default output device to every other active output (WASAPI loopback).
// Build: csc /target:winexe /platform:x64 /optimize+ /out:AudioMirror.exe AudioMirror.cs
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator {
    [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IMMDeviceCollection c);
    [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice d);
}
[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceCollection {
    [PreserveSig] int GetCount(out int n);
    [PreserveSig] int Item(int i, out IMMDevice d);
}
[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice {
    [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
    [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
}
[ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioClient {
    [PreserveSig] int Initialize(int share, uint flags, long duration, long period, IntPtr fmt, IntPtr session);
    [PreserveSig] int GetBufferSize(out int frames);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out int frames);
    [PreserveSig] int IsFormatSupported(int share, IntPtr fmt, out IntPtr closest);
    [PreserveSig] int GetMixFormat(out IntPtr fmt);
    [PreserveSig] int GetDevicePeriod(out long def, out long min);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr h);
    [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object o);
}
[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioRenderClient {
    [PreserveSig] int GetBuffer(int frames, out IntPtr data);
    [PreserveSig] int ReleaseBuffer(int frames, int flags);
}
[ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioCaptureClient {
    [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out int flags, out long devPos, out long qpc);
    [PreserveSig] int ReleaseBuffer(int frames);
    [PreserveSig] int GetNextPacketSize(out int frames);
}
[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioEndpointVolume {
    [PreserveSig] int RegisterControlChangeNotify(IntPtr p);
    [PreserveSig] int UnregisterControlChangeNotify(IntPtr p);
    [PreserveSig] int GetChannelCount(out int n);
    [PreserveSig] int SetMasterVolumeLevel(float f, IntPtr ctx);
    [PreserveSig] int SetMasterVolumeLevelScalar(float f, IntPtr ctx);
    [PreserveSig] int GetMasterVolumeLevel(out float f);
    [PreserveSig] int GetMasterVolumeLevelScalar(out float f);
    [PreserveSig] int SetChannelVolumeLevel(int c, float f, IntPtr ctx);
    [PreserveSig] int SetChannelVolumeLevelScalar(int c, float f, IntPtr ctx);
    [PreserveSig] int GetChannelVolumeLevel(int c, out float f);
    [PreserveSig] int GetChannelVolumeLevelScalar(int c, out float f);
    [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool m, IntPtr ctx);
    [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool m);
}

[StructLayout(LayoutKind.Sequential)]
struct PROPERTYKEY { public Guid Fmt; public int Pid; }
[StructLayout(LayoutKind.Explicit, Size = 24)]
struct PROPVARIANT { [FieldOffset(0)] public short Type; [FieldOffset(8)] public int Int; [FieldOffset(8)] public IntPtr Ptr; }
[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPropertyStore {
    [PreserveSig] int GetCount(out int n);
    [PreserveSig] int GetAt(int i, out PROPERTYKEY k);
    [PreserveSig] int GetValue(ref PROPERTYKEY k, out PROPVARIANT v);
}
// Undocumented interface used by the Windows sound panel to choose the default device.
[ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")] class PolicyConfigClient { }
[ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPolicyConfig {
    void GetMixFormat(); void GetDeviceFormat(); void ResetDeviceFormat(); void SetDeviceFormat(); void GetProcessingPeriod();
    void SetProcessingPeriod(); void GetShareMode(); void SetShareMode(); void GetPropertyValue(); void SetPropertyValue();
    [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
}

class Target {
    public string Id;
    public IAudioClient Client;
    public IAudioRenderClient Render;
    public IAudioEndpointVolume Volume;
    public int BufferFrames;
    public bool Running;
    public float LastVolume, Offset;
}

static class Program {
    const uint LOOPBACK = 0x00020000, EVENTCALLBACK = 0x00040000, AUTOCONVERT = 0x80000000, SRCQUALITY = 0x08000000;
    const int SILENT = 2, CLSCTX_ALL = 23, DEVICE_INVALIDATED = unchecked((int)0x88890004);
    const int PrimeMs = 20, MaxQueuedMs = 80, IdleStopMs = 5000;

    [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")] static extern void CopyMemory(IntPtr dst, IntPtr src, IntPtr n);
    [DllImport("avrt.dll", CharSet = CharSet.Unicode)] static extern IntPtr AvSetMmThreadCharacteristics(string task, ref int index);

    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT v);

    static string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AudioMirror.log");
    static string lastLog;

    static void Log(string s) {
        if (s == lastLog) return; // do not repeat the same message on every retry
        lastLog = s;
        try {
            if (File.Exists(logPath) && new FileInfo(logPath).Length > 262144) File.Delete(logPath);
            File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + s + Environment.NewLine);
        } catch { }
    }
    static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
    static T Activate<T>(IMMDevice d) {
        Guid g = typeof(T).GUID; object o; Check(d.Activate(ref g, CLSCTX_ALL, IntPtr.Zero, out o)); return (T)o;
    }
    static T Service<T>(IAudioClient c) {
        Guid g = typeof(T).GUID; object o; Check(c.GetService(ref g, out o)); return (T)o;
    }
    static string DefaultId(IMMDeviceEnumerator en, out IMMDevice d) {
        string id = null;
        if (en.GetDefaultAudioEndpoint(0, 1, out d) == 0) d.GetId(out id);
        return id;
    }
    static List<IMMDevice> ActiveDevices(IMMDeviceEnumerator en, out string key) {
        var list = new List<IMMDevice>(); var ids = new List<string>();
        IMMDeviceCollection c; Check(en.EnumAudioEndpoints(0, 1, out c));
        int n; c.GetCount(out n);
        for (int i = 0; i < n; i++) { IMMDevice d; string id; if (c.Item(i, out d) == 0 && d.GetId(out id) == 0) { list.Add(d); ids.Add(id); } }
        ids.Sort(); key = string.Join("|", ids.ToArray());
        return list;
    }

    const int Both = 0, SpeakersOnly = 1, HeadphonesOnly = 2;
    const int FormSpeakers = 1, FormHeadphones = 3;
    static readonly string[] modeNames = { "Ambos", "Somente caixa", "Somente fone" };
    static string modePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AudioMirror.mode");
    static volatile int mode;
    static volatile bool quit;
    static AutoResetEvent wake = new AutoResetEvent(false);

    [STAThread]
    static void Main() {
        bool first;
        using (var mutex = new Mutex(true, @"Local\AudioMirror", out first)) {
            if (!first) return;
            try { mode = Math.Max(0, Array.IndexOf(modeNames, File.ReadAllText(modePath).Trim())); } catch { mode = Both; }
            var worker = new Thread(Worker);
            worker.SetApartmentState(ApartmentState.MTA);
            worker.IsBackground = true;
            worker.Start();
            RunTray();
            quit = true; wake.Set(); worker.Join(3000);
        }
    }

    static void RunTray() {
        Application.EnableVisualStyles();
        var icons = new[] { MakeIcon("A", Color.SeaGreen), MakeIcon("C", Color.RoyalBlue), MakeIcon("F", Color.DarkOrange) };
        var menu = new ContextMenuStrip();
        var items = new ToolStripMenuItem[modeNames.Length];
        using (var tray = new NotifyIcon()) {
            Action refresh = () => {
                for (int i = 0; i < items.Length; i++) items[i].Checked = i == mode;
                tray.Icon = icons[mode]; tray.Text = "AudioMirror: " + modeNames[mode];
            };
            for (int i = 0; i < items.Length; i++) {
                int m = i;
                items[i] = new ToolStripMenuItem(modeNames[i], null, (s, e) => {
                    mode = m; wake.Set(); refresh();
                    try { File.WriteAllText(modePath, modeNames[m]); } catch (Exception x) { Log("Mode not saved: " + x.Message); }
                });
                menu.Items.Add(items[i]);
            }
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Sair", null, (s, e) => Application.Exit());
            tray.ContextMenuStrip = menu;
            // Left click opens the same menu as right click.
            var show = typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic);
            tray.MouseUp += (s, e) => { if (e.Button == MouseButtons.Left && show != null) show.Invoke(tray, null); };
            refresh();
            tray.Visible = true;
            Application.Run();
            tray.Visible = false;
        }
    }

    static Icon MakeIcon(string letter, Color color) {
        using (var bmp = new Bitmap(32, 32))
        using (var g = Graphics.FromImage(bmp))
        using (var back = new SolidBrush(color))
        using (var font = new Font("Segoe UI", 22, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.FillEllipse(back, 0, 0, 31, 31);
            g.DrawString(letter, font, Brushes.White, new RectangleF(0, 0, 32, 32), fmt);
            return Icon.FromHandle(bmp.GetHicon());
        }
    }

    // The only thread that mirrors and changes the default device, so a session always ends before a switch.
    static void Worker() {
        int idx = 0; AvSetMmThreadCharacteristics("Audio", ref idx);
        var en = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        string applied = null;
        while (!quit) {
            try {
                int m = mode; string key; var devices = ActiveDevices(en, out key);
                // Applied on a mode change or reconnection only; a manual choice made in Windows is respected.
                if (applied != m + "|" + key) { SelectDefault(en, devices, m); applied = m + "|" + key; }
                if (m == Both) RunSession(en);
            }
            catch (Exception e) {
                int hr = Marshal.GetHRForException(e);
                Log(hr == DEVICE_INVALIDATED ? "Device disconnected." : "Session ended: 0x" + hr.ToString("X8") + " " + e.ToString());
            }
            GC.Collect(); GC.WaitForPendingFinalizers();
            wake.WaitOne(1000);
        }
    }

    // Sets the console and multimedia roles; the communications role is left as the user configured it.
    static void SelectDefault(IMMDeviceEnumerator en, List<IMMDevice> devices, int m) {
        int form = m == HeadphonesOnly ? FormHeadphones : FormSpeakers;
        foreach (var d in devices) {
            if (!IsOnboard(d, form)) continue;
            string id; Check(d.GetId(out id));
            var policy = (IPolicyConfig)new PolicyConfigClient();
            for (int role = 0; role < 2; role++) {
                IMMDevice cur; string curId = null;
                if (en.GetDefaultAudioEndpoint(0, role, out cur) == 0) cur.GetId(out curId);
                if (curId != id) Check(policy.SetDefaultEndpoint(id, role));
            }
            Log("Mode " + modeNames[m] + ": default output " + id + ".");
            return;
        }
        Log("Mode " + modeNames[m] + ": selected output is not connected.");
    }

    static bool IsOnboard(IMMDevice d, int form) {
        IntPtr p; Check(d.OpenPropertyStore(0, out p));
        try {
            var store = (IPropertyStore)Marshal.GetObjectForIUnknown(p);
            PROPVARIANT v;
            var formKey = new PROPERTYKEY { Fmt = new Guid("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E"), Pid = 0 };
            var busKey = new PROPERTYKEY { Fmt = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Pid = 24 };
            if (store.GetValue(ref formKey, out v) != 0 || v.Int != form) return false;
            if (store.GetValue(ref busKey, out v) != 0) return false;
            bool onboard = v.Type == 31 && Marshal.PtrToStringUni(v.Ptr) == "HDAUDIO";
            PropVariantClear(ref v);
            return onboard;
        } finally { Marshal.Release(p); }
    }

    // Runs until the mode, the default device or the set of active devices changes, or an error occurs.
    static void RunSession(IMMDeviceEnumerator en) {
        IMMDevice src; string srcId = DefaultId(en, out src);
        string key; var devices = ActiveDevices(en, out key);
        if (srcId == null || devices.Count < 2) { Log("Waiting for two or more active outputs."); return; }

        IntPtr fmt = IntPtr.Zero;
        IAudioClient cap = null;
        var targets = new List<Target>();
        var ev = new AutoResetEvent(false);
        try {
            cap = Activate<IAudioClient>(src);
            Check(cap.GetMixFormat(out fmt));
            int rate = Marshal.ReadInt32(fmt, 4), align = Marshal.ReadInt16(fmt, 12);
            Check(cap.Initialize(0, LOOPBACK | EVENTCALLBACK, 2000000, 0, fmt, IntPtr.Zero));
            Check(cap.SetEventHandle(ev.SafeWaitHandle.DangerousGetHandle()));
            var reader = Service<IAudioCaptureClient>(cap);
            var srcVol = Activate<IAudioEndpointVolume>(src);
            float lastSrc; bool lastMute;
            Check(srcVol.GetMasterVolumeLevelScalar(out lastSrc)); Check(srcVol.GetMute(out lastMute));

            foreach (var d in devices) {
                string id; d.GetId(out id);
                if (id == srcId) continue;
                try {
                    var t = new Target { Id = id, Client = Activate<IAudioClient>(d) };
                    Check(t.Client.Initialize(0, AUTOCONVERT | SRCQUALITY, 2000000, 0, fmt, IntPtr.Zero));
                    Check(t.Client.GetBufferSize(out t.BufferFrames));
                    t.Render = Service<IAudioRenderClient>(t.Client);
                    t.Volume = Activate<IAudioEndpointVolume>(d);
                    Check(t.Volume.GetMasterVolumeLevelScalar(out t.LastVolume));
                    t.Offset = t.LastVolume - lastSrc;
                    targets.Add(t);
                } catch (Exception e) { Log("Output skipped " + id + ": " + e.Message); }
            }
            if (targets.Count == 0) return;
            Check(cap.Start());
            Log("Mirroring " + srcId + " to " + targets.Count + " output(s), " + rate + " Hz.");

            int prime = rate * PrimeMs / 1000, maxQueued = rate * MaxQueuedMs / 1000;
            int lastSound = Environment.TickCount, lastVol = lastSound, lastDev = lastSound;
            while (true) {
                if (quit || mode != Both) { Log("Mirroring stopped."); return; }
                ev.WaitOne(50);
                int now = Environment.TickCount, frames;
                Check(reader.GetNextPacketSize(out frames));
                while (frames > 0) {
                    IntPtr data; int flags; long a, b;
                    Check(reader.GetBuffer(out data, out frames, out flags, out a, out b));
                    bool silent = (flags & SILENT) != 0;
                    if (!silent) lastSound = now;
                    bool idle = now - lastSound > IdleStopMs;
                    foreach (var t in targets) if (!idle) Write(t, data, frames, align, silent, prime, maxQueued);
                    Check(reader.ReleaseBuffer(frames));
                    Check(reader.GetNextPacketSize(out frames));
                }
                // Stop idle outputs so that an open stream does not keep the computer awake.
                if (now - lastSound > IdleStopMs)
                    foreach (var t in targets) if (t.Running) { t.Client.Stop(); t.Client.Reset(); t.Running = false; }

                if (now - lastVol >= 50) { lastVol = now; SyncVolume(srcVol, targets, ref lastSrc, ref lastMute); }
                if (now - lastDev >= 1000) {
                    lastDev = now;
                    IMMDevice d; string k; ActiveDevices(en, out k);
                    if (DefaultId(en, out d) != srcId || k != key) { Log("Devices changed, restarting."); return; }
                }
            }
        } finally {
            if (cap != null) { cap.Stop(); Marshal.ReleaseComObject(cap); }
            foreach (var t in targets) { t.Client.Stop(); Marshal.ReleaseComObject(t.Render); Marshal.ReleaseComObject(t.Client); }
            if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
            ev.Close();
        }
    }

    static void Write(Target t, IntPtr data, int frames, int align, bool silent, int prime, int maxQueued) {
        int queued; IntPtr dst;
        Check(t.Client.GetCurrentPadding(out queued));
        if (queued > maxQueued) return; // bound the delay when the clocks of two devices drift apart
        if (queued == 0) {              // (re)build a small safety margin after start or underrun
            Check(t.Render.GetBuffer(prime, out dst));
            Check(t.Render.ReleaseBuffer(prime, SILENT));
            queued = prime;
        }
        if (frames > t.BufferFrames - queued) return;
        Check(t.Render.GetBuffer(frames, out dst));
        if (!silent) CopyMemory(dst, data, new IntPtr((long)frames * align));
        Check(t.Render.ReleaseBuffer(frames, silent ? SILENT : 0));
        if (!t.Running) { Check(t.Client.Start()); t.Running = true; }
    }

    // The volume and mute of the default device drive the others; each output keeps its own offset.
    static void SyncVolume(IAudioEndpointVolume src, List<Target> targets, ref float lastSrc, ref bool lastMute) {
        float s, v; bool m;
        Check(src.GetMasterVolumeLevelScalar(out s)); Check(src.GetMute(out m));
        bool moved = Math.Abs(s - lastSrc) > 0.001f;
        foreach (var t in targets) {
            Check(t.Volume.GetMasterVolumeLevelScalar(out v));
            if (moved) {
                Check(t.Volume.SetMasterVolumeLevelScalar(Math.Max(0f, Math.Min(1f, s + t.Offset)), IntPtr.Zero));
                Check(t.Volume.GetMasterVolumeLevelScalar(out t.LastVolume));
            } else if (Math.Abs(v - t.LastVolume) > 0.001f) { t.Offset = v - s; t.LastVolume = v; }
            if (m != lastMute) Check(t.Volume.SetMute(m, IntPtr.Zero));
        }
        lastSrc = s; lastMute = m;
    }
}
