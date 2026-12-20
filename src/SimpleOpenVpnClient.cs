using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

// Simple OpenVPN Client - a small, readable Windows front-end for the official OpenVPN 2.5.x openvpn.exe.
// It does NOT contain any VPN code of its own: it just launches openvpn.exe and shows its output.

[assembly: AssemblyVersion("1.1.0.0")]

namespace SimpleOpenVpnClient
{
    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        static extern bool AllowSetForegroundWindow(int dwProcessId);

        static bool IsAdmin()
        {
            using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        [STAThread]
        static int Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }

            // Creating the VPN adapter and routes needs administrator rights.
            if (!IsAdmin())
            {
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath);
                    psi.UseShellExecute = true;
                    psi.Verb = "runas";
                    psi.Arguments = string.Join(" ", args);
                    Process p = Process.Start(psi);
                    if (args.Length > 0 && p != null) { p.WaitForExit(); return p.ExitCode; }
                }
                catch
                {
                    MessageBox.Show(Info.AppName + " needs administrator rights to create the VPN adapter.", Info.AppName);
                    return 1;
                }
                return 0;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (args.Length > 0 && args[0] == "--uninstall")
                return AppInstall.Uninstall(args.Length > 1 && args[1] == "--quiet");

            // Not running from the install folder (first run, or launched from Downloads):
            // install properly, then start the installed copy.
            if (!AppInstall.RunningFromInstallDir())
            {
                if (!AppInstall.EnsureInstalled()) return 1;
                try { AllowSetForegroundWindow(-1); } catch { }   // let the new window come to the front
                try { Process.Start(Info.ExePath); } catch { }
                return 0;
            }

            bool created;
            using (Mutex m = new Mutex(true, Info.MutexName, out created))
            {
                if (!created)
                {
                    // already running (maybe hidden in the tray): ask it to show its window
                    try { EventWaitHandle.OpenExisting(Info.ShowEventName).Set(); } catch { }
                    return 0;
                }
                Application.Run(new MainForm());
            }
            return 0;
        }
    }

    static class Info
    {
        public const string AppName = "Simple OpenVPN Client";
        public const string ExeName = "SimpleOpenVpnClient.exe";
        public const string Version = "1.1.0";
        public const string MutexName = "SimpleOpenVpnClient_Singleton_Mutex";
        public const string ShowEventName = "SimpleOpenVpnClient_ShowWindow_Event";

        public static string InstallDir
        {
            get
            {
                string pf = Environment.GetEnvironmentVariable("ProgramW6432");
                if (string.IsNullOrEmpty(pf)) pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                return Path.Combine(pf, AppName);
            }
        }

        public static string ExePath { get { return Path.Combine(InstallDir, ExeName); } }

        public static string DataDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SimpleOpenVpnClient"); }
        }
    }

    // First run = install the app itself (like a normal program), then hand over to the installed copy.
    static class AppInstall
    {
        const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\SimpleOpenVpnClient";

        static string StartMenuLink
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), Info.AppName + ".lnk"); }
        }

        static bool SamePath(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        public static bool RunningFromInstallDir()
        {
            return SamePath(Application.ExecutablePath, Info.ExePath);
        }

        static bool IsAppRunning()
        {
            try { Mutex.OpenExisting(Info.MutexName).Close(); return true; }
            catch { return false; }
        }

        // Shows the setup window if anything needs doing. Returns true when the installed copy is ready to launch.
        public static bool EnsureInstalled()
        {
            bool installed = File.Exists(Info.ExePath);
            bool needCopy = !installed;
            if (installed)
            {
                try
                {
                    Version mine = Assembly.GetExecutingAssembly().GetName().Version;
                    Version theirs = AssemblyName.GetAssemblyName(Info.ExePath).Version;
                    needCopy = mine > theirs;
                }
                catch { needCopy = false; }
                if (needCopy && IsAppRunning()) needCopy = false;   // can't overwrite a running copy
            }
            bool needEngine = Engine.FindExe() == null;
            if (installed && !needCopy && !needEngine) return true;

            Func<Action<string>, string> work = delegate (Action<string> status)
            {
                string err = null;
                if (needCopy) err = InstallSelf(status);
                if (err == null && needEngine) err = Engine.Install(status);
                return err;
            };
            using (SetupForm f = new SetupForm(work))
            {
                f.StartPosition = FormStartPosition.CenterScreen;
                f.ShowInTaskbar = true;
                f.ShowDialog();
                return f.Success;
            }
        }

        static string InstallSelf(Action<string> status)
        {
            try
            {
                status("Installing the app...");
                Directory.CreateDirectory(Info.InstallDir);
                File.Copy(Application.ExecutablePath, Info.ExePath, true);

                status("Adding it to the Start menu...");
                try { CreateShortcut(StartMenuLink, Info.ExePath, Info.InstallDir, Info.AppName); } catch { }

                status("Registering with Windows...");
                RegisterUninstall();
                return null;
            }
            catch (Exception ex) { return "Could not install the app: " + ex.Message; }
        }

        static void RegisterUninstall()
        {
            using (RegistryKey hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey k = hk.CreateSubKey(UninstallKey))
            {
                long kb = 0;
                try { kb = new FileInfo(Info.ExePath).Length / 1024; } catch { }
                k.SetValue("DisplayName", Info.AppName);
                k.SetValue("DisplayVersion", Info.Version);
                k.SetValue("Publisher", Info.AppName);
                k.SetValue("InstallLocation", Info.InstallDir);
                k.SetValue("DisplayIcon", Info.ExePath);
                k.SetValue("UninstallString", "\"" + Info.ExePath + "\" --uninstall");
                k.SetValue("QuietUninstallString", "\"" + Info.ExePath + "\" --uninstall --quiet");
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                k.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, kb + 12000), RegistryValueKind.DWord);
            }
        }

        // Creates a .lnk through the built-in Windows scripting object (no extra references needed).
        static void CreateShortcut(string lnkPath, string target, string workDir, string description)
        {
            Type shell = Type.GetTypeFromProgID("WScript.Shell");
            object sh = Activator.CreateInstance(shell);
            object lnk = shell.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnkPath });
            Type lt = lnk.GetType();
            lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { target });
            lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { workDir });
            lt.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { description });
            lt.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { target + ",0" });
            lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
        }

        // ------------------------------------------------------------ uninstall
        public static int Uninstall(bool quiet)
        {
            bool wipeData = false;
            if (!quiet)
            {
                if (MessageBox.Show("Uninstall " + Info.AppName + "?\n\nThis also removes the VPN engine it installed.",
                    Info.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 0;
                wipeData = MessageBox.Show("Also delete your saved VPN profiles?",
                    Info.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
            }

            // stop running copies and any tunnel started by us
            try
            {
                int me = Process.GetCurrentProcess().Id;
                foreach (Process p in Process.GetProcessesByName("SimpleOpenVpnClient"))
                    if (p.Id != me) { try { p.Kill(); } catch { } }
                foreach (Process p in Process.GetProcessesByName("openvpn"))
                {
                    try
                    {
                        if (p.MainModule.FileName.StartsWith(Engine.EngineDir, StringComparison.OrdinalIgnoreCase)) p.Kill();
                    }
                    catch { }
                }
            }
            catch { }
            Thread.Sleep(800);

            Engine.Uninstall();
            try { File.Delete(StartMenuLink); } catch { }
            try
            {
                using (RegistryKey hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                    hk.DeleteSubKeyTree(UninstallKey, false);
            }
            catch { }
            if (wipeData)
            {
                try { if (Directory.Exists(Info.DataDir)) Directory.Delete(Info.DataDir, true); } catch { }
            }

            // we can't delete our own running exe: let a tiny helper remove the folder after we exit
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe",
                    "/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"" + Info.InstallDir + "\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                Process.Start(psi);
            }
            catch { }

            if (!quiet) MessageBox.Show(Info.AppName + " was uninstalled.", Info.AppName);
            return 0;
        }
    }

    // Installs / removes the official OpenVPN core privately inside this app's own folder:
    //   C:\Program Files\Simple OpenVPN Client\engine
    // and strips everything user-facing (OpenVPN GUI, shortcuts, autostart, Apps & Features entry).
    static class Engine
    {
        const string MsiUrl = "https://swupdate.openvpn.org/community/releases/OpenVPN-2.5.9-I601-amd64.msi";

        public static string EngineDir
        {
            get { return Path.Combine(Info.InstallDir, "engine"); }
        }

        static string OurExe { get { return Path.Combine(Path.Combine(EngineDir, "bin"), "openvpn.exe"); } }

        public static bool OwnInstall { get { return File.Exists(OurExe); } }

        // Our private copy first, then any existing community OpenVPN install.
        public static string FindExe()
        {
            if (File.Exists(OurExe)) return OurExe;
            foreach (string root in new string[] {
                Environment.GetEnvironmentVariable("ProgramW6432"),
                Environment.GetEnvironmentVariable("ProgramFiles"),
                Environment.GetEnvironmentVariable("ProgramFiles(x86)") })
            {
                if (string.IsNullOrEmpty(root)) continue;
                string p = Path.Combine(root, @"OpenVPN\bin\openvpn.exe");
                if (File.Exists(p)) return p;
            }
            return null;
        }

        // ---------------------------------------------------------------- install
        // Returns null on success, otherwise a human-readable error.
        public static string Install(Action<string> status)
        {
            string tempFile = null;
            try
            {
                status("Preparing...");
                string msi = ExtractEmbeddedMsi();
                if (msi != null) tempFile = msi;
                else
                {
                    msi = FindLocalMsi();
                    if (msi == null)
                    {
                        tempFile = Path.Combine(Path.GetTempPath(), "OpenVPN-2.5.9-I601-amd64.msi");
                        msi = tempFile;
                        Download(MsiUrl, tempFile, status);
                    }
                }

                status("Verifying files...");
                string sig = RunCapture("powershell.exe",
                    "-NoProfile -ExecutionPolicy Bypass -Command \"$s = Get-AuthenticodeSignature -LiteralPath '" + msi.Replace("'", "''") +
                    "'; Write-Output ($s.Status.ToString() + '|' + $s.SignerCertificate.Subject)\"");
                if (!sig.StartsWith("Valid|") || sig.IndexOf("OpenVPN", StringComparison.OrdinalIgnoreCase) < 0)
                    return "The setup package failed its security check (" + sig + ").";

                List<string> before = ProductCodes();
                status("Installing components... (this can take up to a minute)");
                Directory.CreateDirectory(EngineDir);
                int code = RunWait("msiexec.exe", "/i \"" + msi + "\" /qn /norestart INSTALLDIR=\"" + EngineDir + "\"");
                if (code != 0 && code != 3010) return "The installer exited with code " + code + ".";

                string newCode = null;
                foreach (string pc in ProductCodes())
                    if (!before.Contains(pc)) newCode = pc;

                if (!File.Exists(OurExe))
                    return "OpenVPN 2.5.9 seems to be installed elsewhere already. Remove it from Windows Settings > Apps and try again.";

                status("Finishing up...");
                if (newCode != null)
                    File.WriteAllText(Path.Combine(EngineDir, "product.txt"), newCode);
                Cleanup(newCode);
                return null;
            }
            catch (Exception ex) { return ex.Message; }
            finally
            {
                try { if (tempFile != null && File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            }
        }

        // Remove everything the OpenVPN installer added that a user would see.
        static void Cleanup(string productCode)
        {
            // OpenVPN GUI: process, exe, autostart, shortcuts
            try { foreach (Process p in Process.GetProcessesByName("openvpn-gui")) p.Kill(); } catch { }
            try { File.Delete(Path.Combine(Path.Combine(EngineDir, "bin"), "openvpn-gui.exe")); } catch { }
            try
            {
                string menu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "OpenVPN");
                if (Directory.Exists(menu)) Directory.Delete(menu, true);
            }
            catch { }
            try
            {
                string desk = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
                foreach (string f in Directory.GetFiles(desk, "OpenVPN*.lnk")) File.Delete(f);
            }
            catch { }
            try
            {
                using (RegistryKey hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey run = hk.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (run != null)
                        foreach (string name in run.GetValueNames())
                        {
                            string v = run.GetValue(name) as string;
                            if (v != null && v.IndexOf("openvpn-gui", StringComparison.OrdinalIgnoreCase) >= 0)
                                run.DeleteValue(name, false);
                        }
                }
            }
            catch { }

            // Background services we don't need (we run openvpn.exe ourselves, elevated)
            foreach (string svc in new string[] { "OpenVPNService", "OpenVPNServiceInteractive", "OpenVPNServiceLegacy" })
            {
                try { RunWait("sc.exe", "stop " + svc); } catch { }
                try { RunWait("sc.exe", "config " + svc + " start= disabled"); } catch { }
            }

            // Hide the entry from Settings > Apps (the app can still remove the engine itself)
            if (productCode != null)
            {
                try
                {
                    using (RegistryKey hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                    using (RegistryKey k = hk.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + productCode, true))
                    {
                        if (k != null) k.SetValue("SystemComponent", 1, RegistryValueKind.DWord);
                    }
                }
                catch { }
            }
        }

        // ---------------------------------------------------------------- uninstall
        public static string Uninstall()
        {
            try
            {
                string codeFile = Path.Combine(EngineDir, "product.txt");
                if (!File.Exists(codeFile)) return "No engine installed by this app was found.";
                string code = File.ReadAllText(codeFile).Trim();
                int rc = RunWait("msiexec.exe", "/x " + code + " /qn /norestart");
                try { if (Directory.Exists(EngineDir)) Directory.Delete(EngineDir, true); } catch { }
                if (rc == 0 || rc == 3010 || rc == 1605) return null;
                return "The uninstaller exited with code " + rc + ".";
            }
            catch (Exception ex) { return ex.Message; }
        }

        // ---------------------------------------------------------------- helpers
        static List<string> ProductCodes()
        {
            List<string> r = new List<string>();
            try
            {
                using (RegistryKey hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey un = hk.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                {
                    if (un == null) return r;
                    foreach (string name in un.GetSubKeyNames())
                    {
                        if (!name.StartsWith("{")) continue;
                        using (RegistryKey k = un.OpenSubKey(name))
                        {
                            string dn = k == null ? null : k.GetValue("DisplayName") as string;
                            if (dn != null && Regex.IsMatch(dn, @"^OpenVPN \d")) r.Add(name);
                        }
                    }
                }
            }
            catch { }
            return r;
        }

        static string ExtractEmbeddedMsi()
        {
            try
            {
                Assembly a = Assembly.GetExecutingAssembly();
                foreach (string n in a.GetManifestResourceNames())
                {
                    if (!n.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)) continue;
                    string dest = Path.Combine(Path.GetTempPath(), "core-" + Guid.NewGuid().ToString("N") + ".msi");
                    using (Stream src = a.GetManifestResourceStream(n))
                    using (FileStream f = File.Create(dest))
                        src.CopyTo(f);
                    return dest;
                }
            }
            catch { }
            return null;
        }

        static string FindLocalMsi()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            foreach (string dir in new string[] { baseDir, Path.Combine(baseDir, "deps") })
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    string[] f = Directory.GetFiles(dir, "OpenVPN-*.msi");
                    if (f.Length > 0) return f[0];
                }
                catch { }
            }
            return null;
        }

        static void Download(string url, string dest, Action<string> status)
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
            status("Downloading components...");
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream src = resp.GetResponseStream())
            using (FileStream f = File.Create(dest))
            {
                long total = resp.ContentLength, got = 0;
                byte[] buf = new byte[65536];
                int n, last = -1;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    f.Write(buf, 0, n);
                    got += n;
                    if (total > 0)
                    {
                        int pct = (int)(got * 100 / total);
                        if (pct != last) { last = pct; status("Downloading components... " + pct + "%"); }
                    }
                }
            }
        }

        public static string RunCapture(string exe, string args)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.CreateNoWindow = true;
            using (Process p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd();
                p.WaitForExit(30000);
                return o.Trim();
            }
        }

        static int RunWait(string exe, string args)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            using (Process p = Process.Start(psi))
            {
                p.WaitForExit();
                return p.ExitCode;
            }
        }
    }

    class DBPanel : Panel
    {
        public DBPanel() { DoubleBuffered = true; }
    }

    // The "Setting things up..." window shown the first time (or whenever the engine is missing).
    class SetupForm : Form
    {
        public bool Success;
        static readonly Color BG = ColorTranslator.FromHtml("#12141c");
        static readonly Color TXT = ColorTranslator.FromHtml("#e6e8ef");
        static readonly Color DIM = ColorTranslator.FromHtml("#8a90a2");
        static readonly Color ACCENT = ColorTranslator.FromHtml("#4f8cff");
        static readonly Color TRACK = ColorTranslator.FromHtml("#2a3050");
        static readonly Color RED = ColorTranslator.FromHtml("#e5484d");
        static readonly Color BTN = ColorTranslator.FromHtml("#2c3042");

        Label lblTitle, lblStatus;
        DBPanel bar;
        Button btnRetry, btnClose;
        System.Windows.Forms.Timer anim;
        int pos;
        bool running;

        Func<Action<string>, string> workFn;

        public SetupForm(Func<Action<string>, string> work)
        {
            workFn = work;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = Info.AppName;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(480, 210);
            BackColor = BG;
            ForeColor = TXT;
            Font = new Font("Segoe UI", 9.5f);

            lblTitle = new Label();
            lblTitle.SetBounds(28, 24, 424, 36);
            lblTitle.Font = new Font("Segoe UI", 16f, FontStyle.Bold);

            Label lblSub = new Label();
            lblSub.SetBounds(28, 64, 424, 22);
            lblSub.ForeColor = DIM;
            lblSub.Text = "First-time setup. This only happens once.";

            bar = new DBPanel();
            bar.SetBounds(28, 104, 424, 8);
            bar.Paint += PaintBar;

            lblStatus = new Label();
            lblStatus.SetBounds(28, 124, 424, 44);
            lblStatus.ForeColor = DIM;

            btnRetry = MakeBtn("Retry", ACCENT);
            btnRetry.SetBounds(236, 164, 100, 34);
            btnRetry.Click += delegate { Start(); };
            btnClose = MakeBtn("Close", BTN);
            btnClose.SetBounds(352, 164, 100, 34);
            btnClose.Click += delegate { Close(); };
            btnRetry.Visible = false;
            btnClose.Visible = false;

            Controls.Add(lblTitle);
            Controls.Add(lblSub);
            Controls.Add(bar);
            Controls.Add(lblStatus);
            Controls.Add(btnRetry);
            Controls.Add(btnClose);

            anim = new System.Windows.Forms.Timer();
            anim.Interval = 16;
            anim.Tick += delegate { pos += 7; bar.Invalidate(); };

            Shown += delegate { Start(); };
        }

        static Button MakeBtn(string text, Color back)
        {
            Button b = new Button();
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.UseVisualStyleBackColor = false;
            b.BackColor = back;
            b.ForeColor = Color.White;
            b.Cursor = Cursors.Hand;
            b.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            return b;
        }

        void PaintBar(object s, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            int w = bar.Width, h = bar.Height;
            using (SolidBrush t = new SolidBrush(TRACK)) g.FillRectangle(t, 0, 0, w, h);
            if (!running) return;
            int seg = w / 3;
            int x = pos % (w + seg) - seg;
            int left = Math.Max(0, x), right = Math.Min(x + seg, w);
            if (right > left)
                using (SolidBrush b = new SolidBrush(ACCENT)) g.FillRectangle(b, left, 0, right - left, h);
        }

        void Start()
        {
            running = true;
            btnRetry.Visible = false;
            btnClose.Visible = false;
            lblTitle.Text = "Setting things up...";
            lblTitle.ForeColor = TXT;
            lblStatus.ForeColor = DIM;
            lblStatus.Text = "Starting...";
            anim.Start();

            Thread t = new Thread(delegate ()
            {
                string err;
                try { err = workFn(delegate (string m) { SetStatus(m); }); }
                catch (Exception ex) { err = ex.Message; }
                try { BeginInvoke(new Action(delegate { Finish(err); })); } catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        void SetStatus(string m)
        {
            try { BeginInvoke(new Action(delegate { lblStatus.Text = m; })); } catch { }
        }

        void Finish(string err)
        {
            running = false;
            anim.Stop();
            bar.Invalidate();
            if (err == null)
            {
                Success = true;
                Close();
                return;
            }
            lblTitle.Text = "Setup failed";
            lblTitle.ForeColor = RED;
            lblStatus.ForeColor = TXT;
            lblStatus.Text = err;
            btnRetry.Visible = true;
            btnClose.Visible = true;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (running) e.Cancel = true;   // don't abort halfway through an install
            base.OnFormClosing(e);
        }
    }

    enum VpnState { Disconnected, Connecting, Connected, Disconnecting, Failed }

    class MainForm : Form
    {
        const string AppName = "Simple OpenVPN Client";

        // ---- colours ----
        static readonly Color BG = ColorTranslator.FromHtml("#12141c");
        static readonly Color PANEL = ColorTranslator.FromHtml("#1b1e2a");
        static readonly Color SEL = ColorTranslator.FromHtml("#2a3050");
        static readonly Color LOGBG = ColorTranslator.FromHtml("#0c0e14");
        static readonly Color TXT = ColorTranslator.FromHtml("#e6e8ef");
        static readonly Color DIM = ColorTranslator.FromHtml("#8a90a2");
        static readonly Color ACCENT = ColorTranslator.FromHtml("#4f8cff");
        static readonly Color GREEN = ColorTranslator.FromHtml("#3ddc84");
        static readonly Color RED = ColorTranslator.FromHtml("#e5484d");
        static readonly Color AMBER = ColorTranslator.FromHtml("#ffb84d");
        static readonly Color BTNGREY = ColorTranslator.FromHtml("#2c3042");

        // ---- paths / settings ----
        string appDir, profilesDir, settingsFile;
        string openvpnPath;
        string lastProfileName;

        // ---- UI ----
        ListBox lst;
        Button btnImport, btnRemove, btnConnect, btnCopyIp;
        Label lblStatus, lblProfile, lblIp, lblNet, lblTime;
        TextBox txtLog;
        NotifyIcon tray;
        ToolStripMenuItem trayShow, trayToggle;
        System.Windows.Forms.Timer clock;
        Icon icoIdle, icoBusy, icoOn;          // tray (small)
        Icon winIdle, winBusy, winOn;          // window / taskbar (large)

        // ---- runtime state ----
        List<string> profiles = new List<string>();
        VpnState state = VpnState.Disconnected;
        Process proc;
        int mgmtPort;
        string mgmtPw;
        bool cfgHasCipher;
        string activeProfile;     // full path of the profile currently connecting/connected
        string pendingProfile;    // switch to this one once the current tunnel is down
        bool userStopped;
        bool exiting;
        string vpnIp, vpnNet;
        DateTime connectedAt;

        public MainForm()
        {
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;

            appDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SimpleOpenVpnClient");
            profilesDir = Path.Combine(appDir, "profiles");
            settingsFile = Path.Combine(appDir, "settings.ini");
            MigrateOldData();
            Directory.CreateDirectory(profilesDir);
            LoadSettings();

            Text = AppName;
            ClientSize = new Size(820, 520);
            MinimumSize = new Size(720, 460);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BG;
            ForeColor = TXT;
            Font = new Font("Segoe UI", 9.5f);

            icoIdle = LoadIcon("icon-idle.ico", DIM, SystemInformation.SmallIconSize);
            icoBusy = LoadIcon("icon-busy.ico", AMBER, SystemInformation.SmallIconSize);
            icoOn = LoadIcon("icon-on.ico", GREEN, SystemInformation.SmallIconSize);
            winIdle = LoadIcon("icon-idle.ico", DIM, SystemInformation.IconSize);
            winBusy = LoadIcon("icon-busy.ico", AMBER, SystemInformation.IconSize);
            winOn = LoadIcon("icon-on.ico", GREEN, SystemInformation.IconSize);
            Icon = winIdle;

            BuildUi();
            BuildTray();

            clock = new System.Windows.Forms.Timer();
            clock.Interval = 1000;
            clock.Tick += delegate { UpdateClock(); };
            clock.Start();

            ReloadProfiles();
            UpdateUi();
            Shown += delegate
            {
                ShowWindow();   // make sure we open restored and in front, never minimized
                if (FindOpenVpn() == null) RunSetup(); else Log("Requirements OK.");
            };

            // a second launch (Start menu / shortcut) asks this instance to show itself
            try
            {
                EventWaitHandle ev = new EventWaitHandle(false, EventResetMode.AutoReset, Info.ShowEventName);
                Thread listener = new Thread(delegate ()
                {
                    while (true)
                    {
                        ev.WaitOne();
                        Post(delegate { ShowWindow(); });
                    }
                });
                listener.IsBackground = true;
                listener.Start();
            }
            catch { }
            Log("Ready. Import your .ovpn file (Import button), select it, and press Connect.");
            if (FindOpenVpn() == null)
                Log("Checking requirements...");
        }

        void MigrateOldData()
        {
            try
            {
                if (Directory.Exists(profilesDir)) return;
                string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                foreach (string name in new string[] { "OvpnClient", "THMVpn" })
                {
                    string old = Path.Combine(roaming, name);
                    if (!Directory.Exists(old)) continue;
                    Directory.CreateDirectory(profilesDir);
                    string oldProfiles = Path.Combine(old, "profiles");
                    if (Directory.Exists(oldProfiles))
                        foreach (string f in Directory.GetFiles(oldProfiles, "*.ovpn"))
                            File.Copy(f, Path.Combine(profilesDir, Path.GetFileName(f)), true);
                    break;
                }
            }
            catch { }
        }

        // =====================================================================
        //  UI construction
        // =====================================================================
        void BuildUi()
        {
            // ----- left: profiles -----
            Panel left = new Panel();
            left.Dock = DockStyle.Left;
            left.Width = 250;
            left.BackColor = PANEL;
            left.Padding = new Padding(14);

            lst = new ListBox();
            lst.Dock = DockStyle.Fill;
            lst.BackColor = PANEL;
            lst.ForeColor = TXT;
            lst.BorderStyle = BorderStyle.None;
            lst.DrawMode = DrawMode.OwnerDrawFixed;
            lst.ItemHeight = 38;
            lst.DrawItem += DrawProfile;
            lst.SelectedIndexChanged += delegate { UpdateUi(); };
            lst.DoubleClick += delegate { ConnectOrSwitchToSelected(); };

            Panel leftBtns = new Panel();
            leftBtns.Dock = DockStyle.Bottom;
            leftBtns.Height = 96;

            btnRemove = MakeBtn("Remove profile", BTNGREY, TXT);
            btnRemove.Dock = DockStyle.Top;
            btnRemove.Height = 38;
            btnRemove.Click += delegate { RemoveSelected(); };

            Panel sp1 = new Panel();
            sp1.Dock = DockStyle.Top;
            sp1.Height = 10;

            btnImport = MakeBtn("+  Import .ovpn", ACCENT, Color.White);
            btnImport.Dock = DockStyle.Top;
            btnImport.Height = 38;
            btnImport.Click += delegate { ImportDialog(); };

            leftBtns.Controls.Add(btnRemove);
            leftBtns.Controls.Add(sp1);
            leftBtns.Controls.Add(btnImport);

            Label lblP = new Label();
            lblP.Text = "PROFILES";
            lblP.Dock = DockStyle.Top;
            lblP.Height = 28;
            lblP.ForeColor = DIM;
            lblP.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);

            left.Controls.Add(lst);        // fill first
            left.Controls.Add(leftBtns);
            left.Controls.Add(lblP);

            // ----- right: status + log -----
            Panel right = new Panel();
            right.Dock = DockStyle.Fill;
            right.Padding = new Padding(18);

            txtLog = new TextBox();
            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.Dock = DockStyle.Fill;
            txtLog.BackColor = LOGBG;
            txtLog.ForeColor = ColorTranslator.FromHtml("#b8bdd0");
            txtLog.BorderStyle = BorderStyle.None;
            txtLog.Font = new Font("Consolas", 9f);

            Panel sp2 = new Panel();
            sp2.Dock = DockStyle.Top;
            sp2.Height = 14;

            Panel btnRow = new Panel();
            btnRow.Dock = DockStyle.Top;
            btnRow.Height = 48;

            btnConnect = MakeBtn("Connect", ACCENT, Color.White);
            btnConnect.SetBounds(0, 0, 260, 46);
            btnConnect.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
            btnConnect.Click += delegate { OnConnectClicked(); };

            btnCopyIp = MakeBtn("Copy my VPN IP", BTNGREY, TXT);
            btnCopyIp.SetBounds(272, 0, 170, 46);
            btnCopyIp.Click += delegate
            {
                if (vpnIp != null)
                {
                    try { Clipboard.SetText(vpnIp); Log("Copied " + vpnIp + " to clipboard."); } catch { }
                }
            };

            btnRow.Controls.Add(btnConnect);
            btnRow.Controls.Add(btnCopyIp);

            Panel sp1b = new Panel();
            sp1b.Dock = DockStyle.Top;
            sp1b.Height = 14;

            Panel card = new Panel();
            card.Dock = DockStyle.Top;
            card.Height = 130;
            card.BackColor = PANEL;

            lblTime = new Label();
            lblTime.Dock = DockStyle.Right;
            lblTime.Width = 130;
            lblTime.TextAlign = ContentAlignment.TopRight;
            lblTime.Font = new Font("Consolas", 14f, FontStyle.Bold);
            lblTime.ForeColor = DIM;
            lblTime.Padding = new Padding(0, 14, 14, 0);
            lblTime.Text = "";

            lblStatus = new Label();
            lblStatus.AutoSize = true;
            lblStatus.Location = new Point(18, 12);
            lblStatus.Font = new Font("Segoe UI", 20f, FontStyle.Bold);

            lblProfile = new Label();
            lblProfile.AutoSize = true;
            lblProfile.Location = new Point(20, 58);
            lblProfile.ForeColor = DIM;

            lblIp = new Label();
            lblIp.AutoSize = true;
            lblIp.Location = new Point(20, 80);
            lblIp.ForeColor = DIM;

            lblNet = new Label();
            lblNet.AutoSize = true;
            lblNet.Location = new Point(20, 102);
            lblNet.ForeColor = DIM;

            card.Controls.Add(lblTime);
            card.Controls.Add(lblStatus);
            card.Controls.Add(lblProfile);
            card.Controls.Add(lblIp);
            card.Controls.Add(lblNet);

            right.Controls.Add(txtLog);   // fill first
            right.Controls.Add(sp2);
            right.Controls.Add(btnRow);
            right.Controls.Add(sp1b);
            right.Controls.Add(card);

            Controls.Add(right);
            Controls.Add(left);
        }

        void BuildTray()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            trayShow = new ToolStripMenuItem("Show window");
            trayShow.Click += delegate { ShowWindow(); };
            trayToggle = new ToolStripMenuItem("Connect");
            trayToggle.Click += delegate { OnConnectClicked(); };
            ToolStripMenuItem trayExit = new ToolStripMenuItem("Disconnect && Exit");
            trayExit.Click += delegate { ExitApp(); };
            menu.Items.Add(trayShow);
            menu.Items.Add(trayToggle);
            ToolStripMenuItem trayEngine = new ToolStripMenuItem("Remove VPN engine...");
            trayEngine.Click += delegate { RemoveEngine(); };
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(trayEngine);
            menu.Items.Add(trayExit);

            tray = new NotifyIcon();
            tray.Icon = icoIdle;
            tray.Text = AppName + " - Disconnected";
            tray.ContextMenuStrip = menu;
            tray.Visible = true;
            tray.DoubleClick += delegate { ShowWindow(); };
        }

        Button MakeBtn(string text, Color back, Color fore)
        {
            Button b = new Button();
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.UseVisualStyleBackColor = false;
            b.Cursor = Cursors.Hand;
            b.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            Recolor(b, back, fore);
            return b;
        }

        static void Recolor(Button b, Color back, Color fore)
        {
            b.BackColor = back;
            b.ForeColor = fore;
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(Math.Min(255, back.R + 22), Math.Min(255, back.G + 22), Math.Min(255, back.B + 22));
            b.FlatAppearance.MouseDownBackColor = Color.FromArgb(Math.Max(0, back.R - 15), Math.Max(0, back.G - 15), Math.Max(0, back.B - 15));
        }

        // Icons are embedded in the exe (see build.bat); fall back to a drawn dot if missing.
        static Icon LoadIcon(string resource, Color fallback, Size size)
        {
            try
            {
                using (Stream st = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
                    if (st != null) return new Icon(st, size);
            }
            catch { }
            return MakeIcon(fallback);
        }

        static Icon MakeIcon(Color c)
        {
            Bitmap bmp = new Bitmap(32, 32);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, 2, 2, 28, 28);
                using (Pen p = new Pen(Color.White, 3f)) g.DrawEllipse(p, 7, 7, 18, 18);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        void DrawProfile(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= profiles.Count) return;
            bool sel = (e.State & DrawItemState.Selected) != 0;
            using (SolidBrush b = new SolidBrush(sel ? SEL : PANEL))
                e.Graphics.FillRectangle(b, e.Bounds);

            string full = profiles[e.Index];
            bool active = activeProfile != null && string.Equals(activeProfile, full, StringComparison.OrdinalIgnoreCase)
                          && (state == VpnState.Connected || state == VpnState.Connecting);
            if (active)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (SolidBrush d = new SolidBrush(state == VpnState.Connected ? GREEN : AMBER))
                    e.Graphics.FillEllipse(d, e.Bounds.X + 10, e.Bounds.Y + (e.Bounds.Height - 9) / 2, 9, 9);
            }
            Rectangle tr = new Rectangle(e.Bounds.X + 30, e.Bounds.Y, e.Bounds.Width - 34, e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, Path.GetFileNameWithoutExtension(full), Font, tr, TXT,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        }

        // =====================================================================
        //  Settings & profiles
        // =====================================================================
        void LoadSettings()
        {
            try
            {
                if (!File.Exists(settingsFile)) return;
                foreach (string line in File.ReadAllLines(settingsFile))
                {
                    int i = line.IndexOf('=');
                    if (i < 0) continue;
                    string k = line.Substring(0, i).Trim();
                    string v = line.Substring(i + 1).Trim();
                    if (k == "openvpn" && File.Exists(v)) openvpnPath = v;
                    if (k == "last") lastProfileName = v;
                }
            }
            catch { }
        }

        void SaveSettings()
        {
            try
            {
                List<string> l = new List<string>();
                if (openvpnPath != null) l.Add("openvpn=" + openvpnPath);
                if (lastProfileName != null) l.Add("last=" + lastProfileName);
                File.WriteAllLines(settingsFile, l.ToArray());
            }
            catch { }
        }

        void ReloadProfiles()
        {
            string keep = SelectedProfile();
            if (keep == null && lastProfileName != null)
                keep = Path.Combine(profilesDir, lastProfileName);

            profiles.Clear();
            lst.Items.Clear();
            string[] files = Directory.GetFiles(profilesDir, "*.ovpn");
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            foreach (string f in files)
            {
                profiles.Add(f);
                lst.Items.Add(Path.GetFileNameWithoutExtension(f));
            }
            int idx = -1;
            if (keep != null)
                idx = profiles.FindIndex(delegate (string p) { return string.Equals(p, keep, StringComparison.OrdinalIgnoreCase); });
            if (idx < 0 && profiles.Count > 0) idx = 0;
            if (idx >= 0) lst.SelectedIndex = idx;
        }

        string SelectedProfile()
        {
            int i = lst == null ? -1 : lst.SelectedIndex;
            if (i < 0 || i >= profiles.Count) return null;
            return profiles[i];
        }

        void ImportDialog()
        {
            OpenFileDialog dlg = new OpenFileDialog();
            dlg.Title = "Select your .ovpn VPN configuration(s)";
            dlg.Filter = "OpenVPN config (*.ovpn)|*.ovpn|All files (*.*)|*.*";
            dlg.Multiselect = true;
            if (dlg.ShowDialog(this) != DialogResult.OK) return;

            string lastImported = null;
            int n = 0;
            foreach (string f in dlg.FileNames)
            {
                try
                {
                    string name = Path.GetFileName(f);
                    if (!name.EndsWith(".ovpn", StringComparison.OrdinalIgnoreCase)) name += ".ovpn";
                    string dest = Path.Combine(profilesDir, name);
                    File.Copy(f, dest, true);
                    lastImported = dest;
                    n++;
                }
                catch (Exception ex) { Log("Import failed: " + ex.Message); }
            }
            if (n > 0)
            {
                lastProfileName = Path.GetFileName(lastImported);
                SaveSettings();
                ReloadProfiles();
                int idx = profiles.FindIndex(delegate (string p) { return string.Equals(p, lastImported, StringComparison.OrdinalIgnoreCase); });
                if (idx >= 0) lst.SelectedIndex = idx;
                Log("Imported " + n + " profile(s).");
            }
        }

        void RemoveSelected()
        {
            string p = SelectedProfile();
            if (p == null) return;
            if (string.Equals(p, activeProfile, StringComparison.OrdinalIgnoreCase) &&
                (state == VpnState.Connected || state == VpnState.Connecting))
            {
                MessageBox.Show(this, "Disconnect first, then remove this profile.", AppName);
                return;
            }
            if (MessageBox.Show(this, "Remove profile \"" + Path.GetFileNameWithoutExtension(p) + "\"?\n(This only deletes the copy inside Simple OpenVPN Client.)",
                AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try { File.Delete(p); } catch (Exception ex) { Log("Could not delete: " + ex.Message); }
            ReloadProfiles();
            UpdateUi();
        }

        // =====================================================================
        //  VPN engine
        // =====================================================================
        string FindOpenVpn()
        {
            if (openvpnPath != null && File.Exists(openvpnPath)) return openvpnPath;
            openvpnPath = Engine.FindExe();
            if (openvpnPath != null) SaveSettings();
            return openvpnPath;
        }

        // Shows the "Setting things up" window and waits until the engine is ready.
        bool RunSetup()
        {
            using (SetupForm f = new SetupForm(Engine.Install))
            {
                f.ShowDialog(this);
                if (f.Success)
                {
                    openvpnPath = null;
                    FindOpenVpn();
                    Log("VPN engine ready.");
                    UpdateUi();
                    return true;
                }
            }
            Log("VPN engine setup did not finish. Press Connect to try again.");
            return false;
        }

        bool EnsureOpenVpn()
        {
            if (FindOpenVpn() != null) return true;
            return RunSetup();
        }

        void PostLog(string s) { Post(delegate { Log(s); }); }

        void RemoveEngine()
        {
            if (state == VpnState.Connected || state == VpnState.Connecting || state == VpnState.Disconnecting)
            {
                MessageBox.Show(this, "Disconnect first.", AppName);
                return;
            }
            if (!Engine.OwnInstall)
            {
                MessageBox.Show(this, "There is no engine installed by this app.", AppName);
                return;
            }
            if (MessageBox.Show(this, "Remove the VPN engine? It will be set up again automatically next time you connect.",
                AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            Log("Removing the VPN engine...");
            Thread t = new Thread(delegate ()
            {
                string err = Engine.Uninstall();
                PostLog(err == null ? "VPN engine removed." : "Could not remove the engine: " + err);
                Post(delegate { openvpnPath = null; UpdateUi(); });
            });
            t.IsBackground = true;
            t.Start();
        }

        // returns {major, minor} or null
        int[] GetVersion()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(openvpnPath, "--version");
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(4000);
                    Match m = Regex.Match(o, @"OpenVPN (\d+)\.(\d+)\.(\d+)");
                    if (m.Success)
                        return new int[] { int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value) };
                }
            }
            catch { }
            return null;
        }

        // =====================================================================
        //  Connect / disconnect
        // =====================================================================
        void OnConnectClicked()
        {
            string sel = SelectedProfile();
            bool busy = state == VpnState.Connected || state == VpnState.Connecting;

            if (state == VpnState.Disconnecting) return;

            if (!busy)
            {
                if (sel == null) { Log("Import a .ovpn profile first."); return; }
                StartConnect(sel);
            }
            else
            {
                bool differs = sel != null && !string.Equals(sel, activeProfile, StringComparison.OrdinalIgnoreCase);
                if (differs) pendingProfile = sel;   // switch
                Disconnect();
            }
        }

        void ConnectOrSwitchToSelected()
        {
            string sel = SelectedProfile();
            if (sel == null) return;
            if (state == VpnState.Disconnecting) { pendingProfile = sel; return; }
            if (state == VpnState.Connected || state == VpnState.Connecting)
            {
                if (string.Equals(sel, activeProfile, StringComparison.OrdinalIgnoreCase)) return;
                pendingProfile = sel;
                Disconnect();
            }
            else StartConnect(sel);
        }

        void StartConnect(string profile)
        {
            if (!EnsureOpenVpn()) return;
            if (!File.Exists(profile)) { Log("Profile file missing."); return; }

            lastProfileName = Path.GetFileName(profile);
            SaveSettings();

            int[] ver = GetVersion();
            bool legacyMode = ver != null && (ver[0] > 2 || (ver[0] == 2 && ver[1] >= 6));

            mgmtPort = FreePort();
            string runCfg = PrepareConfig(profile);
            if (runCfg == null) return;
            StringBuilder args = new StringBuilder();
            args.Append("--config \"" + runCfg + "\" ");
            args.Append("--management 127.0.0.1 " + mgmtPort + " \"" + Path.Combine(appDir, "mgmt.pw") + "\" ");
            args.Append("--verb 3 ");
            if (ver == null || ver[0] > 2 || (ver[0] == 2 && ver[1] >= 5))
            {
                args.Append("--data-ciphers AES-256-GCM:AES-128-GCM:AES-256-CBC:AES-128-CBC:BF-CBC ");
                if (!cfgHasCipher) args.Append("--data-ciphers-fallback AES-256-CBC ");
            }
            if (legacyMode)
                args.Append("--providers legacy default ");

            vpnIp = null; vpnNet = null; userStopped = false;
            activeProfile = profile;
            txtLog.Clear();
            Log("Starting: " + Path.GetFileNameWithoutExtension(profile));
            Log("Using " + openvpnPath + (ver != null ? "  (v" + ver[0] + "." + ver[1] + ")" : ""));
            if (legacyMode) Log("OpenVPN 2.6+ detected: enabling legacy cipher support.");
            if (ver != null && ver[0] >= 3) Log("WARNING: this looks like OpenVPN 3.x which can't do old ciphers. Use 2.5.x.");

            ProcessStartInfo psi = new ProcessStartInfo(openvpnPath, args.ToString());
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.WorkingDirectory = profilesDir;

            try
            {
                Process p = new Process();
                p.StartInfo = psi;
                p.EnableRaisingEvents = true;
                p.OutputDataReceived += delegate (object s, DataReceivedEventArgs e) { if (e.Data != null) Post(delegate { OnLine(e.Data); }); };
                p.ErrorDataReceived += delegate (object s, DataReceivedEventArgs e) { if (e.Data != null) Post(delegate { OnLine(e.Data); }); };
                p.Exited += delegate { Post(delegate { OnExited(p); }); };
                proc = p;
                SetState(VpnState.Connecting);
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
            }
            catch (Exception ex)
            {
                Log("Could not start OpenVPN: " + ex.Message);
                proc = null;
                SetState(VpnState.Failed);
            }
        }

        // Makes a cleaned temporary copy of the profile (the original is never modified).
        string PrepareConfig(string profile)
        {
            try
            {
                string runDir = Path.Combine(appDir, "run");
                Directory.CreateDirectory(runDir);
                string[] lines = File.ReadAllLines(profile);
                bool tcp = false;
                cfgHasCipher = false;
                foreach (string l in lines)
                {
                    string t = l.Trim();
                    if (Regex.IsMatch(t, @"^cipher\s+", RegexOptions.IgnoreCase)) cfgHasCipher = true;
                    if (Regex.IsMatch(t, @"^proto\s+tcp", RegexOptions.IgnoreCase) ||
                        Regex.IsMatch(t, @"^remote\s+\S+\s+\d+\s+tcp", RegexOptions.IgnoreCase)) tcp = true;
                }
                List<string> outLines = new List<string>();
                foreach (string l in lines)
                {
                    string t = l.Trim();
                    if (tcp && Regex.IsMatch(t, @"^explicit-exit-notify", RegexOptions.IgnoreCase))
                    {
                        Log("Config fix: removed 'explicit-exit-notify' (only valid for UDP).");
                        continue;
                    }
                    outLines.Add(l);
                }
                string dest = Path.Combine(runDir, "current.ovpn");
                File.WriteAllLines(dest, outLines.ToArray());

                mgmtPw = Guid.NewGuid().ToString("N");
                File.WriteAllText(Path.Combine(appDir, "mgmt.pw"), mgmtPw);
                return dest;
            }
            catch (Exception ex)
            {
                Log("Could not prepare config: " + ex.Message);
                SetState(VpnState.Failed);
                return null;
            }
        }

        void Disconnect()
        {
            if (proc == null) { SetState(VpnState.Disconnected); return; }
            userStopped = true;
            SetState(VpnState.Disconnecting);
            Log("Disconnecting...");
            Process p = proc;
            int port = mgmtPort;
            Thread t = new Thread(delegate ()
            {
                try { SendSigterm(port, mgmtPw); } catch { }
                try { if (!p.WaitForExit(6000)) p.Kill(); } catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        static void SendSigterm(int port, string pw)
        {
            using (TcpClient c = new TcpClient())
            {
                c.Connect(IPAddress.Loopback, port);
                NetworkStream s = c.GetStream();
                byte[] d = Encoding.ASCII.GetBytes(pw + "\r\n");
                s.Write(d, 0, d.Length);
                s.Flush();
                Thread.Sleep(300);
                d = Encoding.ASCII.GetBytes("signal SIGTERM\r\n");
                s.Write(d, 0, d.Length);
                s.Flush();
                Thread.Sleep(400);
            }
        }

        static int FreePort()
        {
            TcpListener l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        void KillNow()
        {
            try { if (proc != null && !proc.HasExited) proc.Kill(); } catch { }
        }

        void OnExited(Process p)
        {
            if (p != proc) return;   // an older process
            int code = 0;
            try { code = p.ExitCode; } catch { }
            bool wasConnected = state == VpnState.Connected;
            proc = null;
            activeProfile = null;

            if (userStopped)
            {
                Log("Disconnected.");
                SetState(VpnState.Disconnected);
            }
            else if (wasConnected)
            {
                Log("Connection lost / closed by server.");
                SetState(VpnState.Disconnected);
            }
            else
            {
                Log("OpenVPN exited (code " + code + ") before the tunnel came up. Read the log above for the reason.");
                SetState(VpnState.Failed);
            }

            string next = pendingProfile;
            pendingProfile = null;
            if (next != null && !exiting) StartConnect(next);
        }

        // =====================================================================
        //  Log parsing
        // =====================================================================
        void OnLine(string line)
        {
            Log(line);

            if (line.Contains("Initialization Sequence Completed"))
            {
                connectedAt = DateTime.Now;
                SetState(VpnState.Connected);
                try { tray.ShowBalloonTip(2500, AppName, "Connected" + (vpnIp != null ? " - your IP: " + vpnIp : ""), ToolTipIcon.Info); } catch { }
            }

            Match m = Regex.Match(line, @"ifconfig (\d+\.\d+\.\d+\.\d+) (\d+\.\d+\.\d+\.\d+)");
            if (m.Success) { vpnIp = m.Groups[1].Value; UpdateUi(); }
            else
            {
                m = Regex.Match(line, @"set a DHCP IP/netmask of (\d+\.\d+\.\d+\.\d+)/");
                if (m.Success) { vpnIp = m.Groups[1].Value; UpdateUi(); }
            }

            m = Regex.Match(line, @"route (\d+\.\d+\.\d+\.\d+) (\d+\.\d+\.\d+\.\d+)");
            if (m.Success && line.Contains("PUSH_REPLY"))
            {
                vpnNet = m.Groups[1].Value + "/" + MaskBits(m.Groups[2].Value);
                UpdateUi();
            }

            if (line.Contains("AUTH_FAILED"))
                Hint("Authentication failed. Re-download a fresh .ovpn from your VPN provider.");
            if (line.Contains("TLS key negotiation failed") || line.Contains("TLS handshake failed"))
                Hint("Can't reach the VPN server. Check that the server/lab is actually running, your internet works, and try again in a minute.");
            if (line.Contains("currently in use") || line.Contains("No Windows adapters found"))
                Hint("Another VPN app is holding the adapter. Quit OpenVPN Connect / other OpenVPN clients (tray icon -> Exit) and try again.");
            if (line.Contains("Unknown cipher") || line.Contains("cipher BF-CBC") && line.Contains("not"))
                Hint("Cipher problem. Make sure OpenVPN 2.5.9 is installed (not OpenVPN Connect 3.x).");
        }

        static int MaskBits(string mask)
        {
            int bits = 0;
            foreach (string part in mask.Split(new char[] { '.' }))
            {
                int v;
                if (!int.TryParse(part, out v)) continue;
                while (v > 0) { bits += v & 1; v >>= 1; }
            }
            return bits;
        }

        void Hint(string s) { Log("[" + AppName + "] " + s); }

        void Log(string s)
        {
            if (txtLog.TextLength > 80000) txtLog.Text = txtLog.Text.Substring(txtLog.TextLength - 40000);
            txtLog.AppendText(s + "\r\n");
        }

        void Post(Action a)
        {
            try
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke(a);
            }
            catch { }
        }

        // =====================================================================
        //  UI state
        // =====================================================================
        void SetState(VpnState s)
        {
            state = s;
            UpdateUi();
        }

        void UpdateUi()
        {
            string sel = SelectedProfile();
            string selName = sel == null ? "" : Path.GetFileNameWithoutExtension(sel);
            string actName = activeProfile == null ? "" : Path.GetFileNameWithoutExtension(activeProfile);
            bool busy = state == VpnState.Connected || state == VpnState.Connecting;
            bool differs = busy && sel != null && !string.Equals(sel, activeProfile, StringComparison.OrdinalIgnoreCase);

            switch (state)
            {
                case VpnState.Disconnected:
                    lblStatus.Text = "Disconnected"; lblStatus.ForeColor = DIM; break;
                case VpnState.Connecting:
                    lblStatus.Text = "Connecting..."; lblStatus.ForeColor = AMBER; break;
                case VpnState.Connected:
                    lblStatus.Text = "Connected"; lblStatus.ForeColor = GREEN; break;
                case VpnState.Disconnecting:
                    lblStatus.Text = "Disconnecting..."; lblStatus.ForeColor = AMBER; break;
                case VpnState.Failed:
                    lblStatus.Text = "Failed"; lblStatus.ForeColor = RED; break;
            }

            lblProfile.Text = busy || state == VpnState.Disconnecting ? "Profile:  " + actName : (sel != null ? "Selected:  " + selName : "No profile - click Import");
            lblIp.Text = vpnIp != null && state == VpnState.Connected ? "Your VPN IP:  " + vpnIp : "";
            lblNet.Text = vpnNet != null && state == VpnState.Connected ? "Network:  " + vpnNet : "";
            lblIp.ForeColor = state == VpnState.Connected ? TXT : DIM;
            lblNet.ForeColor = state == VpnState.Connected ? TXT : DIM;
            if (state != VpnState.Connected) lblTime.Text = "";

            btnCopyIp.Enabled = vpnIp != null && state == VpnState.Connected;
            btnImport.Enabled = true;
            btnRemove.Enabled = sel != null;

            if (state == VpnState.Disconnecting)
            {
                btnConnect.Enabled = false;
                btnConnect.Text = "Disconnecting...";
                Recolor(btnConnect, BTNGREY, TXT);
            }
            else if (busy)
            {
                btnConnect.Enabled = true;
                if (differs) { btnConnect.Text = "Switch to " + selName; Recolor(btnConnect, ACCENT, Color.White); }
                else { btnConnect.Text = state == VpnState.Connecting ? "Cancel" : "Disconnect"; Recolor(btnConnect, RED, Color.White); }
            }
            else
            {
                btnConnect.Enabled = sel != null;
                btnConnect.Text = "Connect";
                Recolor(btnConnect, sel != null ? ACCENT : BTNGREY, sel != null ? Color.White : DIM);
            }

            if (tray != null)
            {
                tray.Icon = state == VpnState.Connected ? icoOn : (busy || state == VpnState.Disconnecting ? icoBusy : icoIdle);
                string t = AppName + " - " + lblStatus.Text;
                if (t.Length > 60) t = t.Substring(0, 60);
                tray.Text = t;
                trayToggle.Text = busy ? "Disconnect" : "Connect";
                trayToggle.Enabled = state != VpnState.Disconnecting;
            }
            Icon = state == VpnState.Connected ? winOn : (busy ? winBusy : winIdle);
            lst.Invalidate();
        }

        void UpdateClock()
        {
            if (state != VpnState.Connected) return;
            TimeSpan t = DateTime.Now - connectedAt;
            lblTime.Text = string.Format("{0:00}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds);
            lblTime.ForeColor = GREEN;
        }

        // =====================================================================
        //  Window / exit handling
        // =====================================================================
        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hWnd);

        void ShowWindow()
        {
            Show();
            WindowState = FormWindowState.Normal;
            TopMost = true;      // brief topmost toggle reliably lifts the window above others
            TopMost = false;
            Activate();
            try { SetForegroundWindow(Handle); } catch { }
        }

        void ExitApp()
        {
            exiting = true;
            KillNow();
            tray.Visible = false;
            Application.Exit();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            bool busy = state == VpnState.Connected || state == VpnState.Connecting;
            if (!exiting && e.CloseReason == CloseReason.UserClosing && busy)
            {
                e.Cancel = true;
                Hide();
                try { tray.ShowBalloonTip(2000, AppName, "Still connected - running in the tray. Right-click the icon to exit.", ToolTipIcon.Info); } catch { }
                return;
            }
            exiting = true;
            KillNow();
            if (tray != null) tray.Visible = false;
            base.OnFormClosing(e);
        }
    }
}
