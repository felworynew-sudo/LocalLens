using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

[assembly: AssemblyTitle("Установка и удаление LocalLens")]
[assembly: AssemblyProduct("LocalLens")]
[assembly: AssemblyDescription("Установка LocalLens для текущего пользователя Windows")]

internal static class Setup
{
    const int OK = 0;
    const int E_USAGE = 1;
    const int E_CANCELLED = 2;
    const int E_UNSAFE = 3;
    const int E_PAYLOAD = 4;
    const int E_CONFLICT = 5;
    const int E_INSTALL = 6;
    const int E_SPAWN = 7;
    const int E_UNINSTALL = 8;
    const int E_FATAL = 9;
    const string Title = "LocalLens";

    sealed class Entry
    {
        public string Rel;
        public string[] Parts;
        public string Hash;
    }

    sealed class Manifest
    {
        public readonly List<Entry> Entries = new List<Entry>();
        public readonly Dictionary<string, Entry> Map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Dirs = new List<string>();
        public Entry Main;

        public bool TryGet(string rel, out Entry entry)
        {
            return Map.TryGetValue(rel, out entry);
        }
    }

    sealed class Paths
    {
        public string LocalAppData;
        public string ProgramsRoot;
        public string AppsRoot;
        public string InstallDir;
        public string ShortcutPath;
        public string HelperPath;
        public string MainExePath;
    }

    sealed class FileOp
    {
        public string Dest;
        public string Backup;
        public bool IsNew;
    }

    sealed class Txn
    {
        public readonly List<FileOp> Files = new List<FileOp>();
        public readonly List<string> CreatedDirs = new List<string>();
        public bool ShortcutChanged;
        public bool ShortcutExisted;
        public string ShortcutBackup;
        public string ShortcutPath;
    }

    enum Kind
    {
        Missing,
        File,
        Directory,
        Unsafe
    }

    enum ShortcutKind
    {
        Missing,
        Ours,
        Foreign,
        Unsafe
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception)
        {
            ShowError(E_FATAL);
            return E_FATAL;
        }
    }

    static int Run(string[] args)
    {
        string exePath;
        try
        {
            exePath = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
        }
        catch (Exception)
        {
            return Fail(E_UNSAFE);
        }

        Paths p;
        if (!TryBuildPaths(out p)) return Fail(E_UNSAFE);

        Manifest m = LoadEmbeddedManifest(Assembly.GetExecutingAssembly());
        if (m == null) return Fail(E_UNSAFE);

        p.MainExePath = Path.Combine(p.InstallDir, m.Main.Rel);
        bool self = SamePath(exePath, p.HelperPath);

        if (args.Length == 2 && args[0] == "--finish-remove")
        {
            int pid;
            if (!int.TryParse(args[1], out pid) || pid <= 0 || !IsFinishHelperPath(exePath)) return E_USAGE;
            return FinishRemove(pid, m, p, exePath);
        }

        if (args.Length == 0)
        {
            if (self) return UninstallFlow(m, p, exePath, true);
            return InstallFlow(m, p, exePath);
        }

        if (args.Length == 1 && args[0] == "--remove")
        {
            return UninstallFlow(m, p, exePath, self);
        }

        return Fail(E_USAGE);
    }

    static bool TryBuildPaths(out Paths p)
    {
        p = new Paths();
        string la, pr;

#if FIXTURE
        string root = Environment.GetEnvironmentVariable("LOCAL_LENS_FIXTURE");
        if (string.IsNullOrEmpty(root) || !Path.IsPathRooted(root)) return false;
        try
        {
            root = Path.GetFullPath(root);
        }
        catch (Exception)
        {
            return false;
        }
        la = root;
        pr = root;
#else
        try
        {
            la = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            pr = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            if (string.IsNullOrEmpty(la) || string.IsNullOrEmpty(pr) || !Path.IsPathRooted(la) || !Path.IsPathRooted(pr)) return false;
            la = Path.GetFullPath(la);
            pr = Path.GetFullPath(pr);
        }
        catch (Exception)
        {
            return false;
        }
#endif

        if (!IsRealDirectory(la) || !IsRealDirectory(pr)) return false;

        p.LocalAppData = la;
        p.ProgramsRoot = pr;
        p.AppsRoot = Path.Combine(la, "Programs");
        p.InstallDir = Path.Combine(p.AppsRoot, "LocalLens");
        p.ShortcutPath = Path.Combine(pr, "LocalLens.lnk");
        p.HelperPath = Path.Combine(p.InstallDir, "LocalLensSetup.exe");
        return true;
    }

    static int InstallFlow(Manifest m, Paths p, string exePath)
    {
        string sourceRoot;
        try
        {
            sourceRoot = Path.GetDirectoryName(exePath);
        }
        catch (Exception)
        {
            return Fail(E_UNSAFE);
        }

        if (string.IsNullOrEmpty(sourceRoot) || !IsRealDirectory(sourceRoot)) return Fail(E_UNSAFE);
        string exeName = Path.GetFileName(exePath);
        if (Probe(sourceRoot, exeName) != Kind.File) return Fail(E_UNSAFE);

        if (!AskYesNo(InstallConfirmText(p), "Установка LocalLens", false)) return E_CANCELLED;

        Manifest prior;
        int pre = PreflightInstall(m, p, out prior);
        if (pre != OK) return Fail(pre);

        string workRoot;
        bool createdAppsRoot;
        int staged = StageAll(m, p, exePath, sourceRoot, prior, out workRoot, out createdAppsRoot);
        if (staged != OK)
        {
            CleanupWork(workRoot, m, false);
            RemoveAppsRootIfCreated(p, createdAppsRoot);
            return Fail(staged);
        }

        Txn tx = new Txn();
        bool applied = false;
        try
        {
            ApplyInstall(m, p, exePath, workRoot, prior, tx);
            applied = true;
        }
        catch (Exception)
        {
            applied = false;
        }

        if (!applied)
        {
            Rollback(tx);
            CleanupWork(workRoot, m, true);
            RemoveAppsRootIfCreated(p, createdAppsRoot);
            return Fail(E_INSTALL);
        }

        CleanupWork(workRoot, m, false);

#if !FIXTURE
        if (AskYesNo("LocalLens установлен.\r\n\r\nЗапустить LocalLens сейчас?", "Установка завершена", true))
        {
            if (!LaunchInstalled(p))
            {
                ShowInfo("LocalLens установлен, но запустить его автоматически не удалось.\r\n\r\nЗапустите ярлык LocalLens вручную.", "Установка завершена");
            }
        }
#endif
        return OK;
    }

    static int PreflightInstall(Manifest m, Paths p, out Manifest prior)
    {
        prior = null;

        Kind ak = Probe(p.LocalAppData, "Programs");
        if (ak == Kind.Unsafe || ak == Kind.File) return E_UNSAFE;

        if (ak == Kind.Directory)
        {
            Kind ik = Probe(p.AppsRoot, "LocalLens");
            if (ik == Kind.Unsafe || ik == Kind.File) return E_UNSAFE;

            if (ik == Kind.Directory)
            {
                string[] entries;
                try
                {
                    entries = Directory.GetFileSystemEntries(p.InstallDir);
                }
                catch (Exception)
                {
                    return E_INSTALL;
                }

                if (entries.Length > 0)
                {
                    Kind hk = Probe(p.InstallDir, "LocalLensSetup.exe");
                    if (hk != Kind.File) return E_UNSAFE;

                    prior = LoadManifestFromFile(p.HelperPath);
                    if (prior == null) return E_UNSAFE;

                    foreach (Entry e in prior.Entries)
                    {
                        Kind k = Probe(p.InstallDir, e.Rel);
                        if (k == Kind.Unsafe) return E_UNSAFE;
                        if (k != Kind.File) return E_CONFLICT;
                        string h = HashFile(Path.Combine(p.InstallDir, e.Rel));
                        if (h == null) return E_INSTALL;
                        if (!string.Equals(h, e.Hash, StringComparison.Ordinal)) return E_CONFLICT;
                    }
                }
            }
        }

        foreach (Entry e in m.Entries)
        {
            Kind k = Probe(p.InstallDir, e.Rel);
            if (k == Kind.Unsafe) return E_UNSAFE;
            if (k == Kind.Directory) return E_CONFLICT;
            if (k == Kind.File)
            {
                Entry pe;
                if (prior == null || !prior.TryGet(e.Rel, out pe))
                {
                    return E_CONFLICT;
                }
            }
        }

        Kind hk2 = Probe(p.InstallDir, "LocalLensSetup.exe");
        if (hk2 == Kind.Unsafe || hk2 == Kind.Directory) return E_CONFLICT;

        ShortcutKind sk = CheckShortcut(p.ProgramsRoot, p.ShortcutPath, p.MainExePath);
        if (sk == ShortcutKind.Unsafe) return E_UNSAFE;
        if (sk == ShortcutKind.Foreign) return E_CONFLICT;

        return OK;
    }

    static int StageAll(Manifest m, Paths p, string exePath, string sourceRoot, Manifest prior, out string workRoot, out bool createdAppsRoot)
    {
        workRoot = null;
        createdAppsRoot = false;

        // Validate the small documentation files before copying any weights.
        List<Entry> ordered = new List<Entry>(m.Entries);
        ordered.Sort(delegate(Entry a, Entry b) { return a.Parts.Length.CompareTo(b.Parts.Length); });
        foreach (Entry e in ordered)
        {
            Kind k = Probe(sourceRoot, e.Rel);
            if (k == Kind.Unsafe) return E_UNSAFE;
            if (k != Kind.File) return E_PAYLOAD;
        }

        string exeHash = HashFile(exePath);
        if (exeHash == null) return E_INSTALL;

        Kind ak = Probe(p.LocalAppData, "Programs");
        if (ak == Kind.Unsafe || ak == Kind.File) return E_UNSAFE;

        if (ak == Kind.Missing)
        {
            try
            {
                Directory.CreateDirectory(p.AppsRoot);
                createdAppsRoot = true;
            }
            catch (Exception)
            {
                return E_INSTALL;
            }
        }
        else if (!IsRealDirectory(p.AppsRoot))
        {
            return E_UNSAFE;
        }

        for (int attempt = 0; attempt < 8 && workRoot == null; attempt++)
        {
            // Keep the full random suffix, but leave room under MAX_PATH
            // for the long library names in the local inference runtime.
            string cand = Path.Combine(p.AppsRoot, ".ll-" + Guid.NewGuid().ToString("N"));
            FileAttributes a;
            bool ex;
            if (!TryGetAttributes(cand, out a, out ex)) return E_UNSAFE;
            if (ex) continue;
            try
            {
                Directory.CreateDirectory(cand);
            }
            catch (Exception)
            {
                return E_INSTALL;
            }
            workRoot = cand;
        }

        if (workRoot == null) return E_INSTALL;

        string payloadRoot = Path.Combine(workRoot, "p");
        string helperStage = Path.Combine(workRoot, "helper", "LocalLensSetup.exe");
        try
        {
            Directory.CreateDirectory(payloadRoot);
            foreach (Entry e in ordered)
            {
                string src = Path.Combine(sourceRoot, e.Rel);
                Entry old;
                if (prior != null && prior.TryGet(e.Rel, out old) && old.Hash == e.Hash)
                {
                    if (HashFile(src) != e.Hash) return E_PAYLOAD;
                    continue;
                }
                string dst = Path.Combine(payloadRoot, e.Rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                File.Copy(src, dst, false);
                string h = HashFile(dst);
                if (h == null) return E_INSTALL;
                if (!string.Equals(h, e.Hash, StringComparison.Ordinal)) return E_PAYLOAD;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(helperStage));
            File.Copy(exePath, helperStage, false);
            string hh = HashFile(helperStage);
            if (hh == null) return E_INSTALL;
            if (!string.Equals(hh, exeHash, StringComparison.Ordinal)) return E_INSTALL;
            return OK;
        }
        catch (Exception)
        {
            return E_INSTALL;
        }
    }

    static void ApplyInstall(Manifest m, Paths p, string exePath, string workRoot, Manifest prior, Txn tx)
    {
        string payloadRoot = Path.Combine(workRoot, "p");
        string helperStage = Path.Combine(workRoot, "helper", "LocalLensSetup.exe");
        string backupDir = Path.Combine(workRoot, "b");
        string newDir = Path.Combine(workRoot, "new");
        Directory.CreateDirectory(backupDir);
        Directory.CreateDirectory(newDir);

        Kind ik = Probe(p.AppsRoot, "LocalLens");
        if (ik == Kind.Missing)
        {
            Directory.CreateDirectory(p.InstallDir);
            tx.CreatedDirs.Add(p.InstallDir);
        }
        else if (ik != Kind.Directory || !IsRealDirectory(p.InstallDir))
        {
            throw new IOException();
        }

        foreach (Entry e in m.Entries)
        {
            string dest = Path.Combine(p.InstallDir, e.Rel);
            string stage = Path.Combine(payloadRoot, e.Rel);
            Kind k = Probe(p.InstallDir, e.Rel);

            if (k == Kind.Missing)
            {
                EnsureParents(p.InstallDir, e.Parts, tx.CreatedDirs);
                File.Move(stage, dest);
                FileOp op = new FileOp();
                op.Dest = dest;
                op.IsNew = true;
                tx.Files.Add(op);
            }
            else if (k == Kind.File)
            {
                Entry verified;
                if (prior != null && prior.TryGet(e.Rel, out verified) && verified.Hash == e.Hash) continue;
                string cur = HashFile(dest);
                if (cur == null) throw new IOException();
                if (string.Equals(cur, e.Hash, StringComparison.Ordinal)) continue;

                Entry pe;
                if (prior == null || !prior.TryGet(e.Rel, out pe) || !string.Equals(pe.Hash, cur, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException();
                }

                EnsureParents(p.InstallDir, e.Parts, tx.CreatedDirs);
                string bak = Path.Combine(backupDir, tx.Files.Count.ToString("D6") + ".bak");
                File.Replace(stage, dest, bak);
                FileOp op = new FileOp();
                op.Dest = dest;
                op.Backup = bak;
                op.IsNew = false;
                tx.Files.Add(op);
            }
            else
            {
                throw new IOException();
            }
        }

        string helperHash = HashFile(exePath);
        if (helperHash == null) throw new IOException();
        Kind hk = Probe(p.InstallDir, "LocalLensSetup.exe");
        if (hk == Kind.Missing)
        {
            File.Move(helperStage, p.HelperPath);
            FileOp op = new FileOp();
            op.Dest = p.HelperPath;
            op.IsNew = true;
            tx.Files.Add(op);
        }
        else if (hk == Kind.File)
        {
            string hh = HashFile(p.HelperPath);
            if (hh == null) throw new IOException();
            if (!string.Equals(hh, helperHash, StringComparison.Ordinal))
            {
                if (prior == null) throw new InvalidOperationException();
                string bak = Path.Combine(backupDir, tx.Files.Count.ToString("D6") + ".bak");
                File.Replace(helperStage, p.HelperPath, bak);
                FileOp op = new FileOp();
                op.Dest = p.HelperPath;
                op.Backup = bak;
                op.IsNew = false;
                tx.Files.Add(op);
            }
        }
        else
        {
            throw new IOException();
        }

        string newLnk = Path.Combine(newDir, "LocalLens.lnk");
        CreateShortcutCom(newLnk, p.MainExePath, Path.GetDirectoryName(p.MainExePath), Title, p.MainExePath + ",0");
        string target;
        if (!TryReadShortcutTarget(newLnk, out target) || !SamePath(target, p.MainExePath)) throw new IOException();

        Kind sk = Probe(p.ProgramsRoot, "LocalLens.lnk");
        if (sk == Kind.Missing)
        {
            File.Move(newLnk, p.ShortcutPath);
            tx.ShortcutChanged = true;
            tx.ShortcutExisted = false;
            tx.ShortcutPath = p.ShortcutPath;
        }
        else if (sk == Kind.File)
        {
            string existing;
            if (!TryReadShortcutTarget(p.ShortcutPath, out existing) || !SamePath(existing, p.MainExePath))
            {
                throw new InvalidOperationException();
            }

            string sbak = Path.Combine(backupDir, "shortcut.lnk");
            File.Replace(newLnk, p.ShortcutPath, sbak);
            tx.ShortcutChanged = true;
            tx.ShortcutExisted = true;
            tx.ShortcutBackup = sbak;
            tx.ShortcutPath = p.ShortcutPath;
        }
        else
        {
            throw new IOException();
        }
    }

    static void EnsureParents(string root, string[] parts, List<string> created)
    {
        string cur = root;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            cur = Path.Combine(cur, parts[i]);
            FileAttributes a;
            bool ex;
            if (!TryGetAttributes(cur, out a, out ex)) throw new IOException();
            if (!ex)
            {
                Directory.CreateDirectory(cur);
                created.Add(cur);
            }
            else if ((a & FileAttributes.Directory) == 0 || (a & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException();
            }
        }
    }

    static void Rollback(Txn tx)
    {
        for (int i = tx.Files.Count - 1; i >= 0; i--)
        {
            FileOp op = tx.Files[i];
            try
            {
                if (op.IsNew)
                {
                    if (File.Exists(op.Dest)) File.Delete(op.Dest);
                }
                else if (!string.IsNullOrEmpty(op.Backup) && File.Exists(op.Backup))
                {
                    if (File.Exists(op.Dest))
                    {
                        try
                        {
                            File.Replace(op.Backup, op.Dest, null);
                        }
                        catch (Exception)
                        {
                            File.Delete(op.Dest);
                            File.Move(op.Backup, op.Dest);
                        }
                    }
                    else
                    {
                        File.Move(op.Backup, op.Dest);
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        if (tx.ShortcutChanged)
        {
            try
            {
                if (tx.ShortcutExisted)
                {
                    if (File.Exists(tx.ShortcutBackup))
                    {
                        if (File.Exists(tx.ShortcutPath))
                        {
                            try
                            {
                                File.Replace(tx.ShortcutBackup, tx.ShortcutPath, null);
                            }
                            catch (Exception)
                            {
                                File.Delete(tx.ShortcutPath);
                                File.Move(tx.ShortcutBackup, tx.ShortcutPath);
                            }
                        }
                        else
                        {
                            File.Move(tx.ShortcutBackup, tx.ShortcutPath);
                        }
                    }
                }
                else if (File.Exists(tx.ShortcutPath))
                {
                    File.Delete(tx.ShortcutPath);
                }
            }
            catch (Exception)
            {
            }
        }

        for (int i = tx.CreatedDirs.Count - 1; i >= 0; i--)
        {
            TryRemoveEmptyDir(tx.CreatedDirs[i]);
        }
    }

    static void CleanupWork(string workRoot, Manifest m, bool keepBackups)
    {
        if (string.IsNullOrEmpty(workRoot)) return;

        string payload = Path.Combine(workRoot, "p");
        string helperDir = Path.Combine(workRoot, "helper");
        string newDir = Path.Combine(workRoot, "new");
        string backup = Path.Combine(workRoot, "b");

        if (m != null)
        {
            foreach (Entry e in m.Entries)
            {
                TryDeleteFile(Path.Combine(payload, e.Rel));
            }
        }
        TryDeleteFile(Path.Combine(helperDir, "LocalLensSetup.exe"));
        TryDeleteFile(Path.Combine(newDir, "LocalLens.lnk"));

        if (!keepBackups)
        {
            try
            {
                if (Directory.Exists(backup))
                {
                    foreach (string f in Directory.GetFiles(backup)) TryDeleteFile(f);
                }
            }
            catch (Exception)
            {
            }
        }

        if (m != null)
        {
            foreach (string d in m.Dirs) TryRemoveEmptyDir(Path.Combine(payload, d));
        }
        TryRemoveEmptyDir(payload);
        TryRemoveEmptyDir(helperDir);
        TryRemoveEmptyDir(newDir);
        TryRemoveEmptyDir(backup);
        TryRemoveEmptyDir(workRoot);
    }

    static void RemoveAppsRootIfCreated(Paths p, bool created)
    {
        if (created) TryRemoveEmptyDir(p.AppsRoot);
    }

    static int UninstallFlow(Manifest m, Paths p, string exePath, bool self)
    {
        if (self) return UninstallSelf(m, p, exePath);

        if (!AskYesNo(UninstallConfirmText(false), "Удаление LocalLens", false)) return E_CANCELLED;

        bool preserved;
        int code = PerformUninstall(m, p, out preserved);
        if (code == OK) ShowInfo(UninstallSuccessText(preserved), "Удаление LocalLens");
        else ShowError(code);
        return code;
    }

    static int UninstallSelf(Manifest m, Paths p, string exePath)
    {
        if (!AskYesNo(UninstallConfirmText(true), "Удаление LocalLens", false)) return E_CANCELLED;

        string tempDir, tempExe;
        if (!PrepareTempHelper(exePath, out tempDir, out tempExe))
        {
            ShowError(E_SPAWN);
            return E_SPAWN;
        }

        if (!TrySpawnFinish(tempExe, tempDir))
        {
            CleanupTempHelper(tempDir, tempExe);
            ShowError(E_SPAWN);
            return E_SPAWN;
        }
        return OK;
    }

    static bool PrepareTempHelper(string exePath, out string tempDir, out string tempExe)
    {
        tempDir = null;
        tempExe = null;
        try
        {
            string tempBase = Path.GetFullPath(Path.GetTempPath());
            if (!IsRealDirectory(tempBase)) return false;
            string exeHash = HashFile(exePath);
            if (exeHash == null) return false;

            for (int attempt = 0; attempt < 8 && tempDir == null; attempt++)
            {
                string cand = Path.Combine(tempBase, "LocalLensSetup-" + Guid.NewGuid().ToString("N"));
                FileAttributes a;
                bool ex;
                if (!TryGetAttributes(cand, out a, out ex)) return false;
                if (ex) continue;
                Directory.CreateDirectory(cand);
                tempDir = cand;
            }
            if (tempDir == null) return false;

            string t = Path.Combine(tempDir, "LocalLensSetup.exe");
            File.Copy(exePath, t, false);
            tempExe = t;
            string th = HashFile(t);
            if (th == null || !string.Equals(th, exeHash, StringComparison.Ordinal))
            {
                CleanupTempHelper(tempDir, tempExe);
                tempDir = null;
                tempExe = null;
                return false;
            }
            return true;
        }
        catch (Exception)
        {
            if (tempDir != null)
            {
                CleanupTempHelper(tempDir, tempExe);
                tempDir = null;
                tempExe = null;
            }
            return false;
        }
    }

    static void CleanupTempHelper(string tempDir, string tempExe)
    {
        if (!string.IsNullOrEmpty(tempExe)) TryDeleteFile(tempExe);
        if (!string.IsNullOrEmpty(tempDir)) TryRemoveEmptyDir(tempDir);
    }

    static bool TrySpawnFinish(string tempExe, string tempDir)
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = tempExe;
            psi.Arguments = "--finish-remove " + Process.GetCurrentProcess().Id.ToString();
            psi.WorkingDirectory = tempDir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            Process child = Process.Start(psi);
            if (child == null) return false;
            child.Dispose();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static bool IsFinishHelperPath(string exePath)
    {
        try
        {
            string tempBase = Path.GetFullPath(Path.GetTempPath());
            string dir = Path.GetDirectoryName(exePath);
            if (string.IsNullOrEmpty(dir)) return false;
            string parent = Path.GetDirectoryName(dir);
            string dirName = Path.GetFileName(dir);
            string prefix = "LocalLensSetup-";
            if (!string.Equals(Path.GetFileName(exePath), "LocalLensSetup.exe", StringComparison.OrdinalIgnoreCase)) return false;
            if (!SamePath(parent, tempBase)) return false;
            if (!dirName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            return IsHex32(dirName.Substring(prefix.Length));
        }
        catch (Exception)
        {
            return false;
        }
    }

    static bool IsHex32(string s)
    {
        if (s.Length != 32) return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
        }
        return true;
    }

    static int FinishRemove(int pid, Manifest m, Paths p, string exePath)
    {
        WaitForParent(pid);
        bool preserved;
        int code = PerformUninstall(m, p, out preserved);
        if (code == OK) ShowInfo(UninstallSuccessText(preserved), "Удаление LocalLens");
        else ShowError(code);
        // The helper runs from the per-user temporary directory. Windows
        // cleans it with other temporary files. Reboot-time deletion needs
        // administrative privileges and would modify machine-wide state.
        return code;
    }

    static void WaitForParent(int pid)
    {
        try
        {
            Process proc = Process.GetProcessById(pid);
            try
            {
                if (string.Equals(proc.ProcessName, "LocalLensSetup", StringComparison.OrdinalIgnoreCase))
                {
                    proc.WaitForExit(30000);
                }
            }
            catch (Exception)
            {
            }
            proc.Dispose();
        }
        catch (Exception)
        {
        }
    }

#if !FIXTURE
    static bool LaunchInstalled(Paths p)
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = p.MainExePath;
            psi.WorkingDirectory = Path.GetDirectoryName(p.MainExePath);
            psi.UseShellExecute = true;
            Process proc = Process.Start(psi);
            if (proc == null) return false;
            proc.Dispose();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
#endif

    static int PerformUninstall(Manifest m, Paths p, out bool preserved)
    {
        preserved = false;

        Kind ak = Probe(p.LocalAppData, "Programs");
        if (ak == Kind.Unsafe || ak == Kind.File) return E_UNSAFE;

        bool dirExists = false;
        if (ak == Kind.Directory)
        {
            Kind ik = Probe(p.AppsRoot, "LocalLens");
            if (ik == Kind.Unsafe || ik == Kind.File) return E_UNSAFE;
            if (ik == Kind.Directory) dirExists = true;
        }

        if (!dirExists) return OK;
        string installerHash = HashFile(Assembly.GetExecutingAssembly().Location);
        if (dirExists)
        {
            Kind hk = Probe(p.InstallDir, "LocalLensSetup.exe");
            if (hk != Kind.File) return E_UNSAFE;
            // A portable setup cannot remove another version or an
            // unrelated folder that merely has the expected name.
            if (installerHash == null || installerHash != HashFile(p.HelperPath)) return E_CONFLICT;

            foreach (Entry e in m.Entries)
            {
                Kind k = Probe(p.InstallDir, e.Rel);
                if (k == Kind.Unsafe) return E_UNSAFE;
                if (k == Kind.File)
                {
                    string h = HashFile(Path.Combine(p.InstallDir, e.Rel));
                    if (h == null) return E_UNINSTALL;
                    if (!string.Equals(h, e.Hash, StringComparison.Ordinal)) preserved = true;
                }
            }
        }

        ShortcutKind sk = CheckShortcut(p.ProgramsRoot, p.ShortcutPath, p.MainExePath);
        if (sk == ShortcutKind.Unsafe) return E_UNSAFE;

        int errors = 0;
        if (dirExists)
        {
            foreach (Entry e in m.Entries)
            {
                Kind k = Probe(p.InstallDir, e.Rel);
                if (k == Kind.Unsafe)
                {
                    errors++;
                    continue;
                }
                if (k != Kind.File) continue;

                string dest = Path.Combine(p.InstallDir, e.Rel);
                string h = HashFile(dest);
                if (h == null)
                {
                    errors++;
                    continue;
                }
                if (!string.Equals(h, e.Hash, StringComparison.Ordinal))
                {
                    preserved = true;
                    continue;
                }
                try
                {
                    File.Delete(dest);
                }
                catch (Exception)
                {
                    errors++;
                }
            }

            if (errors == 0)
            {
                Kind hk = Probe(p.InstallDir, "LocalLensSetup.exe");
                if (hk == Kind.Unsafe)
                {
                    errors++;
                }
                else if (hk == Kind.File && HashFile(p.HelperPath) == installerHash)
                {
                    try
                    {
                        File.Delete(p.HelperPath);
                    }
                    catch (Exception)
                    {
                        errors++;
                    }
                }
                else if (hk != Kind.Missing) errors++;
            }

            foreach (string d in m.Dirs) TryRemoveEmptyDir(Path.Combine(p.InstallDir, d));
            TryRemoveEmptyDir(p.InstallDir);
        }

        if (errors == 0)
        {
            ShortcutKind now = CheckShortcut(p.ProgramsRoot, p.ShortcutPath, p.MainExePath);
            if (now == ShortcutKind.Unsafe)
            {
                errors++;
            }
            else if (now == ShortcutKind.Ours)
            {
                try
                {
                    if (File.Exists(p.ShortcutPath)) File.Delete(p.ShortcutPath);
                }
                catch (Exception)
                {
                    errors++;
                }
            }
        }

        return errors == 0 ? OK : E_UNINSTALL;
    }

    static ShortcutKind CheckShortcut(string programsRoot, string shortcutPath, string expectedTarget)
    {
        Kind k = Probe(programsRoot, "LocalLens.lnk");
        if (k == Kind.Unsafe) return ShortcutKind.Unsafe;
        if (k == Kind.Directory) return ShortcutKind.Foreign;
        if (k == Kind.Missing) return ShortcutKind.Missing;

        string target;
        if (!TryReadShortcutTarget(shortcutPath, out target)) return ShortcutKind.Foreign;
        if (SamePath(target, expectedTarget)) return ShortcutKind.Ours;
        return ShortcutKind.Foreign;
    }

    static void CreateShortcutCom(string lnkPath, string targetPath, string workingDir, string description, string iconLocation)
    {
        Type t = Type.GetTypeFromProgID("WScript.Shell");
        if (t == null) throw new IOException();

        object shell = null;
        object sc = null;
        try
        {
            shell = Activator.CreateInstance(t);
            sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
            t.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { targetPath });
            t.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { workingDir });
            t.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { description });
            t.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { iconLocation });
            t.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
        }
        finally
        {
            ReleaseCom(sc);
            ReleaseCom(shell);
        }
    }

    static bool TryReadShortcutTarget(string lnkPath, out string target)
    {
        target = null;
        Type t = Type.GetTypeFromProgID("WScript.Shell");
        if (t == null) return false;

        object shell = null;
        object sc = null;
        try
        {
            shell = Activator.CreateInstance(t);
            sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
            object val = t.InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null);
            target = val as string;
            return target != null;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            ReleaseCom(sc);
            ReleaseCom(shell);
        }
    }

    static void ReleaseCom(object o)
    {
        if (o == null) return;
        try
        {
            if (Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
        }
        catch (Exception)
        {
        }
    }

    static bool SamePath(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    static string HashFile(string path)
    {
        try
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (SHA256 sha = new SHA256CryptoServiceProvider())
            {
                byte[] h = sha.ComputeHash(fs);
                StringBuilder sb = new StringBuilder(64);
                for (int i = 0; i < h.Length; i++) sb.Append(h[i].ToString("x2"));
                return sb.ToString();
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    static bool IsRealDirectory(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        FileAttributes a;
        bool ex;
        if (!TryGetAttributes(path, out a, out ex) || !ex) return false;
        return (a & FileAttributes.Directory) != 0 && (a & FileAttributes.ReparsePoint) == 0;
    }

    static bool TryGetAttributes(string path, out FileAttributes attrs, out bool exists)
    {
        attrs = 0;
        exists = false;
        try
        {
            attrs = File.GetAttributes(path);
            exists = true;
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    static Kind Probe(string root, string relative)
    {
        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(relative)) return Kind.Unsafe;
        string[] segs = relative.Replace('/', '\\').Split('\\');
        string cur = root;
        for (int i = 0; i < segs.Length; i++)
        {
            if (segs[i].Length == 0 || segs[i] == "." || segs[i] == "..") return Kind.Unsafe;
            cur = Path.Combine(cur, segs[i]);
            FileAttributes a;
            bool ex;
            if (!TryGetAttributes(cur, out a, out ex)) return Kind.Unsafe;
            if (!ex) return Kind.Missing;
            if ((a & FileAttributes.ReparsePoint) != 0) return Kind.Unsafe;
            bool dir = (a & FileAttributes.Directory) != 0;
            if (i < segs.Length - 1)
            {
                if (!dir) return Kind.Unsafe;
            }
            else
            {
                return dir ? Kind.Directory : Kind.File;
            }
        }
        return Kind.Unsafe;
    }

    static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception)
        {
        }
    }

    static void TryRemoveEmptyDir(string path)
    {
        try
        {
            FileAttributes a;
            bool ex;
            if (!TryGetAttributes(path, out a, out ex) || !ex) return;
            if ((a & FileAttributes.Directory) == 0 || (a & FileAttributes.ReparsePoint) != 0) return;
            Directory.Delete(path, false);
        }
        catch (Exception)
        {
        }
    }

    static Manifest LoadEmbeddedManifest(Assembly asm)
    {
        try
        {
            Stream s = OpenPayload(asm);
            if (s == null) return null;
            using (s)
            {
                return ParseManifest(s);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    static Stream OpenPayload(Assembly asm)
    {
        Stream s = asm.GetManifestResourceStream("payload.txt");
        if (s != null) return s;
        string[] names = asm.GetManifestResourceNames();
        foreach (string n in names)
        {
            if (string.Equals(n, "payload.txt", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".payload.txt", StringComparison.OrdinalIgnoreCase))
            {
                s = asm.GetManifestResourceStream(n);
                if (s != null) return s;
            }
        }
        return null;
    }

    static Manifest LoadManifestFromFile(string helperPath)
    {
        try
        {
            FileInfo fi = new FileInfo(helperPath);
            if (!fi.Exists || fi.Length <= 0 || fi.Length > 16 * 1024 * 1024) return null;
            Assembly current = Assembly.GetExecutingAssembly();
            string currentHash = HashFile(current.Location);
            if (currentHash != null && currentHash == HashFile(helperPath)) return LoadEmbeddedManifest(current);
            byte[] bytes = File.ReadAllBytes(helperPath);
            Assembly asm = Assembly.ReflectionOnlyLoad(bytes);
            return LoadEmbeddedManifest(asm);
        }
        catch (Exception)
        {
            return null;
        }
    }

    static Manifest ParseManifest(Stream s)
    {
        try
        {
            UTF8Encoding enc = new UTF8Encoding(false, true);
            using (StreamReader r = new StreamReader(s, enc, true))
            {
                List<Entry> list = new List<Entry>();
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    if (line.Length > 0 && line[0] == '\uFEFF') line = line.Substring(1);
                    if (line.Length == 0) continue;
                    if (line.Length > 800) return null;
                    if (line.IndexOf('\t') != 64 || line.IndexOf('\t', 65) >= 0) return null;
                    string hash = line.Substring(0, 64);
                    string rawPath = line.Substring(65);
                    Entry e = MakeEntry(hash, rawPath);
                    if (e == null) return null;
                    if (list.Count >= 4000) return null;
                    list.Add(e);
                }
                return BuildManifest(list);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    static Entry MakeEntry(string hash, string rawPath)
    {
        if (!IsLowerHex64(hash)) return null;
        if (rawPath.Length == 0 || rawPath.Length > 600) return null;

        string[] parts = rawPath.Replace('\\', '/').Split('/');
        if (parts.Length == 0 || parts.Length > 32) return null;
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i];
            if (p.Length == 0 || p.Length > 100) return null;
            if (p == "." || p == "..") return null;
            if (p[0] == ' ' || p[p.Length - 1] == ' ' || p[p.Length - 1] == '.') return null;
            for (int j = 0; j < p.Length; j++)
            {
                char c = p[j];
                if (c < 32 || c == 127) return null;
                if ("\\/:*?\"<>|".IndexOf(c) >= 0) return null;
            }
            if (IsReservedName(p)) return null;
        }

        string rel = string.Join("\\", parts);
        if (rel.Length > 240) return null;
        if (string.Equals(rel, "LocalLensSetup.exe", StringComparison.OrdinalIgnoreCase)) return null;

        Entry e = new Entry();
        e.Rel = rel;
        e.Parts = parts;
        e.Hash = hash;
        return e;
    }

    static bool IsLowerHex64(string s)
    {
        if (s.Length != 64) return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
        }
        return true;
    }

    static bool IsReservedName(string segment)
    {
        int dot = segment.IndexOf('.');
        string stem = dot >= 0 ? segment.Substring(0, dot) : segment;
        stem = stem.TrimEnd(' ').ToUpperInvariant();
        if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL") return true;
        if (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)))
        {
            return stem[3] >= '1' && stem[3] <= '9';
        }
        return false;
    }

    static Manifest BuildManifest(List<Entry> list)
    {
        if (list.Count == 0) return null;

        Manifest m = new Manifest();
        foreach (Entry e in list)
        {
            if (m.Map.ContainsKey(e.Rel)) return null;
            m.Map.Add(e.Rel, e);
            m.Entries.Add(e);
        }

        foreach (Entry e in list)
        {
            if (string.Equals(e.Rel, @"app\LocalLens.exe", StringComparison.OrdinalIgnoreCase)) m.Main = e;
        }
        if (m.Main == null) return null;

        HashSet<string> dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Entry e in list)
        {
            string cur = null;
            for (int i = 0; i < e.Parts.Length - 1; i++)
            {
                cur = cur == null ? e.Parts[i] : cur + "\\" + e.Parts[i];
                if (m.Map.ContainsKey(cur)) return null;
                dirs.Add(cur);
            }
        }

        m.Dirs.AddRange(dirs);
        m.Dirs.Sort(delegate(string a, string b)
        {
            int c = b.Length.CompareTo(a.Length);
            if (c != 0) return c;
            return string.CompareOrdinal(b, a);
        });
        return m;
    }

    static int Fail(int code)
    {
        ShowError(code);
        return code;
    }

    static string InstallConfirmText(Paths p)
    {
        return "Установить LocalLens в папку пользователя?\r\n\r\nПапка установки: " + p.InstallDir +
            "\r\n\r\nЕсли LocalLens уже запущен, сначала закройте его через значок возле часов.\r\n\r\nПрограмма проверит файлы и создаст ярлык LocalLens в меню «Пуск». Настройки сохранятся.";
    }

    static string UninstallConfirmText(bool self)
    {
        if (self)
        {
            return "Удалить LocalLens?\r\n\r\nБудут удалены установленные файлы и ярлык LocalLens. Настройки и дополнительные файлы сохранятся.\r\n\r\nДля удаления самого LocalLensSetup.exe будет запущена временная копия этой программы.";
        }
        return "Удалить LocalLens?\r\n\r\nБудут удалены только установленные программой файлы и ярлык LocalLens.\r\nНастройки в папке LocalLens и дополнительные файлы в папке установки сохранятся.";
    }

    static string UninstallSuccessText(bool preserved)
    {
        string s = "LocalLens удалён.\r\n\r\nНастройки и дополнительные файлы сохранены.";
        if (preserved) s += "\r\nИзменённые файлы, не совпавшие с установочными, также сохранены.";
        return s;
    }

    static bool AskYesNo(string text, string title, bool defaultYes)
    {
#if FIXTURE
        return true;
#else
        return MessageBox.Show(text, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            defaultYes ? MessageBoxDefaultButton.Button1 : MessageBoxDefaultButton.Button2) == DialogResult.Yes;
#endif
    }

    static void ShowInfo(string text, string title)
    {
#if !FIXTURE
        MessageBox.Show(text, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
#endif
    }

    static void ShowError(int code)
    {
#if !FIXTURE
        string text;
        switch (code)
        {
            case E_USAGE:
                text = "Неизвестные параметры запуска.\r\n\r\nЗапустите LocalLensSetup.exe без параметров для установки или с параметром --remove для удаления.";
                break;
            case E_UNSAFE:
                text = "Операция отменена из соображений безопасности.\r\n\r\nПуть установки, ярлык или встроенный список файлов выглядят недопустимо либо перенаправлены через ссылку.";
                break;
            case E_PAYLOAD:
                text = "Файлы установки отсутствуют, повреждены или не совпадают с контрольными суммами.\r\n\r\nСкачайте архив LocalLens заново и распакуйте его полностью.";
                break;
            case E_CONFLICT:
                text = "Обнаружены изменённые или посторонние файлы либо ярлык.\r\n\r\nОперация отменена, ничего не изменено.";
                break;
            case E_INSTALL:
                text = "Не удалось установить файлы из-за ошибки доступа или ввода-вывода.\r\n\r\nВыполнена попытка вернуть прежнее состояние.";
                break;
            case E_SPAWN:
                text = "Не удалось запустить временную копию программы установки для завершения удаления.\r\n\r\nЗапустите LocalLensSetup.exe из папки установки и повторите удаление.";
                break;
            case E_UNINSTALL:
                text = "Не удалось удалить часть файлов. Возможно, LocalLens ещё запущен.\r\n\r\nЗакройте LocalLens и повторите удаление. Настройки и дополнительные файлы сохранены.";
                break;
            default:
                text = "Операция не выполнена из-за непредвиденной ошибки.";
                break;
        }
        MessageBox.Show(text, Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
#endif
    }
}
