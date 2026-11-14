using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace Bontot
{
    /// <summary>
    /// "Admin mode": a logon task (Task Scheduler, highest privileges) starts the dock elevated, so Win+1…9 and
    /// window switching also work while an admin app is in front (Windows hides keys and windows of elevated apps
    /// from normal-rights processes). Apps the dock opens never inherit admin rights: they are started with the
    /// desktop shell's own token (see StartUnelevated).
    /// </summary>
    internal static class Elevation
    {
        public const string TaskName = "Bontot";

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int cb; public string lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }
        [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

        [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", SetLastError = true)] static extern bool ChangeWindowMessageFilterEx(IntPtr h, uint msg, uint action, IntPtr info);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr proc, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attrs, int impLevel, int type, out IntPtr dup);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CreateProcessWithTokenW(IntPtr token, uint logonFlags, string app, StringBuilder cmd, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
        [DllImport("userenv.dll", SetLastError = true)] static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
        [DllImport("userenv.dll")] static extern bool DestroyEnvironmentBlock(IntPtr env);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool GetTokenInformation(IntPtr token, int cls, out int info, int len, out int retLen);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();

        static bool? elevated;

        /// <summary>True when this account can get admin rights through a UAC prompt for itself (an administrator
        /// with a split token, or already elevated). A standard user would have to type another account's password,
        /// which would create the task for that other account, so admin mode is not offered then.</summary>
        public static bool CanElevate
        {
            get
            {
                if (IsElevated) return true;
                IntPtr tok;
                if (!OpenProcessToken(GetCurrentProcess(), 0x0008 /* TOKEN_QUERY */, out tok)) return false;
                try
                {
                    int type, len;
                    // TokenElevationType (18): 1 = default (standard user or UAC off), 2 = full, 3 = limited (admin, split token)
                    return GetTokenInformation(tok, 18, out type, 4, out len) && type == 3;
                }
                finally { CloseHandle(tok); }
            }
        }

        public static bool IsElevated
        {
            get
            {
                if (elevated == null)
                {
                    try { elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
                    catch (Exception) { elevated = false; }
                }
                return elevated.Value;
            }
        }

        // ---------- scheduled task ----------

        static int Schtasks(string args, out string output)
        {
            output = "";
            try
            {
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.Default, StandardErrorEncoding = Encoding.Default
                };
                using (var p = Process.Start(psi))
                {
                    var err = p.StandardError.ReadToEndAsync();
                    output = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(20000)) { try { p.Kill(); } catch (Exception) { } return -1; }
                    output = (output + err.Result).Trim();
                    return p.ExitCode;
                }
            }
            catch (Exception ex) { output = ex.Message; return -1; }
        }

        static bool? taskCache;

        /// <summary>Asks Task Scheduler (about 50 ms). Updates the cached value.</summary>
        public static bool TaskInstalled
        {
            get { string o; bool b = Schtasks("/Query /TN \"" + TaskName + "\"", out o) == 0; taskCache = b; return b; }
        }

        /// <summary>Last known task state (queried once, then kept up to date by install/uninstall).</summary>
        public static bool TaskInstalledCached
        {
            get { if (taskCache == null) { bool b = TaskInstalled; } return taskCache.Value; }
        }

        /// <summary>Creates (or replaces) the logon task. Needs admin rights: run through "Bontot.exe --install-task".</summary>
        public static int InstallTask() { return InstallTask(null); }

        /// <summary><paramref name="expectedUser"/>: the account that asked (passed by the normal-rights dock), so the
        /// task is never created for the account whose password was typed into the UAC prompt.</summary>
        public static int InstallTask(string expectedUser)
        {
            string user = WindowsIdentity.GetCurrent().Name;
            if (expectedUser != null && !string.Equals(expectedUser, user, StringComparison.OrdinalIgnoreCase))
            {
                Program.Log("Admin mode: elevated as " + user + " but requested by " + expectedUser + "; not creating the task");
                return 12;
            }
            string file = Path.Combine(Path.GetTempPath(), "bontot-task-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                File.WriteAllText(file, TaskXml(user, Config.ExePath, "HighestAvailable"), Encoding.Unicode);
                string o;
                int rc = Schtasks("/Create /TN \"" + TaskName + "\" /XML \"" + file + "\" /F", out o);
                if (rc != 0) { Program.Log("schtasks /Create failed (" + rc + "): " + o); return 10; }
                taskCache = true;
                Config.SetRunValue(false);   // the task starts the dock now; a second start would only open settings
                return 0;
            }
            catch (Exception ex) { Program.Log(ex); return 11; }
            finally { try { File.Delete(file); } catch (Exception) { } }
        }

        /// <summary>Task Scheduler definition. Pitfalls handled on purpose: tasks default to "stop after 3 days",
        /// "don't start on battery" and below-normal priority, which would kill or slow a dock on a laptop.</summary>
        internal static string TaskXml(string user, string exe, string runLevel)
        {
            return
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <RegistrationInfo><Author>" + SecurityElement.Escape(user) + "</Author>" +
                "<Description>Starts the Bontot dock with admin rights at sign-in so its shortcuts also work over admin apps.</Description></RegistrationInfo>\r\n" +
                "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + SecurityElement.Escape(user) + "</UserId></LogonTrigger></Triggers>\r\n" +
                "  <Principals><Principal id=\"Author\"><UserId>" + SecurityElement.Escape(user) + "</UserId>" +
                "<LogonType>InteractiveToken</LogonType><RunLevel>" + runLevel + "</RunLevel></Principal></Principals>\r\n" +
                "  <Settings>\r\n" +
                "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
                "    <StartWhenAvailable>false</StartWhenAvailable>\r\n" +
                "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
                "    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>\r\n" +
                "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
                "    <Enabled>true</Enabled>\r\n" +
                "    <Hidden>false</Hidden>\r\n" +
                "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
                "    <WakeToRun>false</WakeToRun>\r\n" +
                "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                "    <Priority>4</Priority>\r\n" +
                "  </Settings>\r\n" +
                "  <Actions Context=\"Author\"><Exec><Command>" + SecurityElement.Escape(exe) + "</Command>" +
                "<WorkingDirectory>" + SecurityElement.Escape(Path.GetDirectoryName(exe)) + "</WorkingDirectory></Exec></Actions>\r\n" +
                "</Task>\r\n";
        }

        /// <summary>Removes the logon task and goes back to the normal Run entry. Needs admin rights.</summary>
        public static int UninstallTask()
        {
            string o;
            int rc = Schtasks("/Delete /TN \"" + TaskName + "\" /F", out o);
            if (rc != 0 && TaskInstalled) { Program.Log("schtasks /Delete failed (" + rc + "): " + o); return 10; }
            taskCache = false;
            Config.SetRunValue(true);
            return 0;
        }

        /// <summary>Starts the logon task now (works without a UAC prompt once the task exists).</summary>
        public static bool RunTask()
        {
            string o;
            int rc = Schtasks("/Run /TN \"" + TaskName + "\"", out o);
            if (rc != 0) Program.Log("schtasks /Run failed (" + rc + "): " + o);
            return rc == 0;
        }

        /// <summary>Runs this exe with admin rights (UAC prompt) and waits. Returns its exit code, or -1223 if the user said no.</summary>
        public const int Cancelled = -1223;   // ERROR_CANCELLED: the user said no to the UAC prompt

        public static int RunElevatedAndWait(string args)
        {
            try
            {
                var psi = new ProcessStartInfo(Config.ExePath, args) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(Config.ExePath) };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return -1;
                    if (!p.WaitForExit(60000)) return -2;
                    return p.ExitCode;
                }
            }
            catch (System.ComponentModel.Win32Exception ex) { if (ex.NativeErrorCode == 1223) return -1223; Program.Log(ex); return -1; }
            catch (Exception ex) { Program.Log(ex); return -1; }
        }

        /// <summary>Restarts the dock after a mode change: a helper waits for this process to end, then starts the
        /// task (admin) or the exe (normal). The helper itself always runs without admin rights.</summary>
        public static bool Relaunch(bool admin)
        {
            string exe = Config.ExePath;
            string args = "--relaunch " + Process.GetCurrentProcess().Id + " " + (admin ? "task" : "normal");
            if (IsElevated) return StartUnelevated(exe, args, Path.GetDirectoryName(exe));
            try
            {
                var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe) };
                using (Process.Start(psi)) { }
                return true;
            }
            catch (Exception ex) { Program.Log(ex); return false; }
        }

        /// <summary>Body of "Bontot.exe --relaunch &lt;pid&gt; task|normal".</summary>
        public static int RelaunchHelper(string pidText, string mode)
        {
            int pid;
            if (int.TryParse(pidText, out pid))
            {
                try { using (var p = Process.GetProcessById(pid)) p.WaitForExit(20000); }
                catch (Exception) { }
            }
            Thread.Sleep(300);   // let the old instance release its mutex and restore the taskbar
            if (mode == "task" && RunTask()) return 0;
            try
            {
                // fall back to a normal start so the dock always comes back
                using (Process.Start(new ProcessStartInfo(Config.ExePath) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(Config.ExePath) })) { }
                return mode == "task" ? 5 : 0;
            }
            catch (Exception ex) { Program.Log(ex); return 6; }
        }

        // ---------- talking to an elevated dock ----------

        /// <summary>Lets normal-rights processes (Bontot.exe --position, Explorer's TaskbarCreated) post these messages to an elevated dock.</summary>
        public static void AllowMessages(IntPtr hwnd, params uint[] msgs)
        {
            if (!IsElevated) return;
            foreach (uint m in msgs)
                if (m != 0 && !ChangeWindowMessageFilterEx(hwnd, m, 1 /* MSGFLT_ALLOW */, IntPtr.Zero))
                    Program.Log("ChangeWindowMessageFilterEx(" + m + ") failed, error " + Marshal.GetLastWin32Error());
        }

        // ---------- starting apps without admin rights ----------

        /// <summary>ShellExecute-style start of a file, folder, URL, shell: path or exe (+ arguments).
        /// From an elevated dock the app gets the desktop user's normal rights, never admin.
        /// Blocks until Windows has taken the request: call it through <see cref="Launcher"/>, not on the UI thread.</summary>
        public static bool Start(string file, string args, string dir)
        {
            if (string.IsNullOrEmpty(file)) return false;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) dir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!IsElevated)
            {
                var psi = new ProcessStartInfo(file) { UseShellExecute = true, WorkingDirectory = dir };
                if (!string.IsNullOrEmpty(args)) psi.Arguments = args;
                using (Process.Start(psi)) { }
                return true;
            }
            // 1. Let Explorer open it, exactly like a click in the Start menu.
            if (DesktopShell.Execute(file, args, dir)) return true;
            // 2. No desktop shell to ask: a helper process with the shell's token.
            //    rundll32's ShellExec_RunDLL only understands real paths (it silently does nothing for
            //    shell:AppsFolder\… items), so everything else goes through explorer.exe.
            bool onDisk = File.Exists(file) || Directory.Exists(file);
            if (onDisk || !string.IsNullOrEmpty(args))
            {
                if (StartUnelevated(Path.Combine(Environment.SystemDirectory, "rundll32.exe"),
                    "shell32.dll,ShellExec_RunDLL " + Quote(file) + (string.IsNullOrEmpty(args) ? "" : " " + args), dir)) return true;
            }
            else if (StartUnelevated(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), Quote(file), dir)) return true;
            throw new InvalidOperationException("Couldn't start it without admin rights (see error.log).");
        }

        static string Quote(string s) { return s.StartsWith("\"") ? s : "\"" + s + "\""; }

        /// <summary>CreateProcessWithTokenW with a copy of the desktop shell's token (the documented way to drop admin rights).</summary>
        public static bool StartUnelevated(string exe, string args, string dir)
        {
            IntPtr proc = IntPtr.Zero, token = IntPtr.Zero, primary = IntPtr.Zero, env = IntPtr.Zero;
            try
            {
                IntPtr shell = GetShellWindow();
                if (shell == IntPtr.Zero) { Program.Log("StartUnelevated: no shell window"); return false; }
                uint pid;
                GetWindowThreadProcessId(shell, out pid);
                proc = OpenProcess(0x0400 /* QUERY_INFORMATION */, false, pid);
                if (proc == IntPtr.Zero || !OpenProcessToken(proc, 0x0002 /* TOKEN_DUPLICATE */, out token))
                { Program.Log("StartUnelevated: open shell token failed, error " + Marshal.GetLastWin32Error()); return false; }
                const uint access = 0x0001 | 0x0002 | 0x0008 | 0x0080 | 0x0100;   // ASSIGN_PRIMARY | DUPLICATE | QUERY | ADJUST_DEFAULT | ADJUST_SESSIONID
                if (!DuplicateTokenEx(token, access, IntPtr.Zero, 2 /* SecurityImpersonation */, 1 /* TokenPrimary */, out primary))
                { Program.Log("StartUnelevated: DuplicateTokenEx failed, error " + Marshal.GetLastWin32Error()); return false; }
                CreateEnvironmentBlock(out env, primary, false);
                var si = new STARTUPINFO { cb = Marshal.SizeOf(typeof(STARTUPINFO)) };
                PROCESS_INFORMATION pi;
                var cmd = new StringBuilder(Quote(exe) + (string.IsNullOrEmpty(args) ? "" : " " + args), 32768);
                if (!CreateProcessWithTokenW(primary, 0, exe, cmd, env != IntPtr.Zero ? 0x400u /* UNICODE_ENVIRONMENT */ : 0u, env, dir, ref si, out pi))
                { Program.Log("StartUnelevated: CreateProcessWithTokenW failed, error " + Marshal.GetLastWin32Error()); return false; }
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                return true;
            }
            catch (Exception ex) { Program.Log(ex); return false; }
            finally
            {
                if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
                if (primary != IntPtr.Zero) CloseHandle(primary);
                if (token != IntPtr.Zero) CloseHandle(token);
                if (proc != IntPtr.Zero) CloseHandle(proc);
            }
        }
    }
}
