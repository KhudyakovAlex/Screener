using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Screener
{
    internal static class Program
    {
        static Mutex _mutex;

        [STAThread]
        static int Main(string[] args)
        {
            try { Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }

            if (args.Length > 0 && args[0] == "/selftest")
                return SelfTest();

            bool created;
            _mutex = new Mutex(true, @"Local\Screener.RegionCapture", out created);
            if (!created)
            {
                MessageBox.Show("Screener уже запущен — значок у часов.", "Screener");
                return 1;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate { };
            Application.Run(new TrayApp());
            return 0;
        }

        static int SelfTest()
        {
            int x = Native.GetSystemMetrics(76);
            int y = Native.GetSystemMetrics(77);
            using (var bmp = ScreenGrab.Grab(new Rectangle(x, y, 24, 24)))
            {
                if (bmp == null || bmp.Width != 24 || bmp.Height != 24)
                    return 1;
            }
            return 0;
        }
    }

    internal static class Hotkeys
    {
        public const int Ctrl = 1;
        public const int Shift = 2;
        public const int Alt = 4;

        public static int Cut = Ctrl | Shift;
        public static int Draw = Ctrl | Alt;
        public static bool Paused;

        public static void Load()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Screener"))
                {
                    if (key == null) return;
                    Cut = Read(key, "cut", Ctrl | Shift);
                    Draw = Read(key, "draw", Ctrl | Alt);
                }
            }
            catch { }
        }

        public static void Save()
        {
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Screener"))
            {
                if (key == null) return;
                key.SetValue("cut", Cut, RegistryValueKind.DWord);
                key.SetValue("draw", Draw, RegistryValueKind.DWord);
            }
        }

        public static bool CutHeld()
        {
            return !Paused && Match(Cut);
        }

        public static bool DrawHeld()
        {
            return !Paused && Match(Draw);
        }

        public static int Down()
        {
            int mask = 0;
            if (Native.IsDown(0x11) || Native.IsDown(0xA2) || Native.IsDown(0xA3)) mask |= Ctrl;
            if (Native.IsDown(0x10) || Native.IsDown(0xA0) || Native.IsDown(0xA1)) mask |= Shift;
            if (Native.IsDown(0x12) || Native.IsDown(0xA4) || Native.IsDown(0xA5)) mask |= Alt;
            return mask;
        }

        public static string Format(int mask)
        {
            var parts = new System.Collections.Generic.List<string>();
            if ((mask & Ctrl) != 0) parts.Add("Ctrl");
            if ((mask & Shift) != 0) parts.Add("Shift");
            if ((mask & Alt) != 0) parts.Add("Alt");
            if (parts.Count == 0) return "не задано";
            return string.Join("+", parts.ToArray());
        }

        static int Read(RegistryKey key, string name, int fallback)
        {
            object value = key.GetValue(name);
            if (value == null) return fallback;
            int mask = Convert.ToInt32(value) & 7;
            return mask == 0 ? fallback : mask;
        }

        static bool Match(int mask)
        {
            if (mask == 0) return false;
            return Down() == mask;
        }
    }

    internal sealed class HotkeyDialog : Form
    {
        readonly Label _keys;
        readonly System.Windows.Forms.Timer _timer;
        readonly int _busy;
        int _mask;

        public int Mask { get { return _mask; } }

        public HotkeyDialog(string title, int busy)
        {
            _busy = busy;
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            TopMost = true;
            ClientSize = new Size(360, 150);
            var hint = new Label();
            hint.Text = "Зажмите клавиши и нажмите ОК";
            hint.SetBounds(16, 16, 328, 24);
            _keys = new Label();
            _keys.Font = new Font(SystemFonts.MessageBoxFont.FontFamily, 14f, FontStyle.Bold);
            _keys.SetBounds(16, 48, 328, 32);
            _keys.Text = "не задано";
            var ok = new Button();
            ok.Text = "ОК";
            ok.SetBounds(160, 104, 80, 28);
            ok.Click += delegate { Accept(); };
            var cancel = new Button();
            cancel.Text = "Отмена";
            cancel.SetBounds(252, 104, 80, 28);
            cancel.DialogResult = DialogResult.Cancel;
            CancelButton = cancel;
            Controls.Add(hint);
            Controls.Add(_keys);
            Controls.Add(ok);
            Controls.Add(cancel);
            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 40;
            _timer.Tick += delegate { Read(); };
            _timer.Start();
        }

        void Read()
        {
            _mask = Hotkeys.Down();
            _keys.Text = _mask == _busy ? "Уже занято" : Hotkeys.Format(_mask);
        }

        void Accept()
        {
            if (_mask == 0 || _mask == _busy) return;
            DialogResult = DialogResult.OK;
            Close();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Stop();
            _timer.Dispose();
            base.OnFormClosed(e);
        }
    }

    internal sealed class TrayApp : ApplicationContext
    {
        readonly NotifyIcon _icon;
        readonly CaptureController _capture;
        readonly PhoneInbox _phone;
        readonly ToolStripMenuItem _autoStart;
        readonly ToolStripMenuItem _cutItem;
        readonly ToolStripMenuItem _drawItem;

        public TrayApp()
        {
            _icon = new NotifyIcon();
            _icon.Icon = AppIcon.Create();
            _icon.Visible = true;

            Hotkeys.Load();
            _cutItem = new ToolStripMenuItem();
            _cutItem.Click += delegate { Ask(true); };
            _drawItem = new ToolStripMenuItem();
            _drawItem.Click += delegate { Ask(false); };
            RefreshKeys();

            _autoStart = new ToolStripMenuItem("Запускать с Windows");
            _autoStart.Checked = AutoStart.IsEnabled();
            _autoStart.Click += delegate { ToggleAutoStart(); };

            _capture = new CaptureController(_icon);
            _capture.Start();
            _phone = new PhoneInbox(_capture);

            var address = new ToolStripMenuItem(PhoneInbox.AddressLine());
            address.Click += delegate
            {
                try { Clipboard.SetText(PhoneInbox.PrimaryUrl()); }
                catch { }
            };
            var menu = new ContextMenuStrip();
            menu.Items.Add(_cutItem);
            menu.Items.Add(_drawItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(address);
            menu.Items.Add(_autoStart);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Выход", null, delegate { ExitThread(); });
            _icon.ContextMenuStrip = menu;
            Application.Idle += Ready;
        }

        void Ready(object sender, EventArgs e)
        {
            Application.Idle -= Ready;
            bool turnedOn = false;
            if (!AutoStart.IsEnabled())
            {
                AutoStart.Set(true);
                _autoStart.Checked = AutoStart.IsEnabled();
                turnedOn = _autoStart.Checked;
            }
            if (Firewall.Exists())
            {
                if (!turnedOn) return;
                _icon.BalloonTipTitle = "Screener";
                _icon.BalloonTipText = "Запуск вместе с Windows включён";
                _icon.ShowBalloonTip(2000);
                return;
            }
            string text = turnedOn
                ? "Программа будет запускаться вместе с Windows.\n\nЧтобы скрин с телефона попал в буфер, нажмите «Да» и подтвердите запрос Windows. Это разрешит входящие подключения на порт 47123."
                : "Чтобы скрин с телефона попал в буфер, нажмите «Да» и подтвердите запрос Windows. Это разрешит входящие подключения на порт 47123.";
            if (MessageBox.Show(text, "Screener", MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes)
            {
                MessageBox.Show("Телефон не пришлёт скрин, пока порт 47123 закрыт.\nЗапустите Screener ещё раз и нажмите «Да».", "Screener");
                return;
            }
            if (!Firewall.Allow() || !Firewall.Exists())
                MessageBox.Show("Разрешение не включилось.\nЗапустите Screener ещё раз и подтвердите запрос Windows.", "Screener");
        }

        void Ask(bool cut)
        {
            Hotkeys.Paused = true;
            try
            {
                string title = cut ? "Вырезать кусок с экрана" : "Нарисовать на картинке из буфера";
                int busy = cut ? Hotkeys.Draw : Hotkeys.Cut;
                using (var dlg = new HotkeyDialog(title, busy))
                {
                    if (dlg.ShowDialog() != DialogResult.OK) return;
                    if (cut) Hotkeys.Cut = dlg.Mask;
                    else Hotkeys.Draw = dlg.Mask;
                    Hotkeys.Save();
                    RefreshKeys();
                }
            }
            finally
            {
                Hotkeys.Paused = false;
            }
        }

        void RefreshKeys()
        {
            _cutItem.Text = "Вырезать кусок с экрана: " + Hotkeys.Format(Hotkeys.Cut);
            _drawItem.Text = "Нарисовать на картинке из буфера: " + Hotkeys.Format(Hotkeys.Draw);
            string tip = "Вырезать " + Hotkeys.Format(Hotkeys.Cut) + ", буфер " + Hotkeys.Format(Hotkeys.Draw);
            _icon.Text = tip.Length <= 63 ? tip : tip.Substring(0, 63);
        }

        void ToggleAutoStart()
        {
            AutoStart.Set(!_autoStart.Checked);
            _autoStart.Checked = AutoStart.IsEnabled();
        }

        protected override void ExitThreadCore()
        {
            _phone.Dispose();
            _capture.Dispose();
            _icon.Visible = false;
            _icon.Dispose();
            base.ExitThreadCore();
        }
    }

    internal sealed class PhoneInbox : IDisposable
    {
        public const int Port = 47123;
        const int MaxBytes = 60 * 1024 * 1024;

        readonly CaptureController _capture;
        readonly Form _gate;
        readonly TcpListener _listener;
        readonly Thread _thread;
        volatile bool _stop;

        public PhoneInbox(CaptureController capture)
        {
            _capture = capture;
            _gate = new Form();
            _gate.ShowInTaskbar = false;
            var handle = _gate.Handle;
            if (handle == IntPtr.Zero) throw new InvalidOperationException();
            _listener = new TcpListener(IPAddress.Any, Port);
            _listener.Start();
            _thread = new Thread(Loop);
            _thread.IsBackground = true;
            _thread.Start();
        }

        public static string AddressLine()
        {
            var ip = FirstLanIp();
            if (ip == null) return "Телефон: нет сети";
            return "Телефон: " + ip + ":" + Port;
        }

        public static string PrimaryUrl()
        {
            var ip = FirstLanIp();
            if (ip == null) return "http://127.0.0.1:" + Port + "/shot";
            return "http://" + ip + ":" + Port + "/shot";
        }

        static IPAddress FirstLanIp()
        {
            IPAddress fallback = null;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var title = (nic.Name + " " + nic.Description).ToLowerInvariant();
                if (title.Contains("virtual") || title.Contains("vmware") || title.Contains("hyper-v")
                    || title.Contains("vethernet") || title.Contains("wsl") || title.Contains("docker")
                    || title.Contains("bluetooth") || title.Contains("loopback"))
                    continue;
                var props = nic.GetIPProperties();
                bool gateway = false;
                foreach (var hop in props.GatewayAddresses)
                {
                    if (hop.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(hop.Address) || hop.Address.Equals(IPAddress.Any)) continue;
                    gateway = true;
                }
                foreach (var addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(addr.Address)) continue;
                    if (gateway) return addr.Address;
                    if (fallback == null) fallback = addr.Address;
                }
            }
            return fallback;
        }

        void Loop()
        {
            while (!_stop)
            {
                TcpClient client;
                try { client = _listener.AcceptTcpClient(); }
                catch { if (_stop) break; continue; }
                ThreadPool.QueueUserWorkItem(Serve, client);
            }
        }

        void Serve(object state)
        {
            var client = (TcpClient)state;
            string who = "?";
            try
            {
                who = client.Client.RemoteEndPoint == null ? "?" : client.Client.RemoteEndPoint.ToString();
                client.ReceiveTimeout = 20000;
                client.SendTimeout = 8000;
                using (client)
                using (var stream = client.GetStream())
                {
                    string head;
                    string why;
                    if (!ReadHeader(stream, out head, out why))
                    {
                        if (head.Length > 0) Log(who + " bad request " + why);
                        Write(stream, "400");
                        return;
                    }
                    string method;
                    string path;
                    SplitRequest(head, out method, out path);
                    if (method == "GET")
                    {
                        Write(stream, "404");
                        return;
                    }
                    byte[] body;
                    if (!ReadLength(stream, head, out body, out why))
                    {
                        Log(who + " bad request " + why);
                        Write(stream, "400");
                        return;
                    }
                    Bitmap bmp;
                    try
                    {
                        bmp = Decode(body);
                    }
                    catch (Exception ex)
                    {
                        Log(who + " image " + body.Length + " " + ex.Message);
                        try { File.WriteAllBytes(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "last-shot.bin"), body); } catch { }
                        Write(stream, "400");
                        return;
                    }
                    _gate.BeginInvoke(new Action(delegate { _capture.AcceptPhoneImage(bmp); }));
                    Log(who + " ok " + body.Length);
                    Write(stream, "200");
                }
            }
            catch (Exception ex)
            {
                Log(who + " fail " + ex.Message);
                try { client.Close(); } catch { }
            }
        }

        static Bitmap Decode(byte[] body)
        {
            using (var ms = new MemoryStream(body))
            using (var img = Image.FromStream(ms, false, false))
            {
                var bmp = new Bitmap(img.Width, img.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                    g.DrawImage(img, 0, 0, img.Width, img.Height);
                return bmp;
            }
        }

        static void Log(string line)
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "shot-log.txt"),
                    DateTime.Now.ToString("HH:mm:ss ") + line + Environment.NewLine);
            }
            catch { }
        }

        static bool ReadHeader(NetworkStream stream, out string text, out string why)
        {
            text = "";
            why = "";
            var header = new MemoryStream();
            var one = new byte[1];
            while (header.Length < 16384)
            {
                if (stream.Read(one, 0, 1) != 1)
                {
                    why = "eof header " + Preview(header);
                    return false;
                }
                header.WriteByte(one[0]);
                if (header.Length >= 4)
                {
                    var buf = header.GetBuffer();
                    int n = (int)header.Length;
                    if (buf[n - 4] == '\r' && buf[n - 3] == '\n' && buf[n - 2] == '\r' && buf[n - 1] == '\n')
                        break;
                }
            }
            text = Encoding.ASCII.GetString(header.GetBuffer(), 0, (int)header.Length);
            return true;
        }

        static void SplitRequest(string head, out string method, out string path)
        {
            method = "";
            path = "/";
            int line = head.IndexOf("\r\n", StringComparison.Ordinal);
            string first = line < 0 ? head : head.Substring(0, line);
            string[] parts = first.Split(' ');
            if (parts.Length >= 1) method = parts[0].ToUpperInvariant();
            if (parts.Length >= 2)
            {
                path = parts[1];
                int q = path.IndexOf('?');
                if (q >= 0) path = path.Substring(0, q);
            }
        }

        static bool ReadLength(NetworkStream stream, string head, out byte[] body, out string why)
        {
            body = null;
            why = "";
            int length = 0;
            var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(lines[i].Substring(15).Trim(), out length);
            }
            if (length <= 0 || length > MaxBytes)
            {
                why = "length " + length;
                return false;
            }
            body = new byte[length];
            int got = 0;
            while (got < length)
            {
                int read = stream.Read(body, got, length - got);
                if (read <= 0)
                {
                    why = "body " + got + "/" + length;
                    return false;
                }
                got += read;
            }
            return true;
        }

        static string Preview(MemoryStream header)
        {
            int n = (int)Math.Min(header.Length, 180);
            var raw = header.GetBuffer();
            var chars = new char[n];
            for (int i = 0; i < n; i++)
            {
                byte b = raw[i];
                chars[i] = b >= 32 && b < 127 ? (char)b : '.';
            }
            return new string(chars);
        }

        static void Write(NetworkStream stream, string code)
        {
            var payload = code == "200" ? "ok" : "no";
            var text = "HTTP/1.1 " + code + " OK\r\nContent-Length: " + payload.Length + "\r\nConnection: close\r\n\r\n" + payload;
            var bytes = Encoding.ASCII.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }

        public void Dispose()
        {
            _stop = true;
            try { _listener.Stop(); } catch { }
            try { _gate.Dispose(); } catch { }
        }
    }

    internal static class AutoStart
    {
        const string Name = "Screener";

        public static bool IsEnabled()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
            {
                var value = key == null ? null : key.GetValue(Name) as string;
                return !string.IsNullOrEmpty(value);
            }
        }

        public static void Set(bool enable)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
            {
                if (key == null) return;
                if (enable)
                    key.SetValue(Name, "\"" + Application.ExecutablePath + "\"");
                else
                    key.DeleteValue(Name, false);
            }
        }
    }

    internal static class Firewall
    {
        const string Rule = "Screener 47123";

        public static bool Exists()
        {
            return Run("advfirewall firewall show rule name=\"" + Rule + "\"", false) == 0;
        }

        public static bool Allow()
        {
            return Run("advfirewall firewall add rule name=\"" + Rule + "\" dir=in action=allow protocol=TCP localport=47123 profile=any", true) == 0;
        }

        static int Run(string arguments, bool elevate)
        {
            try
            {
                var info = new ProcessStartInfo();
                info.FileName = "netsh";
                info.Arguments = arguments;
                info.CreateNoWindow = true;
                info.WindowStyle = ProcessWindowStyle.Hidden;
                info.UseShellExecute = elevate;
                if (elevate) info.Verb = "runas";
                using (var process = Process.Start(info))
                {
                    if (process == null) return -1;
                    if (!process.WaitForExit(20000)) return -1;
                    return process.ExitCode;
                }
            }
            catch
            {
                return -1;
            }
        }
    }

    internal sealed class CaptureController : IDisposable
    {
        const int WhMouseLl = 14;
        const int WhKeyboardLl = 13;
        const int WmMouseMove = 0x0200;
        const int WmLButtonDown = 0x0201;
        const int WmLButtonUp = 0x0202;
        const int WmRButtonDown = 0x0204;
        const int WmKeyDown = 0x0100;
        const int WmSysKeyDown = 0x0104;
        const int VkLButton = 0x01;
        const int VkShift = 0x10;
        const int VkControl = 0x11;
        const int VkMenu = 0x12;
        const int VkEscape = 0x1B;

        readonly NotifyIcon _icon;
        FrameForm _frame;
        readonly Native.HookProc _mouseProc;
        readonly Native.HookProc _keyProc;
        readonly System.Windows.Forms.Timer _timer;
        IntPtr _mouseHook;
        IntPtr _keyHook;
        IntPtr _cross;
        bool _tracking;
        bool _button;
        bool _editDown;
        bool _paste;
        bool _brokeChord;
        bool _cancel;
        bool _drawing;
        bool _drawCommit;
        bool _penDown;
        readonly List<Point> _penPts = new List<Point>();
        DrawPad _pad;
        Point _a;
        Point _b;
        bool _disposed;
        static Bitmap _held;

        public CaptureController(NotifyIcon icon)
        {
            _icon = icon;
            _mouseProc = OnMouse;
            _keyProc = OnKey;
            _cross = Native.LoadCursor(IntPtr.Zero, (IntPtr)32515);
            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 15;
            _timer.Tick += OnTick;
        }

        public void Start()
        {
            _frame = new FrameForm();
            _mouseHook = Native.SetWindowsHookEx(WhMouseLl, _mouseProc, IntPtr.Zero, 0);
            _keyHook = Native.SetWindowsHookEx(WhKeyboardLl, _keyProc, IntPtr.Zero, 0);
            _timer.Start();
        }

        void OnTick(object sender, EventArgs e)
        {
            try { Poll(); }
            catch { Cancel(); }
        }

        void Poll()
        {
            if (_disposed) return;
            bool chord = Hotkeys.CutHeld();
            bool edit = Hotkeys.DrawHeld();
            var p = Cursor.Position;
            if (Native.IsDown(VkEscape))
                _cancel = true;

            if (_drawing)
            {
                if (_pad != null)
                {
                    if (Native.IsDown(VkLButton))
                    {
                        if (!_penDown)
                            _frame.Raise();
                        _penDown = true;
                    }
                    else
                        _penDown = false;
                    if (_penPts.Count > 0)
                    {
                        var batch = _penPts.ToArray();
                        _penPts.Clear();
                        _pad.StrokeScreens(batch);
                    }
                    if (!Native.IsDown(VkLButton))
                        _pad.Lift();
                }
                bool held = _paste ? edit : chord;
                if (_cancel)
                    EndDraw(false);
                else if (!held && _pad != null)
                    EndDraw(true);
                else if (!held)
                    _drawCommit = true;
                return;
            }

            if (!_tracking)
            {
                if (edit && !_editDown)
                {
                    _editDown = true;
                    if (OpenClipboardDraw())
                        return;
                }
                else
                    _editDown = edit;

                if (!_drawing && chord && Native.IsDown(VkLButton))
                {
                    Arm(p);
                    _button = true;
                }
                return;
            }

            if (_cancel)
            {
                if (!_button)
                    Finish(false);
                else
                    _frame.HideFrame();
                return;
            }

            if (!_button)
            {
                Finish(true);
                return;
            }

            if (!_frame.HitsSave(p))
                _b = p;
            Native.SetCursor(_cross);
            var live = Norm(_a, _b);
            if (!_brokeChord && (live.Width >= 2 || live.Height >= 2))
            {
                _brokeChord = true;
                Native.Tap(0x87);
            }
            _frame.ShowSelection(live);
        }

        bool OpenClipboardDraw()
        {
            Bitmap bmp = null;
            try
            {
                if (!Clipboard.ContainsImage()) return false;
                using (var src = Clipboard.GetImage())
                {
                    if (src == null || src.Width < 1 || src.Height < 1) return false;
                    bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
                    using (var g = Graphics.FromImage(bmp))
                        g.DrawImage(src, 0, 0, src.Width, src.Height);
                }
                Native.Tap(0x87);
                var rect = Fit(bmp);
                _drawing = true;
                _paste = true;
                _drawCommit = false;
                _penDown = false;
                _penPts.Clear();
                _cancel = false;
                _pad = new DrawPad();
                _pad.Open(bmp, Inner(rect));
                bmp = null;
                _frame.ShowSelection(rect);
                _frame.Raise();
                var raise = new System.Windows.Forms.Timer();
                raise.Interval = 40;
                raise.Tick += delegate
                {
                    raise.Stop();
                    raise.Dispose();
                    if (!_disposed && _drawing) _frame.Raise();
                };
                raise.Start();
                return true;
            }
            catch
            {
                    _drawing = false;
                    _paste = false;
                    _penPts.Clear();
                    if (_pad != null)
                {
                    try { _pad.Dispose(); } catch { }
                    _pad = null;
                    bmp = null;
                }
                if (bmp != null) bmp.Dispose();
                try { _frame.HideFrame(); } catch { }
                return false;
            }
        }

        static Rectangle Inner(Rectangle rect)
        {
            if (rect.Width < 12 || rect.Height < 12) return rect;
            rect.Inflate(-3, -3);
            return rect;
        }

        static Rectangle Fit(Bitmap bmp)
        {
            int vx = Native.GetSystemMetrics(76);
            int vy = Native.GetSystemMetrics(77);
            int vw = Native.GetSystemMetrics(78);
            int vh = Native.GetSystemMetrics(79);
            int maxW = Math.Max(1, vw - 48);
            int maxH = Math.Max(1, vh - 48);
            double scale = Math.Min(1.0, Math.Min(maxW / (double)bmp.Width, maxH / (double)bmp.Height));
            int w = Math.Max(1, (int)Math.Round(bmp.Width * scale));
            int h = Math.Max(1, (int)Math.Round(bmp.Height * scale));
            return new Rectangle(vx + (vw - w) / 2, vy + (vh - h) / 2, w, h);
        }

        void Arm(Point p)
        {
            _tracking = true;
            _cancel = false;
            _brokeChord = false;
            _a = _b = p;
        }

        void Finish(bool copy)
        {
            var rect = _frame.Clamp(Norm(_a, _b));
            _tracking = false;
            _button = false;
            _cancel = false;
            bool draw = copy && rect.Width >= 2 && rect.Height >= 2
                && Hotkeys.CutHeld();
            if (!draw)
                _frame.HideFrame();
            if (draw)
            {
                _drawing = true;
                _drawCommit = false;
                _penPts.Clear();
                OpenDrawSoon(rect);
                return;
            }
            if (copy && rect.Width >= 2 && rect.Height >= 2)
                CopySoon(rect);
        }

        void OpenDrawSoon(Rectangle rect)
        {
            var timer = new System.Windows.Forms.Timer();
            timer.Interval = 40;
            timer.Tick += delegate
            {
                timer.Stop();
                timer.Dispose();
                if (_disposed || !_drawing) return;
                try
                {
                    try { Native.DwmFlush(); } catch { }
                    var bmp = ScreenGrab.Grab(rect);
                    if (bmp == null) throw new InvalidOperationException();
                    if (_drawCommit || !Hotkeys.CutHeld())
                    {
                        _frame.HideFrame();
                        PutClipboard(bmp);
                        _drawing = false;
                        _drawCommit = false;
                        return;
                    }
                    _pad = new DrawPad();
                    _pad.Open(bmp, Inner(rect));
                    _frame.ShowSelection(rect);
                    _frame.Raise();
                }
                catch
                {
                    _drawing = false;
                    _drawCommit = false;
                    _penPts.Clear();
                    try { _frame.HideFrame(); } catch { }
                    Fail();
                }
            };
            timer.Start();
        }

        void EndDraw(bool copy)
        {
            _drawing = false;
            _paste = false;
            _drawCommit = false;
            _cancel = false;
            _penPts.Clear();
            _frame.HideFrame();
            Bitmap bmp = null;
            if (_pad != null)
            {
                bmp = _pad.Take();
                _pad.Dispose();
                _pad = null;
            }
            if (copy && bmp != null)
                PutClipboard(bmp);
            else if (bmp != null)
                bmp.Dispose();
        }

        void Cancel()
        {
            _cancel = true;
            _tracking = false;
            _button = false;
            _drawing = false;
            _paste = false;
            _penPts.Clear();
            try { _frame.HideFrame(); } catch { }
            if (_pad != null)
            {
                try { _pad.Dispose(); } catch { }
                _pad = null;
            }
        }

        IntPtr OnMouse(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0)
                {
                    int msg = wParam.ToInt32();
                    var info = (Native.MsLl)Marshal.PtrToStructure(lParam, typeof(Native.MsLl));
                    var pt = new Point(info.pt.X, info.pt.Y);
                    bool onSave = _frame.HitsSave(pt);
                    if (onSave && _tracking && msg == WmMouseMove)
                        return (IntPtr)1;
                    if (onSave && msg == WmLButtonUp)
                    {
                        string saved;
                        TakePng(out saved);
                        _penPts.Clear();
                        if (_tracking) _button = false;
                        return (IntPtr)1;
                    }
                    if (onSave && _drawing && (msg == WmLButtonDown || (msg == WmMouseMove && Native.IsDown(VkLButton))))
                        return (IntPtr)1;
                    if (_drawing && _pad != null && (msg == WmLButtonDown || msg == WmLButtonUp
                        || (msg == WmMouseMove && Native.IsDown(VkLButton))))
                        _penPts.Add(pt);
                    if (!_tracking)
                    {
                        if (!_drawing && msg == WmLButtonDown && Hotkeys.CutHeld())
                        {
                            Arm(pt);
                            _button = true;
                            return (IntPtr)1;
                        }
                    }
                    else
                    {
                        _b = pt;
                        if (msg == WmLButtonUp)
                            _button = false;
                        else if (msg == WmRButtonDown)
                            _cancel = true;
                        if (msg != WmMouseMove)
                            return (IntPtr)1;
                    }
                }
            }
            catch { }
            return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        IntPtr OnKey(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0 && (_tracking || _drawing))
                {
                    int msg = wParam.ToInt32();
                    if (msg == WmKeyDown || msg == WmSysKeyDown)
                    {
                        var info = (Native.KbdLl)Marshal.PtrToStructure(lParam, typeof(Native.KbdLl));
                        if (info.vkCode == VkEscape)
                        {
                            _cancel = true;
                            return (IntPtr)1;
                        }
                    }
                }
            }
            catch { }
            return Native.CallNextHookEx(_keyHook, nCode, wParam, lParam);
        }

        void CopySoon(Rectangle rect)
        {
            var timer = new System.Windows.Forms.Timer();
            timer.Interval = 40;
            timer.Tick += delegate
            {
                timer.Stop();
                timer.Dispose();
                if (_disposed) return;
                try
                {
                    try { Native.DwmFlush(); } catch { }
                    var bmp = ScreenGrab.Grab(rect);
                    if (bmp == null) throw new InvalidOperationException();
                    PutClipboard(bmp);
                }
                catch { Fail(); }
            };
            timer.Start();
        }

        public byte[] TakePng(out string name)
        {
            name = null;
            Bitmap src = null;
            bool owned = false;
            try
            {
                if (_drawing && _pad != null)
                    src = _pad.Copy();
                else if (_tracking && _button)
                {
                    var rect = _frame.Clamp(Norm(_a, _b));
                    if (rect.Width < 2 || rect.Height < 2) return null;
                    src = ScreenGrab.Grab(rect);
                    owned = true;
                }
                if (src == null) return null;
                name = "screener-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".png";
                using (var ms = new MemoryStream())
                {
                    src.Save(ms, ImageFormat.Png);
                    var bytes = ms.ToArray();
                    try
                    {
                        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screener");
                        Directory.CreateDirectory(dir);
                        File.WriteAllBytes(Path.Combine(dir, name), bytes);
                        _icon.BalloonTipTitle = "Screener";
                        _icon.BalloonTipText = "PNG в Изображения\\Screener";
                        _icon.ShowBalloonTip(1500);
                    }
                    catch { }
                    return bytes;
                }
            }
            finally
            {
                if (owned && src != null) src.Dispose();
                else if (src != null) src.Dispose();
            }
        }

        public void AcceptPhoneImage(Bitmap bmp)
        {
            try
            {
                PutClipboard(bmp);
                _icon.BalloonTipTitle = "Screener";
                _icon.BalloonTipText = "Скрин с телефона в буфере";
                _icon.ShowBalloonTip(1500);
            }
            catch { Fail(); }
        }

        void PutClipboard(Bitmap bmp)
        {
            Clipboard.SetImage(bmp);
            var previous = _held;
            _held = bmp;
            if (previous != null) previous.Dispose();
            if (!Clipboard.ContainsImage())
                Fail();
        }

        void Fail()
        {
            try
            {
                _icon.BalloonTipTitle = "Screener";
                _icon.BalloonTipText = "Не удалось скопировать область";
                _icon.ShowBalloonTip(2000);
            }
            catch { }
        }

        static Rectangle Norm(Point a, Point b)
        {
            return new Rectangle(
                Math.Min(a.X, b.X),
                Math.Min(a.Y, b.Y),
                Math.Abs(a.X - b.X),
                Math.Abs(a.Y - b.Y));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Stop();
            _timer.Dispose();
            if (_mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(_mouseHook);
            if (_keyHook != IntPtr.Zero) Native.UnhookWindowsHookEx(_keyHook);
            if (_frame != null) _frame.Dispose();
            if (_pad != null) _pad.Dispose();
        }
    }

    internal sealed class DrawPad : Form
    {
        Bitmap _bmp;
        Bitmap _view;
        PointF _lastBmp;
        PointF _lastView;
        bool _down;
        float _sx = 1f;
        float _sy = 1f;
        int _vw = 1;
        int _vh = 1;
        readonly Pen _pen = new Pen(Color.Red, 3f);
        readonly Pen _viewPen = new Pen(Color.Red, 3f);

        public DrawPad()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            Cursor = Native.PenCursor();
            DoubleBuffered = true;
            _pen.StartCap = System.Drawing.Drawing2D.LineCap.Round;
            _pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
            _pen.LineJoin = System.Drawing.Drawing2D.LineJoin.Round;
            _viewPen.StartCap = System.Drawing.Drawing2D.LineCap.Round;
            _viewPen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
            _viewPen.LineJoin = System.Drawing.Drawing2D.LineJoin.Round;
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x08000000;
                p.ExStyle |= 0x00000080;
                return p;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x20)
            {
                Native.SetCursor(Native.Pen());
                m.Result = (IntPtr)1;
                return;
            }
            if (m.Msg == 0x21)
            {
                m.Result = (IntPtr)3;
                return;
            }
            base.WndProc(ref m);
        }

        public void Open(Bitmap bmp, Rectangle screen)
        {
            _bmp = bmp;
            _down = false;
            Bounds = screen;
            Show();
            Native.SetWindowPos(Handle, new IntPtr(-1), screen.X, screen.Y, screen.Width, screen.Height, 0x0010 | 0x0040);
            _vw = ClientSize.Width;
            _vh = ClientSize.Height;
            if (_vw < 1 || _vh < 1)
            {
                _vw = Math.Max(1, screen.Width);
                _vh = Math.Max(1, screen.Height);
            }
            _sx = bmp.Width / (float)_vw;
            _sy = bmp.Height / (float)_vh;
            if (_sx < 0.01f) _sx = 1f;
            if (_sy < 0.01f) _sy = 1f;
            _pen.Width = Math.Max(1f, 3f * Math.Max(_sx, _sy));
            _viewPen.Width = 3f;
            if (_view != null) _view.Dispose();
            _view = new Bitmap(_vw, _vh, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(_view))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.DrawImage(_bmp, 0, 0, _vw, _vh);
            }
            Invalidate();
        }

        public void StrokeScreens(Point[] screenPts)
        {
            if (_bmp == null || _view == null || screenPts == null || screenPts.Length == 0 || !IsHandleCreated)
                return;
            int l = int.MaxValue, t = int.MaxValue, r = int.MinValue, btm = int.MinValue;
            using (var gb = Graphics.FromImage(_bmp))
            using (var gv = Graphics.FromImage(_view))
            {
                gb.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                gv.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                gb.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                gv.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                for (int i = 0; i < screenPts.Length; i++)
                {
                    var wp = new Native.WinPoint();
                    wp.X = screenPts[i].X;
                    wp.Y = screenPts[i].Y;
                    Native.ScreenToClient(Handle, ref wp);
                    float x = wp.X;
                    float y = wp.Y;
                    if (x < 0 || y < 0 || x >= _vw || y >= _vh)
                    {
                        _down = false;
                        continue;
                    }
                    var bp = new PointF(x * _sx, y * _sy);
                    var vp = new PointF(x, y);
                    if (!_down)
                    {
                        _down = true;
                        _lastBmp = bp;
                        _lastView = vp;
                    }
                    gb.DrawLine(_pen, _lastBmp, bp);
                    gv.DrawLine(_viewPen, _lastView, vp);
                    Expand(ref l, ref t, ref r, ref btm, _lastView, vp);
                    _lastBmp = bp;
                    _lastView = vp;
                }
            }
            if (l < r && t < btm)
                Invalidate(Rectangle.FromLTRB(l, t, r, btm));
        }

        static void Expand(ref int l, ref int t, ref int r, ref int b, PointF a, PointF c)
        {
            const int pad = 6;
            int x0 = (int)Math.Floor(Math.Min(a.X, c.X)) - pad;
            int y0 = (int)Math.Floor(Math.Min(a.Y, c.Y)) - pad;
            int x1 = (int)Math.Ceiling(Math.Max(a.X, c.X)) + pad;
            int y1 = (int)Math.Ceiling(Math.Max(a.Y, c.Y)) + pad;
            if (x0 < l) l = x0;
            if (y0 < t) t = y0;
            if (x1 > r) r = x1;
            if (y1 > b) b = y1;
        }

        public void Lift()
        {
            _down = false;
        }

        public Bitmap Copy()
        {
            if (_bmp == null) return null;
            return new Bitmap(_bmp);
        }

        public Bitmap Take()
        {
            var bmp = _bmp;
            _bmp = null;
            Hide();
            return bmp;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (_view == null) return;
            var d = e.ClipRectangle;
            if (d.Width < 1 || d.Height < 1) return;
            var g = e.Graphics;
            g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g.DrawImage(_view, d, d.X, d.Y, d.Width, d.Height, GraphicsUnit.Pixel);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _pen.Dispose();
                _viewPen.Dispose();
                if (_bmp != null) _bmp.Dispose();
                if (_view != null) _view.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class FrameForm : IDisposable
    {
        readonly Edge[] _edges = { new Edge(true), new Edge(false), new Edge(true), new Edge(false) };
        readonly SaveChip _save = new SaveChip();

        public Rectangle Clamp(Rectangle rect)
        {
            return Rectangle.Intersect(rect, VirtualScreen());
        }

        public void ShowSelection(Rectangle rect)
        {
            int w = Math.Max(rect.Width, 1);
            int h = Math.Max(rect.Height, 1);
            _edges[0].Place(rect.X, rect.Y, w);
            _edges[1].Place(rect.X, rect.Y, h);
            _edges[2].Place(rect.X, rect.Bottom - 1, w);
            _edges[3].Place(rect.Right - 1, rect.Y, h);
            if (w > SaveChip.WidthPx + 8 && h > SaveChip.HeightPx + 8)
            {
                _save.Place(rect.Right - SaveChip.WidthPx, rect.Top);
                _save.Raise();
            }
            else
                _save.HideChip();
        }

        public bool HitsSave(Point screen)
        {
            return _save.Hit(screen);
        }

        public void HideFrame()
        {
            _save.HideChip();
            for (int i = 0; i < _edges.Length; i++)
                _edges[i].HideEdge();
        }

        public void Raise()
        {
            for (int i = 0; i < _edges.Length; i++)
                _edges[i].Raise();
            _save.Raise();
        }

        public void Dispose()
        {
            for (int i = 0; i < _edges.Length; i++)
                _edges[i].Dispose();
            _save.Dispose();
        }

        static Rectangle VirtualScreen()
        {
            return new Rectangle(
                Native.GetSystemMetrics(76),
                Native.GetSystemMetrics(77),
                Native.GetSystemMetrics(78),
                Native.GetSystemMetrics(79));
        }

        sealed class SaveChip : Form
        {
            public const int WidthPx = 64;
            public const int HeightPx = 26;
            bool _ready;
            bool _shown;
            Rectangle _spot;
            readonly Font _font = new Font(SystemFonts.MessageBoxFont.FontFamily, 9f, FontStyle.Bold);

            public SaveChip()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                AutoScaleMode = AutoScaleMode.None;
                TopMost = true;
                BackColor = Color.White;
                Text = "ScreenerPNG";
                Size = new Size(WidthPx, HeightPx);
            }

            protected override bool ShowWithoutActivation
            {
                get { return true; }
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    var p = base.CreateParams;
                    p.ExStyle |= 0x00000080;
                    p.ExStyle |= 0x00000008;
                    p.ExStyle |= 0x08000000;
                    return p;
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x20)
                {
                    Native.SetCursor(Native.LoadCursor(IntPtr.Zero, (IntPtr)32512));
                    m.Result = (IntPtr)1;
                    return;
                }
                if (m.Msg == 0x21)
                {
                    m.Result = (IntPtr)3;
                    return;
                }
                base.WndProc(ref m);
            }

            public void Place(int x, int y)
            {
                var spot = new Rectangle(x, y, WidthPx, HeightPx);
                var handle = Handle;
                if (!_ready)
                {
                    Native.SetWindowDisplayAffinity(handle, 0x11);
                    _ready = true;
                }
                if (_spot.Equals(spot) && _shown) return;
                _spot = spot;
                Native.ShowWindow(handle, 8);
                Native.SetWindowPos(handle, new IntPtr(-1), x, y, WidthPx, HeightPx, 0x0010 | 0x0040);
                _shown = true;
                Invalidate();
            }

            public bool Hit(Point screen)
            {
                if (!_shown) return false;
                var spot = _spot;
                spot.Inflate(6, 6);
                return spot.Contains(screen);
            }

            public void Raise()
            {
                if (_shown && IsHandleCreated)
                    Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0010 | 0x0001 | 0x0002);
            }

            public void HideChip()
            {
                if (_shown && IsHandleCreated)
                    Native.ShowWindow(Handle, 0);
                _shown = false;
                _spot = Rectangle.Empty;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.Clear(Color.White);
                using (var pen = new Pen(Color.FromArgb(255, 40, 40), 2f))
                    e.Graphics.DrawRectangle(pen, 1, 1, Width - 3, Height - 3);
                TextRenderer.DrawText(
                    e.Graphics,
                    "PNG",
                    _font,
                    ClientRectangle,
                    Color.FromArgb(255, 40, 40),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) _font.Dispose();
                base.Dispose(disposing);
            }
        }

        sealed class Edge : Form
        {
            readonly bool _horizontal;
            bool _regioned;
            bool _shown;
            Rectangle _place;

            public Edge(bool horizontal)
            {
                _horizontal = horizontal;
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                AutoScaleMode = AutoScaleMode.None;
                TopMost = true;
                BackColor = Color.FromArgb(255, 40, 40);
                Cursor = Native.PenCursor();
            }

            protected override bool ShowWithoutActivation
            {
                get { return true; }
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    var p = base.CreateParams;
                    p.ExStyle |= 0x00000080;
                    p.ExStyle |= 0x00000008;
                    p.ExStyle |= 0x08000000;
                    return p;
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x20)
                {
                    Native.SetCursor(Native.Pen());
                    m.Result = (IntPtr)1;
                    return;
                }
                if (m.Msg == 0x21)
                {
                    m.Result = (IntPtr)3;
                    return;
                }
                base.WndProc(ref m);
            }

            public void Place(int x, int y, int length)
            {
                if (length < 1)
                {
                    HideEdge();
                    return;
                }
                int w = _horizontal ? length : 1;
                int h = _horizontal ? 1 : length;
                var place = new Rectangle(x, y, w, h);
                var handle = Handle;
                if (!_regioned)
                {
                    Native.ApplyDash(handle, _horizontal);
                    Native.SetWindowDisplayAffinity(handle, 0x11);
                    _regioned = true;
                }
                if (_place.Equals(place) && _shown)
                    return;
                _place = place;
                Native.ShowWindow(handle, 8);
                Native.SetWindowPos(handle, new IntPtr(-1), x, y, w, h, 0x0010 | 0x0040);
                _shown = true;
            }

            public void Raise()
            {
                if (_shown && IsHandleCreated)
                    Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0010 | 0x0001 | 0x0002);
            }

            public void HideEdge()
            {
                if (_shown && IsHandleCreated)
                    Native.ShowWindow(Handle, 0);
                _shown = false;
                _place = Rectangle.Empty;
            }
        }
    }

    internal static class ScreenGrab
    {
        public static Bitmap Grab(Rectangle rect)
        {
            if (rect.Width < 1 || rect.Height < 1) return null;
            var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
            try
            {
                using (var g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(rect.Location, Point.Empty, rect.Size, CopyPixelOperation.SourceCopy);
                return bmp;
            }
            catch
            {
                bmp.Dispose();
                return null;
            }
        }
    }

    internal static class AppIcon
    {
        public static Icon Create()
        {
            using (var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var brush = new SolidBrush(Color.FromArgb(255, 40, 40)))
                        g.FillEllipse(brush, 1, 1, 30, 30);
                    using (var pen = new Pen(Color.White, 2.2f))
                        g.DrawRectangle(pen, 9, 10, 13, 10);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }

    internal static class Native
    {
        public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct WinPoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MsLl
        {
            public WinPoint pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KbdLl
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll")]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll")]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern IntPtr LoadCursorFromFile(string file);

        [DllImport("user32.dll")]
        public static extern IntPtr SetCursor(IntPtr hCursor);

        [DllImport("user32.dll")]
        public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);

        static IntPtr _pen;
        static Cursor _penCursor;

        public static IntPtr Pen()
        {
            if (_pen == IntPtr.Zero)
                _pen = LoadCursorFromFile(@"C:\Windows\Cursors\aero_pen.cur");
            if (_pen == IntPtr.Zero)
                _pen = LoadCursor(IntPtr.Zero, (IntPtr)32515);
            return _pen;
        }

        public static Cursor PenCursor()
        {
            if (_penCursor == null)
            {
                try { _penCursor = new Cursor(@"C:\Windows\Cursors\aero_pen.cur"); }
                catch { _penCursor = Cursors.Cross; }
            }
            return _penCursor;
        }

        [DllImport("user32.dll")]
        public static extern bool ScreenToClient(IntPtr hWnd, ref WinPoint lpPoint);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);

        [DllImport("user32.dll")]
        public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        public static extern uint MapVirtualKey(uint code, uint mapType);

        public static void Tap(byte vk)
        {
            byte scan = (byte)MapVirtualKey(vk, 0);
            keybd_event(vk, scan, 0, UIntPtr.Zero);
            keybd_event(vk, scan, 2, UIntPtr.Zero);
        }

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

        [DllImport("gdi32.dll")]
        public static extern int CombineRgn(IntPtr dest, IntPtr src1, IntPtr src2, int mode);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr ho);

        [DllImport("dwmapi.dll")]
        public static extern int DwmFlush();

        static IntPtr _dashH;
        static IntPtr _dashV;

        public static void ApplyDash(IntPtr hwnd, bool horizontal)
        {
            if (_dashH == IntPtr.Zero)
            {
                _dashH = MakeDash(true);
                _dashV = MakeDash(false);
            }
            IntPtr copy = CreateRectRgn(0, 0, 0, 0);
            IntPtr src = horizontal ? _dashH : _dashV;
            CombineRgn(copy, src, src, 5);
            if (SetWindowRgn(hwnd, copy, true) == 0)
                DeleteObject(copy);
        }

        static IntPtr MakeDash(bool horizontal)
        {
            const int length = 16000;
            const int on = 4;
            const int step = 7;
            IntPtr acc = CreateRectRgn(0, 0, 0, 0);
            for (int i = 0; i < length; i += step)
            {
                int seg = Math.Min(on, length - i);
                IntPtr piece = horizontal
                    ? CreateRectRgn(i, 0, i + seg, 1)
                    : CreateRectRgn(0, i, 1, i + seg);
                CombineRgn(acc, acc, piece, 2);
                DeleteObject(piece);
            }
            return acc;
        }

        public static bool IsDown(int vk)
        {
            return (GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        public static void ForceTop(IntPtr hwnd)
        {
            SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0010 | 0x0001 | 0x0002 | 0x0040);
        }
    }
}
