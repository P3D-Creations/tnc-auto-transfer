// ============================================================================
// TNCWatcher Setup
//
// Self-contained installer: the program files ride inside this EXE as an
// embedded payload.zip (built by installer\Build-Installer.ps1), so an
// installation never depends on the project folder it was built from.
//
//   Program files   %ProgramFiles%\TNCWatcher     replaced on every update
//   Data            %ProgramData%\TNCWatcher      config, NAS credential, logs
//                                                 - never touched by updates
//
// Usage:
//   TNCWatcher-Setup.exe                 interactive install / upgrade
//   TNCWatcher-Setup.exe /update         unattended upgrade with a progress
//                                        window (used by the tray app)
//   TNCWatcher-Setup.exe /silent         no UI at all; exit code 0 = success
//   TNCWatcher-Setup.exe /uninstall [/purge]   remove (keeps data unless /purge)
//   /import "<folder>"                   also import settings, credential and
//                                        logs from an older project-folder
//                                        install (repeatable). The folder the
//                                        existing service runs from is always
//                                        checked automatically.
//   /testroot "<folder>"                 test mode: install into <folder> as
//                                        the current user; skips service,
//                                        registry, shortcuts and processes
//
// Runs as the invoking user and re-launches itself elevated (one UAC prompt)
// when it needs admin rights.
//
// Build: installer\Build-Installer.cmd (C# compiler that ships with Windows).
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

static class Native
{
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr OpenSCManager(string machine, string database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr OpenService(IntPtr scm, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool ChangeServiceConfig(IntPtr service, uint type, uint start, uint errorControl,
        string binaryPath, string loadOrderGroup, IntPtr tagId, string dependencies,
        string account, string password, string displayName);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool CloseServiceHandle(IntPtr handle);

    public const uint SC_MANAGER_CONNECT = 0x0001;
    public const uint SERVICE_CHANGE_CONFIG = 0x0002;
    public const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
}

enum Mode { Install, Update, Uninstall }

class Options
{
    public Mode Mode = Mode.Install;
    public bool Silent;
    public bool Purge;
    public string TestRoot;
    public readonly List<string> ImportDirs = new List<string>();
    public bool Autostart = true;
    public List<string> RawArgs = new List<string>();

    public static Options Parse(string[] args)
    {
        Options o = new Options();
        o.RawArgs.AddRange(args);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].ToLowerInvariant();
            if (a == "/update") o.Mode = Mode.Update;
            else if (a == "/uninstall") o.Mode = Mode.Uninstall;
            else if (a == "/silent") o.Silent = true;
            else if (a == "/purge") o.Purge = true;
            else if (a == "/noautostart") o.Autostart = false;
            else if (a == "/import" && i + 1 < args.Length) o.ImportDirs.Add(args[++i]);
            else if (a == "/testroot" && i + 1 < args.Length) o.TestRoot = args[++i];
        }
        return o;
    }
}

// ---------------------------------------------------------------------------
// The actual work. Every step logs; nothing here touches UI directly.
// ---------------------------------------------------------------------------
class Installer
{
    public const string ServiceName = "TNCWatcher";
    public const string TaskName = "TNCWatcher-3h-Restart";
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunValue = "TNCWatcherTray";
    public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\TNCWatcher";

    public readonly Options Opt;
    public readonly string InstallDir;
    public readonly string DataDir;
    public readonly bool Test;
    public Action<string> Log = delegate { };

    public Installer(Options opt)
    {
        Opt = opt;
        Test = opt.TestRoot != null;
        if (Test)
        {
            InstallDir = Path.Combine(Path.GetFullPath(opt.TestRoot), "ProgramFiles", "TNCWatcher");
            DataDir = Path.Combine(Path.GetFullPath(opt.TestRoot), "ProgramData", "TNCWatcher");
        }
        else
        {
            InstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "TNCWatcher");
            DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TNCWatcher");
        }
    }

    public string LogDir { get { return Path.Combine(DataDir, "logs"); } }
    public string TrayExe { get { return Path.Combine(InstallDir, "TNCWatcher-Tray.exe"); } }

    // ------------------------------------------------------------ payload info

    public static Stream OpenPayload()
    {
        Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip");
        if (s == null) throw new InvalidOperationException("This setup has no embedded payload - rebuild it with installer\\Build-Installer.cmd.");
        return s;
    }

    public static Dictionary<string, object> PayloadVersion()
    {
        using (Stream s = OpenPayload())
        using (ZipArchive zip = new ZipArchive(s, ZipArchiveMode.Read))
        {
            ZipArchiveEntry e = zip.GetEntry("version.json");
            if (e == null) return new Dictionary<string, object>();
            using (StreamReader r = new StreamReader(e.Open()))
                return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(r.ReadToEnd());
        }
    }

    public static string Str(Dictionary<string, object> d, string key)
    {
        object v;
        return (d != null && d.TryGetValue(key, out v) && v != null) ? v.ToString() : "";
    }

    public string InstalledVersion()
    {
        try
        {
            string f = Path.Combine(InstallDir, "version.json");
            if (!File.Exists(f)) return null;
            return Str(new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(f)), "version");
        }
        catch { return "unknown"; }
    }

    // Folder an existing (pre-installer) service runs from, if any.
    public string LegacyServiceDir()
    {
        if (Test) return null;
        try
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceName + @"\Parameters"))
            {
                if (k == null) return null;
                string dir = k.GetValue("AppDirectory") as string;
                if (string.IsNullOrEmpty(dir)) return null;
                if (string.Equals(dir.TrimEnd('\\'), InstallDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return null;
                return dir;
            }
        }
        catch { return null; }
    }

    // Setup run from <project>\releases\ of a project folder that still holds
    // settings from an older in-place install: offer that folder too.
    string ProjectFolderWithLegacyData()
    {
        try
        {
            string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (!string.Equals(Path.GetFileName(exeDir), "releases", StringComparison.OrdinalIgnoreCase)) return null;
            string project = Path.GetDirectoryName(exeDir);
            if (File.Exists(Path.Combine(project, "TNCWatcher-Config.json")) ||
                File.Exists(Path.Combine(project, "service", "nas-credential.bin")))
                return project;
        }
        catch { }
        return null;
    }

    public List<string> ImportSources()
    {
        List<string> l = new List<string>();
        string legacy = LegacyServiceDir();
        if (legacy != null) l.Add(legacy);
        List<string> wanted = new List<string>(Opt.ImportDirs);
        string project = ProjectFolderWithLegacyData();
        if (project != null) wanted.Add(project);
        foreach (string d in wanted)
        {
            bool dup = false;
            foreach (string e in l) if (string.Equals(e.TrimEnd('\\'), d.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) dup = true;
            if (!dup) l.Add(d);
        }
        return l;
    }

    // ------------------------------------------------------------------ install

    public void RunInstall()
    {
        Dictionary<string, object> ver = PayloadVersion();
        string newVersion = Str(ver, "version");
        string oldVersion = InstalledVersion();
        Log("TNCWatcher " + newVersion + " (" + Str(ver, "commit") + ")" +
            (oldVersion != null ? "  - upgrading from " + oldVersion : "  - new installation"));
        Log("Program files: " + InstallDir);
        Log("Data:          " + DataDir);
        if (!Test && !TncCmdPresent())
            Log("WARNING: TNCcmd.exe was not found. Install TNCremo from Heidenhain - the service cannot transfer anything without it.");

        StopService();
        StopProcesses();
        ExtractPayload();
        CopySelf();
        PrepareDataDir();
        foreach (string src in ImportSources()) ImportLegacy(src);
        ConfigureService();
        RegisterTask();
        RegisterUninstall(newVersion);
        CreateShortcuts();
        SetAutostart();
        StartService(newVersion);
        Log("Done.");
    }

    void StopService()
    {
        if (Test) return;
        ServiceController sc = FindService();
        if (sc == null) { Log("No existing service."); return; }
        using (sc)
        {
            Log("Stopping service (was " + sc.Status + ")...");
            try
            {
                if (sc.Status != ServiceControllerStatus.Stopped && sc.Status != ServiceControllerStatus.StopPending)
                    sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(45));
                Log("  stopped.");
            }
            catch (Exception ex)
            {
                Log("  could not stop cleanly (" + ex.Message + ") - ending its processes.");
                KillServiceProcessTree();
            }
        }
    }

    // Only this service's own wrapper and its children - other services on
    // the PC may use NSSM too.
    void KillServiceProcessTree()
    {
        try
        {
            uint pid = 0;
            using (System.Management.ManagementObjectSearcher q = new System.Management.ManagementObjectSearcher(
                "SELECT ProcessId FROM Win32_Service WHERE Name='" + ServiceName + "'"))
                foreach (System.Management.ManagementObject o in q.Get()) pid = (uint)o["ProcessId"];
            if (pid == 0) return;
            using (System.Management.ManagementObjectSearcher q = new System.Management.ManagementObjectSearcher(
                "SELECT ProcessId FROM Win32_Process WHERE ParentProcessId=" + pid))
                foreach (System.Management.ManagementObject o in q.Get())
                    try { Process.GetProcessById((int)(uint)o["ProcessId"]).Kill(); } catch { }
            try { Process.GetProcessById((int)pid).Kill(); } catch { }
            Thread.Sleep(2000);
        }
        catch (Exception ex) { Log("  could not end the service processes: " + ex.Message); }
    }

    static bool TncCmdPresent()
    {
        foreach (Environment.SpecialFolder f in new Environment.SpecialFolder[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
            foreach (string sub in new string[] { @"HEIDENHAIN\TNCremo\TNCcmd.exe", @"HEIDENHAIN\TNCremoNT\TNCcmd.exe" })
                if (File.Exists(Path.Combine(Environment.GetFolderPath(f), sub))) return true;
        return false;
    }

    void StopProcesses()
    {
        if (Test) return;
        // The tray and the mesh converter hold their EXEs open; the tray is
        // relaunched at the end. The watcher's powershell.exe ends with the service.
        KillByName("TNCWatcher-Tray");
        KillByName("TNCWatcher-StlPrep");
    }

    void KillByName(string name)
    {
        foreach (Process p in Process.GetProcessesByName(name))
        {
            try { p.Kill(); p.WaitForExit(10000); Log("  ended " + name + " (pid " + p.Id + ")"); }
            catch (Exception ex) { Log("  could not end " + name + ": " + ex.Message); }
        }
    }

    void ExtractPayload()
    {
        Log("Installing program files...");
        Directory.CreateDirectory(InstallDir);

        // Files from the previous version that are no longer shipped get
        // removed; anything else in the folder is left alone.
        string manifestPath = Path.Combine(InstallDir, "installed-files.txt");
        HashSet<string> previous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(manifestPath)) foreach (string l in File.ReadAllLines(manifestPath)) if (l.Trim().Length > 0) previous.Add(l.Trim());

        List<string> written = new List<string>();
        using (Stream s = OpenPayload())
        using (ZipArchive zip = new ZipArchive(s, ZipArchiveMode.Read))
        {
            foreach (ZipArchiveEntry e in zip.Entries)
            {
                if (e.FullName.EndsWith("/")) continue;
                string rel = e.FullName.Replace('/', '\\');
                string target = Path.GetFullPath(Path.Combine(InstallDir, rel));
                if (!target.StartsWith(InstallDir + "\\", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Refusing payload entry outside the install folder: " + e.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                string tmp = target + ".new";
                using (Stream src = e.Open())
                using (FileStream dst = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                    src.CopyTo(dst);
                ReplaceWithRetry(tmp, target);
                written.Add(rel);
            }
        }

        foreach (string old in previous)
        {
            if (written.Contains(old) || old.Equals("TNCWatcher-Setup.exe", StringComparison.OrdinalIgnoreCase)) continue;
            try { string p = Path.Combine(InstallDir, old); if (File.Exists(p)) { File.Delete(p); Log("  removed obsolete " + old); } } catch { }
        }
        written.Add("TNCWatcher-Setup.exe");
        File.WriteAllLines(manifestPath, written.ToArray());
        Log("  " + (written.Count - 1) + " files.");
    }

    static void ReplaceWithRetry(string tmp, string target)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (File.Exists(target)) File.Delete(target);
                File.Move(tmp, target);
                return;
            }
            catch (IOException) { if (attempt >= 10) throw; Thread.Sleep(1000); }
            catch (UnauthorizedAccessException) { if (attempt >= 10) throw; Thread.Sleep(1000); }
        }
    }

    void CopySelf()
    {
        // Kept for repair/uninstall from Apps & Features.
        string self = Assembly.GetExecutingAssembly().Location;
        string dest = Path.Combine(InstallDir, "TNCWatcher-Setup.exe");
        if (string.Equals(Path.GetFullPath(self), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase)) return;
        string tmp = dest + ".new";
        File.Copy(self, tmp, true);
        ReplaceWithRetry(tmp, dest);
    }

    void PrepareDataDir()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(LogDir);
        if (Test) return;
        // SYSTEM/Admins full, Users read: the tray (normal user) reads the
        // config and logs; only the elevated helpers write here.
        DirectorySecurity ds = new DirectorySecurity();
        ds.SetAccessRuleProtection(true, false);
        InheritanceFlags inh = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inh, PropagationFlags.None, AccessControlType.Allow));
        ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inh, PropagationFlags.None, AccessControlType.Allow));
        ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, inh, PropagationFlags.None, AccessControlType.Allow));
        Directory.SetAccessControl(DataDir, ds);
        string cred = Path.Combine(DataDir, "nas-credential.bin");
        if (File.Exists(cred)) LockCredential(cred);
    }

    static void LockCredential(string path)
    {
        FileSecurity fs = new FileSecurity();
        fs.SetAccessRuleProtection(true, false);
        fs.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        fs.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        File.SetAccessControl(path, fs);
    }

    // Brings settings, credential and log history over from an older
    // project-folder install. Never overwrites what the data folder already has.
    public void ImportLegacy(string src)
    {
        if (!Directory.Exists(src)) { Log("Import source not found (skipped): " + src); return; }
        Log("Importing from " + src);

        string cfg = Path.Combine(src, "TNCWatcher-Config.json");
        string cfgDst = Path.Combine(DataDir, "TNCWatcher-Config.json");
        if (File.Exists(cfg))
        {
            if (File.Exists(cfgDst)) Log("  settings: kept the existing " + cfgDst);
            else { File.Copy(cfg, cfgDst); Log("  settings imported"); }
        }

        string credDst = Path.Combine(DataDir, "nas-credential.bin");
        foreach (string c in new string[] { Path.Combine(src, "service", "nas-credential.bin"), Path.Combine(src, "nas-credential.bin") })
        {
            if (!File.Exists(c)) continue;
            if (File.Exists(credDst)) { Log("  NAS credential: kept the existing one"); break; }
            File.Copy(c, credDst);
            if (!Test) LockCredential(credDst);
            Log("  NAS credential imported (machine-bound, still encrypted)");
            break;
        }

        string legacyLogs = Path.Combine(LogDir, "legacy");
        string mainLog = Path.Combine(src, "TNCcmd-Watcher.log");
        string mainDst = Path.Combine(LogDir, "TNCcmd-Watcher.log");
        if (File.Exists(mainLog))
        {
            if (!File.Exists(mainDst)) { File.Copy(mainLog, mainDst); Log("  current log imported"); }
            else CopyUnique(mainLog, legacyLogs);
        }
        // Rotated copies (.log.old) and sync-tool conflict copies of either log.
        List<string> extra = new List<string>();
        foreach (string f in Glob(src, "TNCcmd-Watcher*.log*"))
            if (!string.Equals(Path.GetFileName(f), "TNCcmd-Watcher.log", StringComparison.OrdinalIgnoreCase)) extra.Add(f);
        extra.AddRange(Glob(Path.Combine(src, "service"), "service-console*.log"));
        foreach (string f in extra) CopyUnique(f, legacyLogs);
        if (extra.Count > 0) Log("  " + extra.Count + " older log file(s) -> " + legacyLogs);
    }

    static IEnumerable<string> Glob(string dir, string pattern)
    {
        try { if (Directory.Exists(dir)) return Directory.GetFiles(dir, pattern); } catch { }
        return new string[0];
    }

    void CopyUnique(string file, string destDir)
    {
        try
        {
            Directory.CreateDirectory(destDir);
            string dst = Path.Combine(destDir, Path.GetFileName(file));
            if (File.Exists(dst))
            {
                if (new FileInfo(dst).Length == new FileInfo(file).Length) return;   // same file already copied
                dst = Path.Combine(destDir, Path.GetFileNameWithoutExtension(file) + "-" + DateTime.Now.ToString("yyyyMMddHHmmss") + Path.GetExtension(file));
            }
            File.Copy(file, dst);
        }
        catch (Exception ex) { Log("  could not copy " + file + ": " + ex.Message); }
    }

    // ------------------------------------------------------------------ service

    static ServiceController FindService()
    {
        foreach (ServiceController s in ServiceController.GetServices())
            if (string.Equals(s.ServiceName, ServiceName, StringComparison.OrdinalIgnoreCase)) return s;
        return null;
    }

    void ConfigureService()
    {
        if (Test) return;
        string nssm = Path.Combine(InstallDir, "nssm.exe");
        string ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
        string script = Path.Combine(InstallDir, "TNCcmd-FolderWatcher.ps1");
        string consoleLog = Path.Combine(LogDir, "service-console.log");

        ServiceController existing = FindService();
        if (existing == null)
        {
            Log("Creating the TNCWatcher service...");
            Run(nssm, "install " + ServiceName + " \"" + ps + "\"");
        }
        else
        {
            existing.Dispose();
            // Re-point the existing service at the installed nssm.exe. Done in
            // place (not remove + install) so a custom service account and its
            // password survive.
            Log("Pointing the existing service at " + InstallDir + "...");
            IntPtr scm = Native.OpenSCManager(null, null, Native.SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) throw new InvalidOperationException("OpenSCManager failed: " + Marshal.GetLastWin32Error());
            try
            {
                IntPtr svc = Native.OpenService(scm, ServiceName, Native.SERVICE_CHANGE_CONFIG);
                if (svc == IntPtr.Zero) throw new InvalidOperationException("OpenService failed: " + Marshal.GetLastWin32Error());
                try
                {
                    if (!Native.ChangeServiceConfig(svc, Native.SERVICE_NO_CHANGE, Native.SERVICE_NO_CHANGE, Native.SERVICE_NO_CHANGE,
                            "\"" + nssm + "\"", null, IntPtr.Zero, null, null, null, null))
                        throw new InvalidOperationException("ChangeServiceConfig failed: " + Marshal.GetLastWin32Error());
                }
                finally { Native.CloseServiceHandle(svc); }
            }
            finally { Native.CloseServiceHandle(scm); }
        }

        // Paths go straight into NSSM's registry parameters: passing quoted
        // paths with spaces through command lines is where things broke before.
        using (RegistryKey k = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceName + @"\Parameters"))
        {
            k.SetValue("Application", ps, RegistryValueKind.ExpandString);
            k.SetValue("AppParameters", "-NoProfile -NoLogo -ExecutionPolicy Bypass -File \"" + script + "\"", RegistryValueKind.ExpandString);
            k.SetValue("AppDirectory", InstallDir, RegistryValueKind.ExpandString);
            k.SetValue("AppStdout", consoleLog, RegistryValueKind.ExpandString);
            k.SetValue("AppStderr", consoleLog, RegistryValueKind.ExpandString);
        }
        Run(nssm, "set " + ServiceName + " DisplayName \"TNCcmd Folder Watcher\"");
        Run(nssm, "set " + ServiceName + " Description \"Auto-transfers NC programs from the watch folder to the Heidenhain CNC via TNCcmd. Logs: " + LogDir + "\"");
        Run(nssm, "set " + ServiceName + " Start SERVICE_DELAYED_AUTO_START");
        Run(nssm, "set " + ServiceName + " AppStdoutCreationDisposition 4");
        Run(nssm, "set " + ServiceName + " AppStderrCreationDisposition 4");
        Run(nssm, "set " + ServiceName + " AppRotateFiles 1");
        Run(nssm, "set " + ServiceName + " AppRotateOnline 1");
        Run(nssm, "set " + ServiceName + " AppRotateBytes 10485760");
        Run(nssm, "set " + ServiceName + " AppExit Default Restart");
        Run(nssm, "set " + ServiceName + " AppRestartDelay 10000");
        Run(nssm, "set " + ServiceName + " AppThrottle 15000");
        Run(nssm, "set " + ServiceName + " AppStopMethodConsole 5000");
        Log("  service configured.");
    }

    void RegisterTask()
    {
        if (Test) return;
        Log("Scheduling the 3-hour restart safety net...");
        Run("schtasks.exe", "/Create /F /TN " + TaskName + " /XML \"" + Path.Combine(InstallDir, "TNCWatcher-3h-Restart.xml") + "\"");
    }

    void StartService(string version)
    {
        if (Test) return;
        Log("Starting the service...");
        using (ServiceController sc = new ServiceController(ServiceName))
        {
            sc.Start();
            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
        }
        // Confirm it is really THIS version that came up, from its own banner.
        string log = Path.Combine(LogDir, "TNCcmd-Watcher.log");
        string want = "Folder Watcher v" + version;
        for (int i = 0; i < 40; i++)
        {
            Thread.Sleep(500);
            string tail = Tail(log, 8192);
            int at = tail.LastIndexOf("Folder Watcher v", StringComparison.Ordinal);
            if (at >= 0 && tail.IndexOf(want, at, StringComparison.Ordinal) == at)
            {
                Log("  running - the log shows \"" + want + "\".");
                return;
            }
        }
        Log("  service is running, but its startup banner did not appear in the log within 20 s - check the live log.");
    }

    static string Tail(string path, int bytes)
    {
        try
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long start = Math.Max(0, fs.Length - bytes);
                fs.Seek(start, SeekOrigin.Begin);
                return new StreamReader(fs, Encoding.Default).ReadToEnd();
            }
        }
        catch { return ""; }
    }

    // --------------------------------------------------------- windows glue

    void RegisterUninstall(string version)
    {
        if (Test) return;
        using (RegistryKey k = Registry.LocalMachine.CreateSubKey(UninstallKey))
        {
            string setup = Path.Combine(InstallDir, "TNCWatcher-Setup.exe");
            k.SetValue("DisplayName", "TNCWatcher - Heidenhain NC auto-transfer");
            k.SetValue("DisplayVersion", version);
            k.SetValue("Publisher", "P3D Creations");
            k.SetValue("InstallLocation", InstallDir);
            k.SetValue("DisplayIcon", TrayExe);
            k.SetValue("UninstallString", "\"" + setup + "\" /uninstall");
            k.SetValue("QuietUninstallString", "\"" + setup + "\" /uninstall /silent");
            k.SetValue("ModifyPath", "\"" + setup + "\"");
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            long kb = 0;
            foreach (string f in Directory.GetFiles(InstallDir, "*", SearchOption.AllDirectories)) kb += new FileInfo(f).Length / 1024;
            k.SetValue("EstimatedSize", (int)kb, RegistryValueKind.DWord);
        }
    }

    string ShortcutDir
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "TNCWatcher"); }
    }

    void CreateShortcuts()
    {
        if (Test) return;
        try
        {
            Directory.CreateDirectory(ShortcutDir);
            Shortcut("TNCWatcher Monitor", TrayExe, "", "Tray status monitor");
            Shortcut("TNCWatcher Settings", TrayExe, "--settings", "Watch folder, machine, NAS credential, update source");
            Shortcut("TNCWatcher Live Log", Path.Combine(InstallDir, "TNCWatcher-Console.cmd"), "", "Live view of the watcher log");
            Shortcut("Uninstall TNCWatcher", Path.Combine(InstallDir, "TNCWatcher-Setup.exe"), "/uninstall", "Remove TNCWatcher (settings and logs are kept)");
            Log("Start Menu shortcuts created.");
        }
        catch (Exception ex) { Log("Could not create Start Menu shortcuts: " + ex.Message); }
    }

    void Shortcut(string name, string target, string args, string description)
    {
        Type t = Type.GetTypeFromProgID("WScript.Shell");
        object shell = Activator.CreateInstance(t);
        try
        {
            object lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { Path.Combine(ShortcutDir, name + ".lnk") });
            try
            {
                Type lt = lnk.GetType();
                lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { target });
                lt.InvokeMember("Arguments", BindingFlags.SetProperty, null, lnk, new object[] { args });
                lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { InstallDir });
                lt.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { description });
                lt.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { TrayExe + ",0" });
                lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
            }
            finally { Marshal.FinalReleaseComObject(lnk); }
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }

    // Per-user autostart for whoever ran setup. Also repoints an entry left
    // aimed at an old project folder. Other users get it the first time they
    // start the monitor (it registers itself).
    void SetAutostart()
    {
        if (Test) return;
        try
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                string want = "\"" + TrayExe + "\"";
                object cur = k.GetValue(RunValue);
                if (Opt.Mode == Mode.Update)
                {
                    if (cur != null && !string.Equals(cur.ToString(), want, StringComparison.OrdinalIgnoreCase)) k.SetValue(RunValue, want);
                }
                else if (Opt.Autostart) k.SetValue(RunValue, want);
                else if (cur != null) k.DeleteValue(RunValue, false);
            }
        }
        catch (Exception ex) { Log("Could not set the monitor autostart: " + ex.Message); }
    }

    // Start the tray as the signed-in user, not elevated: explorer.exe opens
    // it with the desktop's own (non-admin) token.
    public void LaunchTray()
    {
        if (Test || !File.Exists(TrayExe)) return;
        try { Process.Start("explorer.exe", "\"" + TrayExe + "\""); } catch { }
    }

    // ---------------------------------------------------------------- uninstall

    public void RunUninstall()
    {
        Log("Removing TNCWatcher from " + InstallDir);
        if (!Test)
        {
            StopService();
            string nssm = Path.Combine(InstallDir, "nssm.exe");
            if (FindService() != null)
            {
                if (File.Exists(nssm)) Run(nssm, "remove " + ServiceName + " confirm");
                else Run("sc.exe", "delete " + ServiceName);
            }
            Run("schtasks.exe", "/Delete /F /TN " + TaskName);
            StopProcesses();
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    object cur = (k != null) ? k.GetValue(RunValue) : null;
                    if (cur != null && cur.ToString().IndexOf(InstallDir, StringComparison.OrdinalIgnoreCase) >= 0) k.DeleteValue(RunValue, false);
                }
            }
            catch { }
            try { if (Directory.Exists(ShortcutDir)) Directory.Delete(ShortcutDir, true); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false); } catch { }
        }

        DeleteTree(InstallDir);
        if (Opt.Purge)
        {
            DeleteTree(DataDir);
            Log("Settings, NAS credential and logs removed.");
        }
        else Log("Settings, NAS credential and logs were kept in " + DataDir + " (use /purge to remove them).");
        Log("Done.");
    }

    void DeleteTree(string dir)
    {
        if (!Directory.Exists(dir)) return;
        for (int attempt = 1; attempt <= 10; attempt++)
        {
            try { Directory.Delete(dir, true); return; }
            catch { Thread.Sleep(1000); }
        }
        Log("Could not fully delete " + dir + " - remove what is left by hand.");
    }

    // ----------------------------------------------------------------- helpers

    void Run(string exe, string args)
    {
        ProcessStartInfo psi = new ProcessStartInfo(exe, args);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        using (Process p = Process.Start(psi))
        {
            // Read both streams asynchronously: reading one to the end before
            // waiting can deadlock when the other fills its pipe.
            StringBuilder outText = new StringBuilder();
            p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (outText) outText.AppendLine(e.Data); };
            p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (outText) outText.AppendLine(e.Data); };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(60000)) { try { p.Kill(); } catch { } Log("  " + Path.GetFileName(exe) + " timed out"); return; }
            p.WaitForExit();
            if (p.ExitCode != 0)
            {
                string msg = outText.ToString().Replace("\0", "").Trim();
                Log("  " + Path.GetFileName(exe) + " " + args.Split(' ')[0] + " exited " + p.ExitCode + (msg.Length > 0 ? ": " + msg : ""));
            }
        }
    }
}

// ---------------------------------------------------------------------------
// Progress window (all interactive modes)
// ---------------------------------------------------------------------------
class SetupForm : Form
{
    readonly Installer inst;
    readonly TextBox logBox;
    readonly Button btnGo, btnCancel, btnAdd;
    readonly CheckBox cbAuto;
    readonly ListBox lbImport;
    public bool Succeeded;

    public SetupForm(Installer inst)
    {
        this.inst = inst;
        Dictionary<string, object> ver = Installer.PayloadVersion();
        string version = Installer.Str(ver, "version");
        string oldVersion = inst.InstalledVersion();

        Text = "TNCWatcher Setup";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9F);
        ClientSize = new Size(600, inst.Opt.Mode == Mode.Install ? 520 : 330);

        Label head = new Label();
        head.Font = new Font("Segoe UI", 12F, FontStyle.Bold);
        head.SetBounds(14, 12, 570, 26);
        head.Text = (inst.Opt.Mode == Mode.Uninstall) ? "Uninstall TNCWatcher"
                  : (inst.Opt.Mode == Mode.Update ? "Updating TNCWatcher to v" + version : "TNCWatcher v" + version + "  (" + Installer.Str(ver, "commit") + ")");
        Controls.Add(head);

        int y = 44;
        if (inst.Opt.Mode == Mode.Install)
        {
            Label info = new Label();
            info.SetBounds(14, y, 570, 64);
            info.Text = "Program files:  " + inst.InstallDir + "\n" +
                        "Settings, NAS credential and logs:  " + inst.DataDir + "\n" +
                        (oldVersion != null ? "Upgrading the installed v" + oldVersion + " - settings and logs are kept."
                                            : "New installation.");
            Controls.Add(info);
            y += 70;

            Label li = new Label();
            li.SetBounds(14, y, 570, 18);
            li.Text = "Import settings, credential and log history from older project-folder installs:";
            Controls.Add(li);
            y += 20;
            lbImport = new ListBox();
            lbImport.SetBounds(14, y, 470, 64);
            foreach (string s in inst.ImportSources()) lbImport.Items.Add(s);
            Controls.Add(lbImport);
            btnAdd = new Button();
            btnAdd.Text = "Add folder...";
            btnAdd.SetBounds(492, y, 94, 26);
            btnAdd.Click += delegate
            {
                using (FolderBrowserDialog d = new FolderBrowserDialog())
                {
                    d.Description = "Folder of an older TNCWatcher install (contains TNCWatcher-Config.json and/or TNCcmd-Watcher.log)";
                    if (d.ShowDialog(this) == DialogResult.OK && !lbImport.Items.Contains(d.SelectedPath))
                    {
                        lbImport.Items.Add(d.SelectedPath);
                        inst.Opt.ImportDirs.Add(d.SelectedPath);
                    }
                }
            };
            Controls.Add(btnAdd);
            y += 72;

            cbAuto = new CheckBox();
            cbAuto.Text = "Start the tray monitor when I sign in";
            cbAuto.Checked = inst.Opt.Autostart;
            cbAuto.SetBounds(14, y, 400, 22);
            Controls.Add(cbAuto);
            y += 28;
        }

        logBox = new TextBox();
        logBox.Multiline = true;
        logBox.ReadOnly = true;
        logBox.ScrollBars = ScrollBars.Vertical;
        logBox.Font = new Font("Consolas", 8.5F);
        logBox.SetBounds(14, y, 572, ClientSize.Height - y - 52);
        Controls.Add(logBox);

        btnGo = new Button();
        btnGo.SetBounds(380, ClientSize.Height - 40, 100, 28);
        btnGo.Text = (inst.Opt.Mode == Mode.Uninstall) ? "Uninstall" : (oldVersion != null ? "Upgrade" : "Install");
        btnGo.Click += delegate { Start(); };
        Controls.Add(btnGo);

        btnCancel = new Button();
        btnCancel.SetBounds(486, ClientSize.Height - 40, 100, 28);
        btnCancel.Text = "Cancel";
        btnCancel.Click += delegate { Close(); };
        Controls.Add(btnCancel);

        inst.Log = AppendLog;
        // Update and uninstall were already confirmed (by the tray / the
        // confirmation box) - just run.
        if (inst.Opt.Mode != Mode.Install) Shown += delegate { Start(); };
    }

    void AppendLog(string line)
    {
        Program.FileLog(inst, line);
        ShowLine(line);
    }

    void ShowLine(string line)
    {
        if (InvokeRequired) { BeginInvoke((Action<string>)ShowLine, line); return; }
        logBox.AppendText(line + Environment.NewLine);
    }

    void Start()
    {
        btnGo.Enabled = false;
        btnCancel.Enabled = false;
        if (btnAdd != null) btnAdd.Enabled = false;
        if (cbAuto != null) { cbAuto.Enabled = false; inst.Opt.Autostart = cbAuto.Checked; }

        Thread t = new Thread(delegate()
        {
            bool ok = false;
            try
            {
                if (inst.Opt.Mode == Mode.Uninstall) inst.RunUninstall();
                else inst.RunInstall();
                ok = true;
            }
            catch (Exception ex)
            {
                AppendLog("FAILED: " + ex.Message);
            }
            BeginInvoke((Action)delegate { Finish(ok); });
        });
        t.IsBackground = true;
        t.Start();
    }

    void Finish(bool ok)
    {
        Succeeded = ok;
        btnCancel.Text = "Close";
        btnCancel.Enabled = true;
        if (ok && inst.Opt.Mode != Mode.Uninstall) inst.LaunchTray();
        if (ok && inst.Opt.Mode == Mode.Update)
        {
            // Unattended update: leave the summary up briefly, then go away.
            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
            t.Interval = 5000;
            t.Tick += delegate { t.Stop(); Close(); };
            t.Start();
        }
        if (!ok && inst.Opt.Mode == Mode.Update) inst.LaunchTray();   // keep a monitor running even if the update failed
    }
}

// ---------------------------------------------------------------------------
static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        Options opt = Options.Parse(args);

        bool isAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        if (!isAdmin && opt.TestRoot == null)
            return Elevate(opt);

        // Uninstalling deletes the folder this EXE may be running from, so
        // continue from a temporary copy.
        if (opt.Mode == Mode.Uninstall && opt.TestRoot == null)
        {
            string self = Assembly.GetExecutingAssembly().Location;
            string installDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "TNCWatcher");
            if (self.StartsWith(installDir + "\\", StringComparison.OrdinalIgnoreCase))
            {
                string tmp = Path.Combine(Path.GetTempPath(), "TNCWatcher-Uninstall-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".exe");
                File.Copy(self, tmp, true);
                ProcessStartInfo psi = new ProcessStartInfo(tmp, Join(args));
                psi.UseShellExecute = false;
                Process.Start(psi);
                return 0;
            }
        }

        Installer inst = new Installer(opt);

        if (opt.Silent)
        {
            inst.Log = delegate(string line) { FileLog(inst, line); Console.WriteLine(line); };
            try
            {
                if (opt.Mode == Mode.Uninstall) inst.RunUninstall();
                else inst.RunInstall();
                if (opt.Mode == Mode.Update) inst.LaunchTray();
                return 0;
            }
            catch (Exception ex)
            {
                inst.Log("FAILED: " + ex.Message);
                if (opt.Mode == Mode.Update) inst.LaunchTray();
                return 1;
            }
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (opt.Mode == Mode.Uninstall)
        {
            DialogResult r = MessageBox.Show("Remove TNCWatcher (service, tray monitor and program files)?\n\n" +
                "Settings, the NAS credential and logs in " + inst.DataDir + " are kept.",
                "Uninstall TNCWatcher", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if (r != DialogResult.OK) return 1;
        }
        SetupForm f = new SetupForm(inst);
        Application.Run(f);
        return f.Succeeded ? 0 : 1;
    }

    static int Elevate(Options opt)
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, Join(opt.RawArgs.ToArray()));
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            using (Process p = Process.Start(psi))
            {
                p.WaitForExit();
                return p.ExitCode;
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Admin prompt declined. An update was started by the tray, which
            // has already closed itself - bring it back.
            if (opt.Mode == Mode.Update)
            {
                string tray = Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "TNCWatcher"), "TNCWatcher-Tray.exe");
                try { if (File.Exists(tray)) Process.Start(tray); } catch { }
            }
            if (!opt.Silent)
                MessageBox.Show("TNCWatcher Setup needs administrator rights to install the service.", "TNCWatcher Setup",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1223;
        }
    }

    static string Join(string[] args)
    {
        StringBuilder sb = new StringBuilder();
        foreach (string a in args)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append('"').Append(a.Replace("\"", "\\\"")).Append('"');
        }
        return sb.ToString();
    }

    static readonly object fileLogLock = new object();

    public static void FileLog(Installer inst, string line)
    {
        try
        {
            lock (fileLogLock)
            {
                Directory.CreateDirectory(inst.LogDir);
                File.AppendAllText(Path.Combine(inst.LogDir, "setup.log"),
                    "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + line + Environment.NewLine);
            }
        }
        catch { }
    }
}
