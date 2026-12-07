using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Godot;

namespace SpireAdvisor.Net;

public enum ManagedServerState
{
    Idle,
    Disabled,
    ExternalRemote,
    ExternalRunning,
    NoServerFiles,
    WaitingForModels,
    InstallingPython,
    CreatingVenv,
    InstallingDeps,
    Starting,
    Running,
    NoPython,
    InstallFailed,
    Failed,
}

/// <summary>
/// Automatically starts the bundled local Python inference server on game startup and shuts it down cleanly
/// when the game exits (backed by a Windows Job Object with KILL_ON_JOB_CLOSE, Process.Kill(entireProcessTree: true),
/// and --parent-pid watchdog in Python).
///
/// Safety guarantees:
/// - Never blocks the Godot main thread (runs strictly on a background monitor thread; RequestRestart and
///   ApplyAutoManageSetting only signal termination non-blockingly).
/// - If an external inference server is already listening on ServerHost:ServerPort (e.g. a manual CLI launch or
///   livestream server), attaches passively without spawning a second server and never stops the external server.
/// - Watches the persistent user models directory (%LOCALAPPDATA%\SpireAdvisor\models\) when empty so dropping
///   a downloaded .pt file automatically starts the server within seconds without restarting the game.
/// </summary>
public sealed class ManagedServer : IDisposable
{
    public const string WeightsReleaseUrl = "https://github.com/YuuLuo/spirenet/releases";
    public const string PythonDownloadUrl = "https://www.python.org/downloads/";

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int JobObjectInfoClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private readonly Config _cfg;
    private readonly string _modDir;
    private readonly string _dataDir;
    private readonly object _lock = new object();
    private readonly AutoResetEvent _wake = new AutoResetEvent(false);

    private Thread? _thread;
    private Process? _proc;
    private StreamWriter? _bootLog;
    private IntPtr _jobHandle = IntPtr.Zero;
    private bool _jobInitAttempted;
    private volatile bool _stopRequested;
    private volatile bool _restartRequested;
    private volatile bool _started;
    private volatile ManagedServerState _state = ManagedServerState.Idle;
    private volatile string _detail = "";
    private int _crashCount;

    public ManagedServerState State => _state;
    public string Detail => _detail;
    public string ModelsDir { get; }
    public string BootstrapLogPath { get; }
    public string ServerLogPath { get; }
    public bool IsOwnedRunning
    {
        get
        {
            lock (_lock)
            {
                if (_proc == null) return false;
                try { return !_proc.HasExited; } catch { return false; }
            }
        }
    }

    public ManagedServer(Config cfg, string modDir, string dataDir)
    {
        _cfg = cfg;
        _modDir = modDir;
        _dataDir = dataDir;
        ModelsDir = string.IsNullOrWhiteSpace(cfg.ModelsDir)
            ? Path.Combine(dataDir, "models")
            : cfg.ModelsDir.Trim();
        BootstrapLogPath = Path.Combine(dataDir, "server_bootstrap.log");
        ServerLogPath = Path.Combine(dataDir, "server_auto.log");
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_started) return;
            _started = true;
            _stopRequested = false;
        }
        EnsureModelsDirWithReadme();
        _thread = new Thread(MonitorLoop) { IsBackground = true, Name = "SpireAdvisor.srv" };
        _thread.Start();
    }

    public void RequestRestart()
    {
        Log.Info("managed server: restart requested by user");
        lock (_lock)
        {
            _crashCount = 0;
            _restartRequested = true;
            TrySignalKillOwnedLocked();
        }
        _wake.Set();
    }

    public void ApplyAutoManageSetting(bool enabled)
    {
        if (!enabled)
        {
            lock (_lock)
            {
                _crashCount = 0;
                _restartRequested = false;
                _state = ManagedServerState.Disabled;
                _detail = "";
                TrySignalKillOwnedLocked();
            }
            _wake.Set();
        }
        else
        {
            lock (_lock)
            {
                _crashCount = 0;
                _restartRequested = true;
            }
            _wake.Set();
        }
    }

    public void Stop()
    {
        _stopRequested = true;
        _wake.Set();
        lock (_lock)
        {
            TrySignalKillOwnedLocked();
            CloseJobObjectLocked();
            if (_proc != null)
            {
                try
                {
                    if (!_proc.HasExited)
                    {
                        _proc.WaitForExit(1500);
                    }
                }
                catch { }
            }
        }
    }

    public void Dispose() => Stop();

    public void OpenModelsFolder()
    {
        try
        {
            EnsureModelsDirWithReadme();
            string fullDir = Path.GetFullPath(ModelsDir);
            string target = fullDir.TrimEnd('\\', '/');
            if (target.Length == 2 && target[1] == ':')
            {
                target += "\\";
            }
            if (string.IsNullOrEmpty(target))
            {
                target = fullDir;
            }
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{target}\"",
                    UseShellExecute = true,
                });
            }
            else
            {
                OS.ShellOpen(target);
            }
        }
        catch (Exception e)
        {
            Log.Warn("failed to open models folder: " + e.Message);
            try { OS.ShellOpen(ModelsDir); } catch { }
        }
    }

    public void OpenDownloadPage()
    {
        try { OS.ShellOpen(WeightsReleaseUrl); }
        catch (Exception e) { Log.Warn("failed to open weights download URL: " + e.Message); }
    }

    public void OpenPythonDownloadPage()
    {
        try { OS.ShellOpen(PythonDownloadUrl); }
        catch (Exception e) { Log.Warn("failed to open Python download URL: " + e.Message); }
    }

    public void OpenLogFile()
    {
        try
        {
            string target = File.Exists(BootstrapLogPath) ? BootstrapLogPath
                : File.Exists(ServerLogPath) ? ServerLogPath
                : Path.Combine(Log.Dir, "advisor.log");
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
            }
            else
            {
                OS.ShellOpen(target);
            }
        }
        catch (Exception e)
        {
            Log.Warn("failed to open server log: " + e.Message);
        }
    }

    private void EnsureModelsDirWithReadme()
    {
        try
        {
            Directory.CreateDirectory(ModelsDir);
            string readme = Path.Combine(ModelsDir, "请把权重放这里_README.txt");
            if (!File.Exists(readme))
            {
                string text =
                    "请把下载好的 SpireNet 模型权重（.pt 文件）直接放到本文件夹中：\r\n" +
                    $"  GitHub 发布页（游戏 v0.114.0）：{WeightsReleaseUrl}\r\n" +
                    "  支持全部 6 角色（铁甲战士 Ironclad / 静默猎手 Silent / 故障机器人 Defect / 储君 Regent / 亡灵契约师 Necrobinder / 愚者 Fool）：\r\n" +
                    "    - 新版六角色 19M EMA 权重：IRONCLAD-S49-v41954-ema.pt / SILENT-S35v3-v133333-ema.pt / DEFECT-S48-v31332-ema.pt /\r\n" +
                    "      REGENT-S58-v8515-ema.pt / NECROBINDER-S50-v43692-ema.pt / FOOL-S44f-v186154-ema.pt\r\n" +
                    "    - 完全向后兼容 SpireNet v2.0 权重：silent-19m-ema.pt / defect-19m-ema.pt / ironclad-4m-ema.pt / fool-19m-ema.pt\r\n" +
                    "  提示：按需放入，同一角色只放 1 个 .pt 文件；支持同时放多个角色，游戏内自动热切换。\r\n" +
                    "  放好后无需重启游戏，Mod 会在几秒内自动检测到模型并启动本地推理服务！\r\n\r\n" +
                    "Place downloaded SpireNet .pt checkpoints here (STS2 v0.114.0):\r\n" +
                    $"  GitHub Releases: {WeightsReleaseUrl}\r\n" +
                    "  Supports all 6 characters (Ironclad, Silent, Defect, Regent, Necrobinder, Fool):\r\n" +
                    "    - New 6-role 19M EMA weights (PublicInputsV2 / FoolMech / StructuredObs) and legacy v2.0 weights.\r\n" +
                    "  One .pt per character; multiple characters auto-switch in-game.\r\n" +
                    "  No game restart needed — SpireAdvisor auto-detects new .pt files and starts automatically.\r\n";
                File.WriteAllText(readme, text, new UTF8Encoding(false));
            }
        }
        catch (Exception e)
        {
            Log.Warn("could not prepare models dir: " + e.Message);
        }
    }

    private static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        string h = host.Trim().ToLowerInvariant();
        return h == "127.0.0.1" || h == "localhost" || h == "::1";
    }

    private static bool IsPortReachable(string host, int port, int timeoutMs = 250)
    {
        if (string.IsNullOrWhiteSpace(host) || port <= 0 || port > 65535) return false;
        try
        {
            using TcpClient tcp = new TcpClient();
            using CancellationTokenSource cts = new CancellationTokenSource(timeoutMs);
            tcp.ConnectAsync(host.Trim(), port, cts.Token).AsTask().GetAwaiter().GetResult();
            return tcp.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsUsableCheckpointFile(string path)
    {
        try
        {
            FileInfo fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= 0) return false;
            using FileStream fs = new FileStream(path, FileMode.Open, System.IO.FileAccess.Read, FileShare.Read);
            return fs.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private string? FindBundledServerDir()
    {
        List<string> candidates = new List<string>
        {
            Path.Combine(_modDir, "server"),
        };
        string? parent = Directory.GetParent(_modDir)?.FullName;
        if (!string.IsNullOrEmpty(parent))
        {
            candidates.Add(Path.Combine(parent, "server"));
            string? grand = Directory.GetParent(parent)?.FullName;
            if (!string.IsNullOrEmpty(grand))
            {
                candidates.Add(Path.Combine(grand, "server"));
            }
        }
        foreach (string c in candidates)
        {
            if (File.Exists(Path.Combine(c, "advisor_server.py")))
            {
                return c;
            }
        }
        return null;
    }

    private string? FindVocabDir(string serverDir)
    {
        List<string> candidates = new List<string>
        {
            Path.Combine(_modDir, "vocab"),
            Path.Combine(Directory.GetParent(serverDir)?.FullName ?? serverDir, "vocab"),
        };
        foreach (string c in candidates)
        {
            if (File.Exists(Path.Combine(c, "vocab.json")))
            {
                return c;
            }
        }
        return Path.Combine(_modDir, "vocab");
    }

    private List<string> CandidateModelsDirs(string? serverDir)
    {
        List<string> raw = new List<string>
        {
            ModelsDir,
            Path.Combine(_modDir, "models"),
        };
        if (!string.IsNullOrEmpty(serverDir))
        {
            string? srvParent = Directory.GetParent(serverDir)?.FullName;
            if (!string.IsNullOrEmpty(srvParent))
            {
                raw.Add(Path.Combine(srvParent, "models"));
            }
        }
        string? modParent = Directory.GetParent(_modDir)?.FullName;
        if (!string.IsNullOrEmpty(modParent))
        {
            raw.Add(Path.Combine(modParent, "models"));
            string? grand = Directory.GetParent(modParent)?.FullName;
            if (!string.IsNullOrEmpty(grand))
            {
                raw.Add(Path.Combine(grand, "models"));
            }
        }

        List<string> unique = new List<string>(raw.Count);
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in raw)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string full;
            try { full = Path.GetFullPath(dir); } catch { continue; }
            if (seen.Add(full))
            {
                unique.Add(full);
            }
        }
        return unique;
    }

    private (string? Primary, List<string> Extras) FindModelsDirs(string serverDir)
    {
        List<string> candidates = CandidateModelsDirs(serverDir);
        string? primary = null;
        List<string> existing = new List<string>();
        foreach (string full in candidates)
        {
            if (!Directory.Exists(full)) continue;
            existing.Add(full);
            if (primary != null) continue;
            try
            {
                foreach (string ptFile in Directory.EnumerateFiles(full, "*.pt", SearchOption.TopDirectoryOnly))
                {
                    if (IsUsableCheckpointFile(ptFile))
                    {
                        primary = full;
                        break;
                    }
                }
            }
            catch
            {
                // Ignore inaccessible directory.
            }
        }
        if (primary == null)
        {
            return (null, new List<string>());
        }
        List<string> extras = new List<string>();
        foreach (string dir in existing)
        {
            if (!string.Equals(dir, primary, StringComparison.OrdinalIgnoreCase))
            {
                extras.Add(dir);
            }
        }
        return (primary, extras);
    }

    /// <summary>Fallback local scan of model filenames when the server is not yet connected.</summary>
    public List<string> ScanLocalModelFiles()
    {
        List<string> files = new List<string>();
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in CandidateModelsDirs(FindBundledServerDir()))
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (string pt in Directory.EnumerateFiles(dir, "*.pt", SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileName(pt);
                    if (!string.IsNullOrEmpty(name) && seen.Add(name))
                    {
                        files.Add(name);
                    }
                }
            }
            catch { }
        }
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    private void WaitUntilRestartOrStop()
    {
        while (!_stopRequested && !_restartRequested && _cfg.AutoManageServer)
        {
            _wake.WaitOne(1000);
        }
    }

    private void MonitorLoop()
    {
        while (!_stopRequested)
        {
            try
            {
                lock (_lock)
                {
                    _restartRequested = false;
                }

                if (!_cfg.AutoManageServer)
                {
                    lock (_lock)
                    {
                        _state = ManagedServerState.Disabled;
                        _detail = "";
                        _crashCount = 0;
                    }
                    _wake.WaitOne(2000);
                    continue;
                }

                if (!IsLoopbackHost(_cfg.ServerHost))
                {
                    _state = ManagedServerState.ExternalRemote;
                    _detail = $"{_cfg.ServerHost}:{_cfg.ServerPort}";
                    _wake.WaitOne(5000);
                    continue;
                }

                // Never spawn or hijack if an external inference server is already listening on our target port.
                if (!IsOwnedRunning && IsPortReachable(_cfg.ServerHost, _cfg.ServerPort))
                {
                    if (_state != ManagedServerState.ExternalRunning)
                    {
                        Log.Info($"managed server: external server already listening on {_cfg.ServerHost}:{_cfg.ServerPort}; attaching passively");
                    }
                    _state = ManagedServerState.ExternalRunning;
                    _detail = "";
                    _wake.WaitOne(15000);
                    continue;
                }

                string? serverDir = FindBundledServerDir();
                if (serverDir == null)
                {
                    _state = ManagedServerState.NoServerFiles;
                    _detail = "server/advisor_server.py missing";
                    Log.Warn("managed server: bundled server/ directory not found near " + _modDir);
                    _wake.WaitOne(10000);
                    continue;
                }

                var (effectiveModels, extraModelsDirs) = FindModelsDirs(serverDir);
                if (effectiveModels == null)
                {
                    if (_state != ManagedServerState.WaitingForModels)
                    {
                        Log.Info($"managed server: waiting for .pt weights in {ModelsDir}");
                    }
                    _state = ManagedServerState.WaitingForModels;
                    _detail = ModelsDir;
                    _wake.WaitOne(2500);
                    continue;
                }

                // We have bundled server + at least one readable .pt model + free local port: launch!
                RunManagedProcess(serverDir, effectiveModels, extraModelsDirs);

                if (_stopRequested)
                {
                    break;
                }

                if (!_cfg.AutoManageServer)
                {
                    lock (_lock)
                    {
                        _state = ManagedServerState.Disabled;
                        _detail = "";
                        _crashCount = 0;
                    }
                    continue;
                }

                if (_restartRequested)
                {
                    continue;
                }

                // Decide backoff / hold behavior after process exits.
                ManagedServerState exitState = _state;
                if (exitState is ManagedServerState.NoPython or ManagedServerState.InstallFailed)
                {
                    // Hold until user clicks Retry/Restart, disables Auto Server, or exits game.
                    WaitUntilRestartOrStop();
                }
                else if (exitState == ManagedServerState.ExternalRunning)
                {
                    // External server took the port; attach passively without counting as a crash.
                    lock (_lock)
                    {
                        _crashCount = 0;
                    }
                    _wake.WaitOne(15000);
                }
                else if (exitState == ManagedServerState.WaitingForModels)
                {
                    _wake.WaitOne(2500);
                }
                else if (exitState == ManagedServerState.Disabled)
                {
                    _wake.WaitOne(2000);
                }
                else
                {
                    int crashes;
                    lock (_lock)
                    {
                        crashes = ++_crashCount;
                    }
                    if (crashes <= 2)
                    {
                        Log.Warn($"managed server exited unexpectedly (attempt {crashes}/2); retrying in 3s");
                        _wake.WaitOne(3000);
                    }
                    else
                    {
                        Log.Error("managed server stopped after repeated exits; waiting for manual retry");
                        WaitUntilRestartOrStop();
                    }
                }
            }
            catch (Exception e)
            {
                Log.Error("managed server monitor error: " + e);
                _state = ManagedServerState.Failed;
                _detail = e.Message;
                _wake.WaitOne(5000);
            }
        }

        lock (_lock)
        {
            TrySignalKillOwnedLocked();
            CloseJobObjectLocked();
        }
    }

    private ProcessStartInfo? BuildStartInfo(string serverDir, string effectiveModels, IReadOnlyList<string> extraModelsDirs, string vocabDir, int gamePid)
    {
        string dev = string.IsNullOrWhiteSpace(_cfg.ServerDevice) ? "auto" : _cfg.ServerDevice.Trim();
        ProcessStartInfo psi;
        if (OperatingSystem.IsWindows())
        {
            string scriptPath = Path.Combine(serverDir, "start_server.ps1");
            if (!File.Exists(scriptPath))
            {
                _state = ManagedServerState.NoServerFiles;
                _detail = "start_server.ps1 missing";
                return null;
            }
            string psExe = Path.Combine(System.Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            if (!File.Exists(psExe)) psExe = "powershell.exe";
            psi = new ProcessStartInfo
            {
                FileName = psExe,
                WorkingDirectory = serverDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add("-Bind");
            psi.ArgumentList.Add(_cfg.ServerHost);
            psi.ArgumentList.Add("-Port");
            psi.ArgumentList.Add(_cfg.ServerPort.ToString());
            psi.ArgumentList.Add("-Device");
            psi.ArgumentList.Add(dev);
            psi.ArgumentList.Add("-ModelsDir");
            psi.ArgumentList.Add(effectiveModels);
            if (extraModelsDirs.Count > 0)
            {
                psi.ArgumentList.Add("-ExtraModelsDirs");
                psi.ArgumentList.Add(string.Join(Path.PathSeparator, extraModelsDirs));
            }
            psi.ArgumentList.Add("-VocabDir");
            psi.ArgumentList.Add(vocabDir);
            psi.ArgumentList.Add("-ParentPid");
            psi.ArgumentList.Add(gamePid.ToString());
            psi.ArgumentList.Add("-Log");
            psi.ArgumentList.Add(ServerLogPath);
            if (!string.IsNullOrWhiteSpace(_cfg.ServerPython))
            {
                psi.ArgumentList.Add("-Python");
                psi.ArgumentList.Add(_cfg.ServerPython.Trim());
            }
        }
        else
        {
            string scriptPath = Path.Combine(serverDir, "start_server.sh");
            if (!File.Exists(scriptPath))
            {
                _state = ManagedServerState.NoServerFiles;
                _detail = "start_server.sh missing";
                return null;
            }
            psi = new ProcessStartInfo
            {
                FileName = "/bin/sh",
                WorkingDirectory = serverDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add("--bind");
            psi.ArgumentList.Add(_cfg.ServerHost);
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add(_cfg.ServerPort.ToString());
            psi.ArgumentList.Add("--device");
            psi.ArgumentList.Add(dev);
            psi.ArgumentList.Add("--models-dir");
            psi.ArgumentList.Add(effectiveModels);
            foreach (string extraDir in extraModelsDirs)
            {
                psi.ArgumentList.Add("--extra-models-dir");
                psi.ArgumentList.Add(extraDir);
            }
            psi.ArgumentList.Add("--vocab-dir");
            psi.ArgumentList.Add(vocabDir);
            psi.ArgumentList.Add("--parent-pid");
            psi.ArgumentList.Add(gamePid.ToString());
            psi.ArgumentList.Add("--log");
            psi.ArgumentList.Add(ServerLogPath);
            if (!string.IsNullOrWhiteSpace(_cfg.ServerPython))
            {
                string py = _cfg.ServerPython.Trim();
                psi.ArgumentList.Add("--python");
                psi.ArgumentList.Add(py);
                psi.Environment["PYTHON3"] = py;
            }
        }

        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONUNBUFFERED"] = "1";
        return psi;
    }

    private void RunManagedProcess(string serverDir, string effectiveModels, IReadOnlyList<string> extraModelsDirs)
    {
        string vocabDir = FindVocabDir(serverDir) ?? Path.Combine(_modDir, "vocab");
        int gamePid = System.Environment.ProcessId;
        ProcessStartInfo? psi = BuildStartInfo(serverDir, effectiveModels, extraModelsDirs, vocabDir, gamePid);
        if (psi == null)
        {
            return;
        }

        string lastErrLine = "";
        string stageAtExit = "";

        lock (_lock)
        {
            if (_stopRequested || _restartRequested || !_cfg.AutoManageServer)
            {
                return;
            }
            _state = ManagedServerState.Starting;
            _detail = "";
        }

        Log.Info($"managed server: launching ({psi.FileName}) models={effectiveModels} vocab={vocabDir} port={_cfg.ServerPort} parentPid={gamePid}");

        try
        {
            Directory.CreateDirectory(_dataDir);
            lock (_lock)
            {
                CloseBootLogLocked();
                _bootLog = new StreamWriter(BootstrapLogPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
                _bootLog.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Launching SpireAdvisor managed server (models={effectiveModels}, port={_cfg.ServerPort}, parentPid={gamePid})");
            }
        }
        catch (Exception e)
        {
            Log.Warn("managed server: could not open bootstrap log: " + e.Message);
        }

        void HandleLine(string? line, bool isErr)
        {
            if (string.IsNullOrEmpty(line)) return;
            string? stageLog = null;
            lock (_lock)
            {
                try { _bootLog?.WriteLine((isErr ? "[ERR] " : "[OUT] ") + line); } catch { }
                if (_stopRequested || !_cfg.AutoManageServer)
                {
                    return;
                }
                if (line.Contains("[SA_STAGE] INSTALLING_PYTHON", StringComparison.Ordinal))
                {
                    _state = ManagedServerState.InstallingPython;
                    _detail = "";
                    stageAtExit = "INSTALLING_PYTHON";
                    stageLog = "managed server stage: INSTALLING_PYTHON";
                }
                else if (line.Contains("[SA_STAGE] CREATING_VENV", StringComparison.Ordinal))
                {
                    _state = ManagedServerState.CreatingVenv;
                    _detail = "";
                    stageAtExit = "CREATING_VENV";
                    stageLog = "managed server stage: CREATING_VENV";
                }
                else if (line.Contains("[SA_STAGE] INSTALLING_DEPS", StringComparison.Ordinal))
                {
                    _state = ManagedServerState.InstallingDeps;
                    _detail = "";
                    stageAtExit = "INSTALLING_DEPS";
                    stageLog = "managed server stage: INSTALLING_DEPS";
                }
                else if (line.Contains("[SA_STAGE] STARTING_SERVER", StringComparison.Ordinal))
                {
                    _state = ManagedServerState.Starting;
                    _detail = "";
                    stageAtExit = "STARTING_SERVER";
                    stageLog = "managed server stage: STARTING_SERVER";
                }
                else if (line.Contains("[SA_PROGRESS]", StringComparison.Ordinal))
                {
                    int idx = line.IndexOf("[SA_PROGRESS]", StringComparison.Ordinal);
                    string prog = idx >= 0 ? line.Substring(idx + "[SA_PROGRESS]".Length).Trim() : "";
                    if (prog.Length > 96)
                    {
                        prog = prog.Substring(0, 96) + "…";
                    }
                    if (prog.Length > 0 && _state is ManagedServerState.InstallingPython
                        or ManagedServerState.CreatingVenv
                        or ManagedServerState.InstallingDeps
                        or ManagedServerState.Starting)
                    {
                        _detail = prog;
                        stageLog = "managed server progress: " + prog;
                    }
                }
                else if (line.Contains("[SA_STAGE] READY", StringComparison.Ordinal) || line.Contains("listening on tcp://", StringComparison.Ordinal))
                {
                    _state = ManagedServerState.Running;
                    _detail = "";
                    _crashCount = 0;
                    stageAtExit = "READY";
                    stageLog = "managed server stage: READY";
                }
                else if (line.Contains("[SA_STAGE] NO_PYTHON", StringComparison.Ordinal))
                {
                    stageAtExit = "NO_PYTHON";
                    _state = ManagedServerState.NoPython;
                }
                else if (line.Contains("[SA_STAGE] NO_MODELS", StringComparison.Ordinal))
                {
                    stageAtExit = "NO_MODELS";
                    _state = ManagedServerState.WaitingForModels;
                }
                else if (line.Contains("[SA_STAGE] INSTALL_FAILED", StringComparison.Ordinal))
                {
                    stageAtExit = "INSTALL_FAILED";
                    _state = ManagedServerState.InstallFailed;
                }
                else if (isErr || line.Contains("ERROR", StringComparison.OrdinalIgnoreCase) || line.Contains("Error:", StringComparison.Ordinal))
                {
                    string trimmed = line.Trim();
                    if (trimmed.Length > 0 && !trimmed.StartsWith("Traceback", StringComparison.Ordinal))
                    {
                        lastErrLine = trimmed.Length > 140 ? trimmed.Substring(0, 140) + "..." : trimmed;
                    }
                }
            }
            if (stageLog != null)
            {
                Log.Info(stageLog);
            }
        }

        TaskCompletionSource<bool> outEof = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> errEof = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Process proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) outEof.TrySetResult(true);
            else HandleLine(e.Data, isErr: false);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) errEof.TrySetResult(true);
            else HandleLine(e.Data, isErr: true);
        };

        bool started = false;
        try
        {
            if (_stopRequested || _restartRequested || !_cfg.AutoManageServer)
            {
                return;
            }

            if (!proc.Start())
            {
                _state = ManagedServerState.Failed;
                _detail = "process failed to start";
                return;
            }
            started = true;
            TryAssignToJobObject(proc);

            bool cancelledEarly;
            lock (_lock)
            {
                cancelledEarly = _stopRequested || _restartRequested || !_cfg.AutoManageServer;
                if (!cancelledEarly)
                {
                    _proc = proc;
                }
            }
            if (cancelledEarly)
            {
                TryKillProcessTree(proc);
                return;
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            while (!_stopRequested && !_restartRequested && _cfg.AutoManageServer && !proc.HasExited)
            {
                if (proc.WaitForExit(400))
                {
                    break;
                }
            }

            if (_stopRequested || _restartRequested || !_cfg.AutoManageServer)
            {
                TryKillProcessTree(proc);
                try { proc.WaitForExit(2000); } catch { }
                if (!_cfg.AutoManageServer && !_stopRequested)
                {
                    lock (_lock)
                    {
                        _state = ManagedServerState.Disabled;
                        _detail = "";
                        _crashCount = 0;
                    }
                }
                return;
            }

            // Flush async stdout/stderr callbacks before inspecting [SA_STAGE] / lastErrLine or closing boot log.
            try
            {
                if (Task.WhenAll(outEof.Task, errEof.Task).Wait(2000))
                {
                    proc.WaitForExit();
                }
            }
            catch { }

            int code = proc.ExitCode;
            string stage;
            string err;
            lock (_lock)
            {
                if (_stopRequested || _restartRequested || !_cfg.AutoManageServer)
                {
                    if (!_cfg.AutoManageServer && !_stopRequested)
                    {
                        _state = ManagedServerState.Disabled;
                        _detail = "";
                        _crashCount = 0;
                    }
                    return;
                }
                stage = stageAtExit;
                err = lastErrLine;
            }

            bool externalOnPort = code == 3 && IsPortReachable(_cfg.ServerHost, _cfg.ServerPort);
            Log.Warn($"managed server process exited with code {code} (stage={stage}, err={err})");

            lock (_lock)
            {
                if (_stopRequested || _restartRequested || !_cfg.AutoManageServer)
                {
                    if (!_cfg.AutoManageServer && !_stopRequested)
                    {
                        _state = ManagedServerState.Disabled;
                        _detail = "";
                        _crashCount = 0;
                    }
                    return;
                }
                if (stage == "NO_PYTHON")
                {
                    _state = ManagedServerState.NoPython;
                    _detail = "Python 3.10+ not found";
                }
                else if (stage == "NO_MODELS")
                {
                    _state = ManagedServerState.WaitingForModels;
                    _detail = ModelsDir;
                }
                else if (stage == "INSTALL_FAILED")
                {
                    _state = ManagedServerState.InstallFailed;
                    _detail = string.IsNullOrEmpty(err) ? "pip install failed" : err;
                }
                else if (externalOnPort)
                {
                    _state = ManagedServerState.ExternalRunning;
                    _detail = "";
                    _crashCount = 0;
                }
                else
                {
                    _state = ManagedServerState.Failed;
                    _detail = string.IsNullOrEmpty(err) ? $"exit code {code}" : err;
                }
            }
        }
        finally
        {
            if (started)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(2000);
                    }
                }
                catch { }
            }
            lock (_lock)
            {
                if (ReferenceEquals(_proc, proc))
                {
                    _proc = null;
                }
                CloseBootLogLocked();
            }
            try { proc.Dispose(); } catch { }
        }
    }

    private void TryAssignToJobObject(Process proc)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            lock (_lock)
            {
                if (_stopRequested) return;
                if (_jobHandle == IntPtr.Zero && !_jobInitAttempted)
                {
                    _jobInitAttempted = true;
                    IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
                    if (job != IntPtr.Zero)
                    {
                        JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                        {
                            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                            {
                                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
                            },
                        };
                        uint sz = (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                        if (SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, sz))
                        {
                            _jobHandle = job;
                        }
                        else
                        {
                            int winErr = Marshal.GetLastWin32Error();
                            CloseHandle(job);
                            Log.Warn($"managed server: SetInformationJobObject failed (win32={winErr}); relying on parent-pid watchdog");
                        }
                    }
                    else
                    {
                        int winErr = Marshal.GetLastWin32Error();
                        Log.Warn($"managed server: CreateJobObjectW failed (win32={winErr}); relying on parent-pid watchdog");
                    }
                }
                if (_jobHandle != IntPtr.Zero && !AssignProcessToJobObject(_jobHandle, proc.Handle))
                {
                    int winErr = Marshal.GetLastWin32Error();
                    Log.Warn($"managed server: AssignProcessToJobObject failed (win32={winErr}); relying on parent-pid watchdog");
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn("managed server: Windows Job Object assignment skipped: " + e.Message);
        }
    }

    private void CloseJobObjectLocked()
    {
        if (!OperatingSystem.IsWindows() || _jobHandle == IntPtr.Zero) return;
        IntPtr h = _jobHandle;
        _jobHandle = IntPtr.Zero;
        try { CloseHandle(h); } catch { }
    }

    private static void TryKillProcessTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch { }
    }

    private void TrySignalKillOwnedLocked()
    {
        if (_proc == null) return;
        try
        {
            if (!_proc.HasExited)
            {
                Log.Info($"managed server: signaling termination of owned process tree (pid={_proc.Id})");
                _proc.Kill(entireProcessTree: true);
            }
        }
        catch (Exception e)
        {
            Log.Warn("managed server: kill signal error (safe to ignore if already exited): " + e.Message);
        }
    }

    private void CloseBootLogLocked()
    {
        if (_bootLog == null) return;
        try { _bootLog.Dispose(); } catch { }
        _bootLog = null;
    }
}
