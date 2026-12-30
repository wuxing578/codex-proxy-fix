using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

[assembly: AssemblyTitle("Codex 智能连接助手")]
[assembly: AssemblyDescription("解决 Windows 下 Codex 反复提示重新连接的代理诊断与修复工具")]
[assembly: AssemblyProduct("Codex 智能连接助手")]
[assembly: AssemblyVersion("2.3.0.0")]
[assembly: AssemblyFileVersion("2.3.0.0")]

namespace CodexProxyFix
{
    public class ProxyLineMatch
    {
        public int Start;
        public int Size;
        public string Left;
        public string Val;
        public string Tail;
        public string NewLine;
    }

    public class ProxyEnvInfo
    {
        public bool SystemProxyEnabled;
        public bool PacEnabled;
        public string PacUrl;
        public string ProxyHost;
        public int ProxyPort;
        public string RawProxyServer;
        public bool PortReachable;
        public List<string> ConflictEnvVars = new List<string>();
    }

    public class CodexEnvInfo
    {
        public string CodexBin;
        public string Version;
        public string FeatureLine;
        public bool FeatureSupported;
        public bool FeatureEnabled;
        public bool IsRunning;
        public bool HasBackup;
        public string RootDir;
        public string ConfigFile;
        public string BackupFile;
        public string StampFile;
    }

    public class DoctorResult
    {
        public int ExitCode;
        public string Output;
        public bool ReachabilityOk;
        public bool WebSocketOk;
        public bool HasFail;
        public double ElapsedSeconds;
        public bool Passed
        {
            get { return ExitCode == 0 && ReachabilityOk && WebSocketOk && !HasFail; }
        }
    }

    public class ProcessRunResult
    {
        public int ExitCode;
        public string StdOut;
        public string StdErr;
    }

    public static class CoreLogic
    {
        private static readonly UTF8Encoding StrictUtf8NoBom = new UTF8Encoding(false, true);

        public static string GetCodexRoot()
        {
            string envHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (!string.IsNullOrEmpty(envHome))
            {
                if (!Regex.IsMatch(envHome, @"^(?:[A-Za-z]:[\\/]|\\\\)"))
                {
                    throw new InvalidOperationException("请将环境变量 CODEX_HOME 设为绝对路径。");
                }
                return envHome;
            }
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return System.IO.Path.Combine(userProfile, ".codex");
        }

        public static string GetDigest(string path)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(File.ReadAllBytes(path));
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        public static bool IsReparsePoint(string path)
        {
            if (!File.Exists(path)) return false;
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }

        public static bool IsReadOnly(string path)
        {
            if (!File.Exists(path)) return false;
            return (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0;
        }

        public static bool TryCloseCodexProcesses()
        {
            try
            {
                Process[] procs = Process.GetProcessesByName("codex");
                if (procs == null || procs.Length == 0) return true;
                foreach (Process p in procs)
                {
                    try
                    {
                        if (!p.HasExited)
                        {
                            if (!p.CloseMainWindow())
                            {
                                p.Kill();
                            }
                        }
                    }
                    catch { }
                }

                for (int i = 0; i < 15; i++)
                {
                    Thread.Sleep(200);
                    Process[] left = Process.GetProcessesByName("codex");
                    if (left == null || left.Length == 0) return true;
                }

                foreach (Process p in Process.GetProcessesByName("codex"))
                {
                    try { if (!p.HasExited) p.Kill(); } catch { }
                }
                Thread.Sleep(300);
                Process[] finalLeft = Process.GetProcessesByName("codex");
                return finalLeft == null || finalLeft.Length == 0;
            }
            catch
            {
                return false;
            }
        }

        public static ProxyLineMatch FindProxyLine(string body)
        {
            string section = "root";
            ProxyLineMatch hit = null;
            MatchCollection lines = Regex.Matches(body, @"[^\n]+(?:\n|$)|\n");

            foreach (Match line in lines)
            {
                string s = line.Value;
                if (Regex.IsMatch(s, @"^\s*#")) continue;
                if (s.Contains("\"\"\"") || s.Contains("'''"))
                {
                    throw new InvalidOperationException("config.toml 含多行字符串，为防止误改已停止写入。");
                }
                if (Regex.IsMatch(s, @"^\s*\["))
                {
                    section = "other";
                    if (Regex.IsMatch(s, @"^\s*\[\s*(?:features|""features""|'features')\s*\]\s*(?:#.*)?\s*$"))
                    {
                        section = "features";
                    }
                    continue;
                }
                if (section == "other") continue;

                string prefix = @"[ \t]*";
                if (section == "root")
                {
                    if (Regex.IsMatch(s, @"^\s*(?:features|""features""|'features')\s*="))
                    {
                        throw new InvalidOperationException("config.toml 使用了内联 features 表，暂不自动修改。");
                    }
                    prefix += @"(?:features|""features""|'features')\s*\.\s*";
                }

                string keyPattern = @"^(" + prefix + @"(?:respect_system_proxy|""respect_system_proxy""|'respect_system_proxy')\s*=\s*)";
                if (Regex.IsMatch(s, keyPattern))
                {
                    Match full = Regex.Match(s, keyPattern + @"(true|false)([ \t]*(?:#[^\r\n]*)?)(\r?\n)?$");
                    if (hit != null || !full.Success)
                    {
                        throw new InvalidOperationException("config.toml 中 respect_system_proxy 重复或格式异常，已停止写入。");
                    }
                    hit = new ProxyLineMatch
                    {
                        Start = line.Index,
                        Size = s.Length,
                        Left = full.Groups[1].Value,
                        Val = full.Groups[2].Value,
                        Tail = full.Groups[3].Value,
                        NewLine = full.Groups[4].Value
                    };
                }
            }
            return hit;
        }

        public static ProxyEnvInfo InspectProxy()
        {
            ProxyEnvInfo info = new ProxyEnvInfo();
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
            {
                if (key != null)
                {
                    object enableObj = key.GetValue("ProxyEnable");
                    info.SystemProxyEnabled = (enableObj != null && Convert.ToInt32(enableObj) == 1);

                    object pacObj = key.GetValue("AutoConfigURL");
                    if (pacObj != null && !string.IsNullOrWhiteSpace(pacObj.ToString()))
                    {
                        info.PacEnabled = true;
                        info.PacUrl = pacObj.ToString().Trim();
                    }

                    object serverObj = key.GetValue("ProxyServer");
                    info.RawProxyServer = serverObj != null ? serverObj.ToString().Trim() : "";
                }
            }

            if (info.SystemProxyEnabled && !string.IsNullOrEmpty(info.RawProxyServer))
            {
                string candidate = info.RawProxyServer;
                if (candidate.Contains("="))
                {
                    string[] parts = candidate.Split(';');
                    foreach (string part in parts)
                    {
                        string p = part.Trim();
                        if (p.StartsWith("https=", StringComparison.OrdinalIgnoreCase) || p.StartsWith("http=", StringComparison.OrdinalIgnoreCase))
                        {
                            candidate = p.Substring(p.IndexOf('=') + 1).Trim();
                            break;
                        }
                    }
                }

                Match m = Regex.Match(candidate, @"^(?:https?://)?(127\.0\.0\.1|localhost):(\d{1,5})$", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    info.ProxyHost = m.Groups[1].Value.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1" : m.Groups[1].Value;
                    int port;
                    if (int.TryParse(m.Groups[2].Value, out port) && port > 0 && port <= 65535)
                    {
                        info.ProxyPort = port;
                        info.PortReachable = TestTcpPort(info.ProxyHost, port, 1500);
                    }
                }
            }

            string[] envNames = new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" };
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in envNames)
            {
                string val = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrWhiteSpace(val) && !seen.Contains(name))
                {
                    seen.Add(name);
                    info.ConflictEnvVars.Add(name + "=" + val);
                }
            }

            return info;
        }

        private static bool TestTcpPort(string host, int port, int timeoutMs)
        {
            try
            {
                using (TcpClient client = new TcpClient())
                {
                    IAsyncResult ar = client.BeginConnect(host, port, null, null);
                    bool success = ar.AsyncWaitHandle.WaitOne(timeoutMs, false);
                    if (!success) return false;
                    client.EndConnect(ar);
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        public static ProcessRunResult RunHiddenProcess(string fileName, string arguments, int timeoutMs)
        {
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using (Process proc = new Process())
            {
                proc.StartInfo = psi;
                StringBuilder sbOut = new StringBuilder();
                StringBuilder sbErr = new StringBuilder();

                proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) sbOut.AppendLine(e.Data);
                };
                proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) sbErr.AppendLine(e.Data);
                };

                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                if (!proc.WaitForExit(timeoutMs))
                {
                    try { proc.Kill(); } catch { }
                    return new ProcessRunResult { ExitCode = -1, StdOut = sbOut.ToString(), StdErr = "命令执行超时。" };
                }

                proc.WaitForExit();
                return new ProcessRunResult
                {
                    ExitCode = proc.ExitCode,
                    StdOut = sbOut.ToString(),
                    StdErr = sbErr.ToString()
                };
            }
        }

        public static string GetCodexFeatureLine(string binPath)
        {
            ProcessRunResult res = RunHiddenProcess(binPath, "features list", 10000);
            if (res.ExitCode != 0) return null;

            string[] lines = res.StdOut.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                if (Regex.IsMatch(line, @"^respect_system_proxy\s+") && !Regex.IsMatch(line, @"removed|deprecated", RegexOptions.IgnoreCase))
                {
                    return line.Trim();
                }
            }
            return null;
        }

        public static CodexEnvInfo InspectCodex()
        {
            CodexEnvInfo info = new CodexEnvInfo();
            info.RootDir = GetCodexRoot();
            info.ConfigFile = System.IO.Path.Combine(info.RootDir, "config.toml");
            info.BackupFile = System.IO.Path.Combine(info.RootDir, "clash-before.bak");
            info.StampFile = System.IO.Path.Combine(info.RootDir, "clash-after.sha256");
            info.HasBackup = File.Exists(info.BackupFile) && File.Exists(info.StampFile);

            try
            {
                Process[] procs = Process.GetProcessesByName("codex");
                info.IsRunning = procs != null && procs.Length > 0;
            }
            catch
            {
                info.IsRunning = false;
            }

            List<string> candidates = new List<string>();
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string binDir = System.IO.Path.Combine(localAppData, @"OpenAI\Codex\bin");

            if (Directory.Exists(binDir))
            {
                try
                {
                    var subBins = Directory.GetDirectories(binDir)
                        .Select(d => System.IO.Path.Combine(d, "codex.exe"))
                        .Where(File.Exists)
                        .OrderByDescending(f => File.GetLastWriteTimeUtc(f));
                    candidates.AddRange(subBins);
                }
                catch { }
                candidates.Add(System.IO.Path.Combine(binDir, "codex.exe"));
            }

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    string p = System.IO.Path.Combine(dir.Trim(), "codex.exe");
                    if (File.Exists(p)) candidates.Add(p);
                }
                catch { }
            }

            HashSet<string> checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string bin in candidates)
            {
                if (string.IsNullOrEmpty(bin) || !File.Exists(bin) || checkedPaths.Contains(bin)) continue;
                checkedPaths.Add(bin);
                try
                {
                    string feat = GetCodexFeatureLine(bin);
                    if (!string.IsNullOrEmpty(feat))
                    {
                        info.CodexBin = bin;
                        info.FeatureLine = feat;
                        info.FeatureSupported = true;
                        info.FeatureEnabled = Regex.IsMatch(feat, @"true\s*$");
                        break;
                    }
                    else if (string.IsNullOrEmpty(info.CodexBin))
                    {
                        info.CodexBin = bin;
                    }
                }
                catch { }
            }

            if (!info.FeatureSupported)
            {
                try
                {
                    ProcessRunResult appx = RunHiddenProcess("powershell.exe",
                        "-NoProfile -Command \"(Get-AppxPackage -Name 'OpenAI.Codex' -ErrorAction SilentlyContinue).InstallLocation\"", 6000);
                    if (appx.ExitCode == 0 && !string.IsNullOrWhiteSpace(appx.StdOut))
                    {
                        foreach (string line in appx.StdOut.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string p = System.IO.Path.Combine(line.Trim(), @"app\resources\codex.exe");
                            if (File.Exists(p) && !checkedPaths.Contains(p))
                            {
                                string feat = GetCodexFeatureLine(p);
                                if (!string.IsNullOrEmpty(feat))
                                {
                                    info.CodexBin = p;
                                    info.FeatureLine = feat;
                                    info.FeatureSupported = true;
                                    info.FeatureEnabled = Regex.IsMatch(feat, @"true\s*$");
                                    break;
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            if (!string.IsNullOrEmpty(info.CodexBin))
            {
                try
                {
                    ProcessRunResult ver = RunHiddenProcess(info.CodexBin, "--version", 5000);
                    if (ver.ExitCode == 0)
                    {
                        info.Version = Regex.Replace(ver.StdOut.Trim(), @"^codex-cli\s+", "v", RegexOptions.IgnoreCase);
                    }
                }
                catch { }
            }

            return info;
        }

        public static DoctorResult RunDoctor(string binPath, bool tempEnableProxy)
        {
            string args = "doctor --network-only --summary --ascii --no-color";
            if (tempEnableProxy)
            {
                args += " --enable respect_system_proxy";
            }

            Stopwatch sw = Stopwatch.StartNew();
            ProcessRunResult res = RunHiddenProcess(binPath, args, 35000);
            sw.Stop();
            string combined = (res.StdOut + "\n" + res.StdErr).Trim();
            DoctorResult dr = new DoctorResult
            {
                ExitCode = res.ExitCode,
                Output = combined,
                ElapsedSeconds = sw.Elapsed.TotalSeconds,
                ReachabilityOk = Regex.IsMatch(combined, @"\[ok\]\s+reachability", RegexOptions.IgnoreCase),
                WebSocketOk = Regex.IsMatch(combined, @"\[ok\]\s+websocket\s+connected", RegexOptions.IgnoreCase),
                HasFail = Regex.IsMatch(combined, @"\[fail\]", RegexOptions.IgnoreCase)
            };
            return dr;
        }

        public static string SanitizeLog(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string result = raw;
            if (!string.IsNullOrEmpty(userProfile))
            {
                result = Regex.Replace(result, Regex.Escape(userProfile), "%USERPROFILE%", RegexOptions.IgnoreCase);
            }
            string userName = Environment.UserName;
            if (!string.IsNullOrEmpty(userName) && userName.Length >= 2)
            {
                result = Regex.Replace(result, @"\\Users\\" + Regex.Escape(userName) + @"(?=\\|$|\s)", @"\Users\<USER>", RegexOptions.IgnoreCase);
            }
            return result;
        }

        public static void BackupAndEnable(CodexEnvInfo env, Action<string> log)
        {
            if (File.Exists(env.BackupFile) || File.Exists(env.StampFile))
            {
                throw new InvalidOperationException("已存在历史备份文件，为避免覆盖原备份已停止写入。请先还原或手动清理备份。");
            }

            string kind = "existing";
            if (File.Exists(env.ConfigFile))
            {
                if (IsReparsePoint(env.ConfigFile)) throw new InvalidOperationException("config.toml 是符号链接，请人工处理。");
                if (IsReadOnly(env.ConfigFile)) throw new InvalidOperationException("config.toml 为只读文件，无法写入。");

                string initialHash = GetDigest(env.ConfigFile);
                string raw = StrictUtf8NoBom.GetString(File.ReadAllBytes(env.ConfigFile)).TrimStart('\uFEFF');
                ProxyLineMatch prev = FindProxyLine(raw);
                if (prev != null && prev.Val == "true")
                {
                    throw new InvalidOperationException("config.toml 中已启用 respect_system_proxy，当前生效值可能被其他配置覆盖。");
                }

                File.Copy(env.ConfigFile, env.BackupFile, false);
                if (GetDigest(env.BackupFile) != initialHash)
                {
                    throw new InvalidOperationException("备份期间 config.toml 发生变化，已中止写入。请先退出 Codex。");
                }
            }
            else
            {
                kind = "new";
                Directory.CreateDirectory(env.RootDir);
                using (FileStream fs = File.Open(env.BackupFile, FileMode.CreateNew)) { }
            }

            string snapshot = GetDigest(env.BackupFile);
            File.WriteAllLines(env.StampFile, new[] { "v2:" + snapshot, kind }, Encoding.ASCII);

            if ((kind == "existing" && GetDigest(env.ConfigFile) != snapshot) ||
                (kind == "new" && File.Exists(env.ConfigFile)))
            {
                throw new InvalidOperationException("写入前检测到配置文件变化，已中止操作。");
            }

            log("正在执行: codex features enable respect_system_proxy");
            ProcessRunResult res = RunHiddenProcess(env.CodexBin, "features enable respect_system_proxy", 15000);
            if (res.ExitCode != 0)
            {
                bool unchanged = (!File.Exists(env.ConfigFile) && kind == "new") ||
                                 (File.Exists(env.ConfigFile) && GetDigest(env.ConfigFile) == snapshot);
                if (unchanged)
                {
                    TryDelete(env.StampFile);
                    TryDelete(env.BackupFile);
                    throw new InvalidOperationException("写入失败（配置未改动），请更新 Codex 并检查文件权限。");
                }
                throw new InvalidOperationException("写入命令返回错误，已保留备份文件: " + env.BackupFile);
            }

            string afterFeat = GetCodexFeatureLine(env.CodexBin);
            if (string.IsNullOrEmpty(afterFeat) || !Regex.IsMatch(afterFeat, @"true\s*$"))
            {
                log("二次验证未生效，正在自动回滚...");
                RestoreCodex(env);
                throw new InvalidOperationException("启用后二次校验未生效，已自动回滚原配置。");
            }
        }

        public static void RestoreCodex(CodexEnvInfo env)
        {
            string[] required = new[] { env.ConfigFile, env.BackupFile, env.StampFile };
            foreach (string p in required)
            {
                if (!File.Exists(p) || IsReparsePoint(p))
                {
                    throw new InvalidOperationException("缺少配置文件或恢复记录，或文件为符号链接，未执行恢复。");
                }
            }

            string[] state = File.ReadAllLines(env.StampFile);
            if (state.Length != 2 ||
                !Regex.IsMatch(state[0], @"^(v2:)?[a-f0-9]{64}$", RegexOptions.IgnoreCase) ||
                (state[1] != "existing" && state[1] != "new"))
            {
                throw new InvalidOperationException("备份校验记录格式异常，未执行恢复。");
            }

            if (state[0].StartsWith("v2:", StringComparison.OrdinalIgnoreCase))
            {
                string expected = "v2:" + GetDigest(env.BackupFile);
                if (!string.Equals(state[0], expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("备份文件已被修改（SHA-256 不匹配），未执行恢复。");
                }
            }

            if (IsReadOnly(env.ConfigFile))
            {
                throw new InvalidOperationException("config.toml 为只读文件，无法恢复。");
            }

            string hashBefore = GetDigest(env.ConfigFile);
            string raw = StrictUtf8NoBom.GetString(File.ReadAllBytes(env.ConfigFile));
            string bom = raw.StartsWith("\uFEFF", StringComparison.Ordinal) ? "\uFEFF" : "";
            string body = raw.Substring(bom.Length);

            string backupRaw = StrictUtf8NoBom.GetString(File.ReadAllBytes(env.BackupFile)).TrimStart('\uFEFF');
            ProxyLineMatch oldMatch = FindProxyLine(backupRaw);
            ProxyLineMatch nowMatch = FindProxyLine(body);

            if (nowMatch == null || nowMatch.Val != "true")
            {
                throw new InvalidOperationException("当前 config.toml 中没有启用的 respect_system_proxy 项，无需覆盖（已保留备份）。");
            }

            string replacement = "";
            if (oldMatch != null)
            {
                replacement = nowMatch.Left + oldMatch.Val + nowMatch.Tail + nowMatch.NewLine;
            }
            else if (nowMatch.Tail.Contains("#"))
            {
                string indent = Regex.Match(nowMatch.Left, @"^\s*").Value;
                replacement = indent + nowMatch.Tail.TrimStart() + nowMatch.NewLine;
            }

            string updated = bom + body.Remove(nowMatch.Start, nowMatch.Size).Insert(nowMatch.Start, replacement);
            string tmp = System.IO.Path.Combine(env.RootDir, System.IO.Path.GetRandomFileName());
            string oldTmp = tmp + ".old";

            try
            {
                File.WriteAllBytes(tmp, StrictUtf8NoBom.GetBytes(updated));
                if (GetDigest(env.ConfigFile) != hashBefore)
                {
                    throw new InvalidOperationException("恢复前检测到 config.toml 正在变化，请退出 Codex 后重试。");
                }
                File.Replace(tmp, env.ConfigFile, oldTmp);
                TryDelete(oldTmp);
            }
            finally
            {
                TryDelete(tmp);
            }

            TryDelete(env.StampFile);
            TryDelete(env.BackupFile);
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
    }

    public class MainWindow : Window
    {
        private bool _isDark;
        private bool _isBusy;
        private bool _logVisible;
        private CodexEnvInfo _codexEnv;
        private ProxyEnvInfo _proxyEnv;

        private DispatcherTimer _elapsedTimer;
        private DateTime _busyStart;
        private string _busyStatusPrefix = "正在处理";

        // UI Controls
        private Border _rootCard;
        private Border _titleBar;
        private Border _logoBox;
        private Ellipse _permDot;
        private Border _topoCard;
        private Border _insightCard;
        private Border _logCard;
        private Border _footerBar;
        private Border _badgePerm;
        private ProgressBar _busyBar;

        private Ellipse _n1Dot, _n2Dot, _n3Dot;
        private TextBlock _n1Sub, _n2Sub, _n3Sub;
        private Line _line1, _line2;
        private TextBlock _l1Tag, _l2Tag;

        private Border _insightBadgeBg;
        private TextBlock _insightBadgeText, _insightTitle, _insightDesc;
        private string _lastInsightKind = "accent";

        private Border[] _chkCards = new Border[4];
        private TextBlock[] _chkIcons = new TextBlock[4];
        private TextBlock[] _chkTexts = new TextBlock[4];

        private Button _btnFix, _btnTest, _btnStable, _btnUndo, _btnLog, _btnCopyLog, _btnRefresh, _btnTheme, _btnOpenDir;
        private TextBox _logBox;
        private TextBlock _footerStatus;

        private readonly StringBuilder _logBuffer = new StringBuilder();

        // Theme Brushes
        private SolidColorBrush _bgWindow;
        private SolidColorBrush _bgSurface;
        private SolidColorBrush _bgSubtle;
        private SolidColorBrush _borderBrush;
        private SolidColorBrush _fgPrimary;
        private SolidColorBrush _fgMuted;
        private SolidColorBrush _accentBrush;
        private SolidColorBrush _successBrush;
        private SolidColorBrush _warningBrush;
        private SolidColorBrush _errorBrush;

        public MainWindow()
        {
            _isDark = DetectSystemDarkTheme();
            Title = "Codex 智能连接助手";
            Width = 660;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI, sans-serif");
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

            _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _elapsedTimer.Tick += delegate
            {
                if (_isBusy)
                {
                    int sec = (int)Math.Max(0, (DateTime.Now - _busyStart).TotalSeconds);
                    _footerStatus.Text = string.Format("{0}（已耗时 {1}s）", _busyStatusPrefix, sec);
                }
            };

            InitBrushes();
            BuildUi();
            ApplyTheme();

            Loaded += delegate { RefreshEnvironmentAsync(); };
        }

        private static bool DetectSystemDarkTheme()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("AppsUseLightTheme");
                        if (val != null) return Convert.ToInt32(val) == 0;
                    }
                }
            }
            catch { }
            return false;
        }

        private static SolidColorBrush Hex(string hex)
        {
            return (SolidColorBrush)(new BrushConverter().ConvertFrom(hex));
        }

        private void InitBrushes()
        {
            if (_isDark)
            {
                _bgWindow = Hex("#14171C");
                _bgSurface = Hex("#1B1F27");
                _bgSubtle = Hex("#101318");
                _borderBrush = Hex("#2B313C");
                _fgPrimary = Hex("#F3F5F8");
                _fgMuted = Hex("#9AA4B2");
                _accentBrush = Hex("#5E81F4");
                _successBrush = Hex("#22C55E");
                _warningBrush = Hex("#F59E0B");
                _errorBrush = Hex("#EF4444");
            }
            else
            {
                _bgWindow = Hex("#FFFFFF");
                _bgSurface = Hex("#F7F9FC");
                _bgSubtle = Hex("#F1F4F9");
                _borderBrush = Hex("#E2E8F0");
                _fgPrimary = Hex("#0F172A");
                _fgMuted = Hex("#64748B");
                _accentBrush = Hex("#2563EB");
                _successBrush = Hex("#16A34A");
                _warningBrush = Hex("#D97706");
                _errorBrush = Hex("#DC2626");
            }
        }

        private void BuildUi()
        {
            Grid outer = new Grid { Margin = new Thickness(14) };

            _rootCard = new Border
            {
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1),
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 22,
                    ShadowDepth = 4,
                    Opacity = 0.25,
                    Color = Colors.Black
                }
            };

            StackPanel mainStack = new StackPanel();

            // 1. Title Bar
            _titleBar = new Border
            {
                CornerRadius = new CornerRadius(14, 14, 0, 0),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(16, 10, 12, 10)
            };
            _titleBar.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.LeftButton == MouseButtonState.Pressed) DragMove();
            };

            DockPanel titleDock = new DockPanel();

            StackPanel winBtns = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(winBtns, Dock.Right);

            _btnRefresh = MakeIconBtn("↻", "重新检测环境");
            _btnRefresh.Click += delegate { if (!_isBusy) RefreshEnvironmentAsync(); };

            _btnTheme = MakeIconBtn(_isDark ? "☀" : "☾", "切换深色/浅色主题");
            _btnTheme.Click += delegate
            {
                _isDark = !_isDark;
                _btnTheme.Content = _isDark ? "☀" : "☾";
                InitBrushes();
                ApplyTheme();
                if (_codexEnv != null && _proxyEnv != null && !_isBusy)
                {
                    RenderEnvSnapshot(false);
                }
            };

            Button btnMin = MakeIconBtn("─", "最小化");
            btnMin.Click += delegate { WindowState = WindowState.Minimized; };

            Button btnClose = MakeIconBtn("✕", "关闭");
            btnClose.Click += delegate { Close(); };

            winBtns.Children.Add(_btnRefresh);
            winBtns.Children.Add(_btnTheme);
            winBtns.Children.Add(btnMin);
            winBtns.Children.Add(btnClose);
            titleDock.Children.Add(winBtns);

            StackPanel titleLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _logoBox = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(6),
                Background = _accentBrush,
                Margin = new Thickness(0, 0, 8, 0),
                Child = new TextBlock
                {
                    Text = "✦",
                    Foreground = Brushes.White,
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            TextBlock titleText = new TextBlock
            {
                Text = "Codex 智能连接助手",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            _badgePerm = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            StackPanel badgeStack = new StackPanel { Orientation = Orientation.Horizontal };
            _permDot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = _successBrush,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            badgeStack.Children.Add(_permDot);
            badgeStack.Children.Add(new TextBlock
            {
                Text = "普通用户权限 · 原生零依赖",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            });
            _badgePerm.Child = badgeStack;

            titleLeft.Children.Add(_logoBox);
            titleLeft.Children.Add(titleText);
            titleLeft.Children.Add(_badgePerm);
            titleDock.Children.Add(titleLeft);
            _titleBar.Child = titleDock;
            mainStack.Children.Add(_titleBar);

            // Indeterminate slim progress bar right below title bar
            _busyBar = new ProgressBar
            {
                Height = 3,
                IsIndeterminate = true,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Visibility = Visibility.Collapsed
            };
            mainStack.Children.Add(_busyBar);

            // 2. Body
            StackPanel body = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };

            // 2a. 3-Node Topology Card
            _topoCard = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 12)
            };

            Grid topoGrid = new Grid();
            topoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
            topoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
            topoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });

            UIElement node1 = MakeTopoNode("Codex 客户端", "检测中...", out _n1Dot, out _n1Sub);
            UIElement link1 = MakeTopoLink("待检测", out _line1, out _l1Tag);
            UIElement node2 = MakeTopoNode("本地代理", "检测中...", out _n2Dot, out _n2Sub);
            UIElement link2 = MakeTopoLink("WebSocket", out _line2, out _l2Tag);
            UIElement node3 = MakeTopoNode("OpenAI 服务", "待验证", out _n3Dot, out _n3Sub);

            Grid.SetColumn(node1, 0);
            Grid.SetColumn(link1, 1);
            Grid.SetColumn(node2, 2);
            Grid.SetColumn(link2, 3);
            Grid.SetColumn(node3, 4);

            topoGrid.Children.Add(node1);
            topoGrid.Children.Add(link1);
            topoGrid.Children.Add(node2);
            topoGrid.Children.Add(link2);
            topoGrid.Children.Add(node3);
            _topoCard.Child = topoGrid;
            body.Children.Add(_topoCard);

            // 2b. Smart Insight Card
            _insightCard = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 12)
            };
            DockPanel insightDock = new DockPanel();
            _insightBadgeBg = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Margin = new Thickness(0, 1, 10, 0),
                VerticalAlignment = VerticalAlignment.Top
            };
            _insightBadgeText = new TextBlock
            {
                Text = "i",
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _insightBadgeBg.Child = _insightBadgeText;
            DockPanel.SetDock(_insightBadgeBg, Dock.Left);
            insightDock.Children.Add(_insightBadgeBg);

            StackPanel insightTextStack = new StackPanel();
            _insightTitle = new TextBlock
            {
                Text = "正在扫描本地代理与 Codex 环境...",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            };
            _insightDesc = new TextBlock
            {
                Text = "工具会先通过官方 codex doctor 验证 HTTP 与 WebSocket 连通性，通过后才安全备份并启用开关。",
                FontSize = 12,
                Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };
            insightTextStack.Children.Add(_insightTitle);
            insightTextStack.Children.Add(_insightDesc);
            insightDock.Children.Add(insightTextStack);
            _insightCard.Child = insightDock;
            body.Children.Add(_insightCard);

            // 2c. 4 Progress Cards
            Grid chkGrid = new Grid { Margin = new Thickness(0, 0, 0, 14) };
            string[] chkLabels = new[] { "环境与端口", "原链路诊断", "代理 WS 验证", "备份与生效" };
            for (int i = 0; i < 4; i++)
            {
                chkGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Border c = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(i == 0 ? 0 : 4, 0, i == 3 ? 0 : 4, 0)
                };
                StackPanel sp = new StackPanel();
                DockPanel head = new DockPanel();
                TextBlock ic = new TextBlock
                {
                    Text = "○",
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                DockPanel.SetDock(ic, Dock.Right);
                head.Children.Add(ic);
                head.Children.Add(new TextBlock
                {
                    Text = chkLabels[i],
                    FontSize = 11,
                    Tag = "muted"
                });
                TextBlock val = new TextBlock
                {
                    Text = "等待中",
                    FontSize = 12,
                    FontWeight = FontWeights.Medium,
                    Margin = new Thickness(0, 4, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                sp.Children.Add(head);
                sp.Children.Add(val);
                c.Child = sp;

                _chkCards[i] = c;
                _chkIcons[i] = ic;
                _chkTexts[i] = val;

                Grid.SetColumn(c, i);
                chkGrid.Children.Add(c);
            }
            body.Children.Add(chkGrid);

            // 2d. Action Buttons Row
            DockPanel actRow = new DockPanel();

            StackPanel rightLinks = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(rightLinks, Dock.Right);

            _btnCopyLog = MakeLinkBtn("复制日志");
            _btnCopyLog.Margin = new Thickness(0, 0, 10, 0);
            _btnCopyLog.ToolTip = "自动隐藏本机用户名后复制到剪贴板";
            _btnCopyLog.Visibility = Visibility.Collapsed;
            _btnCopyLog.Click += delegate
            {
                try
                {
                    Clipboard.SetText(CoreLogic.SanitizeLog(_logBuffer.ToString()));
                    _footerStatus.Text = "已复制脱敏诊断日志到剪贴板（已隐藏用户名）";
                }
                catch { }
            };

            _btnLog = MakeLinkBtn("诊断日志 ▾");
            _btnLog.Click += delegate
            {
                _logVisible = !_logVisible;
                _logCard.Visibility = _logVisible ? Visibility.Visible : Visibility.Collapsed;
                _btnCopyLog.Visibility = _logVisible ? Visibility.Visible : Visibility.Collapsed;
                _btnLog.Content = _logVisible ? "收起日志 ▴" : "诊断日志 ▾";
            };
            rightLinks.Children.Add(_btnCopyLog);
            rightLinks.Children.Add(_btnLog);
            actRow.Children.Add(rightLinks);

            StackPanel leftBtns = new StackPanel { Orientation = Orientation.Horizontal };
            _btnFix = MakeActionBtn("✦ 智能检测并修复", true);
            _btnFix.Click += delegate { RunWorkflowAsync(false); };

            _btnTest = MakeActionBtn("仅诊断", false);
            _btnTest.Margin = new Thickness(8, 0, 0, 0);
            _btnTest.Click += delegate { RunWorkflowAsync(true); };

            _btnStable = MakeActionBtn("稳定性测速", false);
            _btnStable.Margin = new Thickness(8, 0, 0, 0);
            _btnStable.ToolTip = "连续 3 次检测 WebSocket 连通性与延迟，方便对比不同节点稳定性";
            _btnStable.Click += delegate { RunStabilityTestAsync(); };

            _btnUndo = MakeActionBtn("一键还原", false);
            _btnUndo.Margin = new Thickness(8, 0, 0, 0);
            _btnUndo.IsEnabled = false;
            _btnUndo.Click += delegate { RunUndoAsync(); };

            leftBtns.Children.Add(_btnFix);
            leftBtns.Children.Add(_btnTest);
            leftBtns.Children.Add(_btnStable);
            leftBtns.Children.Add(_btnUndo);
            actRow.Children.Add(leftBtns);
            body.Children.Add(actRow);

            // 2e. Collapsible Log Area
            _logCard = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 12, 0, 0),
                Padding = new Thickness(8),
                Visibility = Visibility.Collapsed
            };
            _logBox = new TextBox
            {
                IsReadOnly = true,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
                FontSize = 11.5,
                Height = 135,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            _logCard.Child = _logBox;
            body.Children.Add(_logCard);

            mainStack.Children.Add(body);

            // 3. Footer Bar (clickable config dir shortcut)
            _footerBar = new Border
            {
                CornerRadius = new CornerRadius(0, 0, 14, 14),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(16, 7, 16, 7)
            };
            DockPanel footDock = new DockPanel();

            _btnOpenDir = MakeLinkBtn("打开配置目录 ↗");
            _btnOpenDir.FontSize = 11;
            _btnOpenDir.ToolTip = "在资源管理器中打开 .codex 目录";
            _btnOpenDir.Click += delegate { OpenCodexFolder(); };
            DockPanel.SetDock(_btnOpenDir, Dock.Right);
            footDock.Children.Add(_btnOpenDir);

            _footerStatus = new TextBlock
            {
                Text = "就绪 · 不修改 Clash、注册表或系统代理",
                FontSize = 11,
                Tag = "muted"
            };
            footDock.Children.Add(_footerStatus);
            _footerBar.Child = footDock;
            mainStack.Children.Add(_footerBar);

            _rootCard.Child = mainStack;
            outer.Children.Add(_rootCard);
            Content = outer;
        }

        private void OpenCodexFolder()
        {
            try
            {
                string dir = _codexEnv != null ? _codexEnv.RootDir : CoreLogic.GetCodexRoot();
                string cfg = _codexEnv != null ? _codexEnv.ConfigFile : System.IO.Path.Combine(dir, "config.toml");
                if (File.Exists(cfg))
                {
                    Process.Start("explorer.exe", "/select,\"" + cfg + "\"");
                }
                else if (Directory.Exists(dir))
                {
                    Process.Start("explorer.exe", "\"" + dir + "\"");
                }
                else
                {
                    MessageBox.Show("配置目录尚未创建：\n" + dir, "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("无法打开目录：" + ex.Message, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private UIElement MakeTopoNode(string title, string sub, out Ellipse dot, out TextBlock subBlock)
        {
            StackPanel sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            StackPanel top = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            dot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = _fgMuted,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            top.Children.Add(dot);
            top.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold
            });
            subBlock = new TextBlock
            {
                Text = sub,
                FontSize = 11,
                Margin = new Thickness(0, 3, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 140,
                Tag = "muted"
            };
            sp.Children.Add(top);
            sp.Children.Add(subBlock);
            return sp;
        }

        private UIElement MakeTopoLink(string label, out Line line, out TextBlock tag)
        {
            StackPanel sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0) };
            line = new Line
            {
                X1 = 0,
                Y1 = 1,
                X2 = 85,
                Y2 = 1,
                Stroke = _fgMuted,
                StrokeThickness = 2,
                StrokeDashArray = new DoubleCollection(new double[] { 4, 3 }),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            tag = new TextBlock
            {
                Text = label,
                FontSize = 10.5,
                Margin = new Thickness(0, 3, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                Tag = "muted"
            };
            sp.Children.Add(line);
            sp.Children.Add(tag);
            return sp;
        }

        private Button MakeIconBtn(string text, string tooltip)
        {
            return new Button
            {
                Content = text,
                ToolTip = tooltip,
                Width = 26,
                Height = 24,
                FontSize = 12,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                FocusVisualStyle = null,
                Cursor = Cursors.Hand,
                Margin = new Thickness(2, 0, 0, 0)
            };
        }

        private Button MakeActionBtn(string text, bool isPrimary)
        {
            Button b = new Button
            {
                Content = text,
                Padding = new Thickness(12, 7, 12, 7),
                FontSize = 12,
                FontWeight = isPrimary ? FontWeights.SemiBold : FontWeights.Medium,
                FocusVisualStyle = null,
                Cursor = Cursors.Hand,
                Tag = isPrimary ? "primary" : "secondary"
            };

            ControlTemplate tpl = new ControlTemplate(typeof(Button));
            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border));
            border.Name = "bd";
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
            border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Button.BorderBrushProperty));
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));

            FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(cp);
            tpl.VisualTree = border;

            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.88));
            tpl.Triggers.Add(hover);

            Trigger disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45));
            tpl.Triggers.Add(disabled);

            b.Template = tpl;
            return b;
        }

        private Button MakeLinkBtn(string text)
        {
            Button b = new Button
            {
                Content = text,
                FontSize = 12,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                FocusVisualStyle = null,
                Cursor = Cursors.Hand,
                Tag = "link"
            };
            ControlTemplate tpl = new ControlTemplate(typeof(Button));
            FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
            tpl.VisualTree = cp;
            b.Template = tpl;
            return b;
        }

        private SolidColorBrush KindToBrush(string kind)
        {
            if (kind == "success") return _successBrush;
            if (kind == "warning") return _warningBrush;
            if (kind == "error") return _errorBrush;
            return _accentBrush;
        }

        private void ApplyTheme()
        {
            _rootCard.Background = _bgWindow;
            _rootCard.BorderBrush = _borderBrush;
            _titleBar.Background = _bgSubtle;
            _titleBar.BorderBrush = _borderBrush;
            _logoBox.Background = _accentBrush;
            _permDot.Fill = _successBrush;
            _busyBar.Foreground = _accentBrush;
            _topoCard.Background = _bgSurface;
            _topoCard.BorderBrush = _borderBrush;
            _insightCard.Background = _bgSubtle;
            _insightCard.BorderBrush = _borderBrush;
            _logCard.Background = _bgSubtle;
            _logCard.BorderBrush = _borderBrush;
            _footerBar.Background = _bgSubtle;
            _footerBar.BorderBrush = _borderBrush;
            _badgePerm.Background = _bgWindow;
            _badgePerm.BorderBrush = _borderBrush;
            _logBox.Foreground = _fgMuted;

            SolidColorBrush ib = KindToBrush(_lastInsightKind);
            _insightBadgeText.Foreground = ib;
            _insightBadgeBg.Background = new SolidColorBrush(Color.FromArgb(40, ib.Color.R, ib.Color.G, ib.Color.B));

            for (int i = 0; i < 4; i++)
            {
                _chkCards[i].Background = _bgSurface;
                _chkCards[i].BorderBrush = _borderBrush;
            }

            ApplyTreeForeground(_rootCard);
        }

        private void ApplyTreeForeground(DependencyObject parent)
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                TextBlock tb = child as TextBlock;
                if (tb != null && tb != _insightBadgeText && tb != _l1Tag && tb != _l2Tag && !_chkIcons.Contains(tb))
                {
                    if ((tb.Tag as string) == "muted")
                        tb.Foreground = _fgMuted;
                    else
                        tb.Foreground = _fgPrimary;
                }
                Button btn = child as Button;
                if (btn != null)
                {
                    string tag = btn.Tag as string;
                    if (tag == "primary")
                    {
                        btn.Background = _accentBrush;
                        btn.BorderBrush = _accentBrush;
                        btn.Foreground = Brushes.White;
                    }
                    else if (tag == "secondary")
                    {
                        btn.Background = _bgSurface;
                        btn.BorderBrush = _borderBrush;
                        btn.Foreground = _fgPrimary;
                    }
                    else if (tag == "link")
                    {
                        btn.Foreground = _accentBrush;
                    }
                    else
                    {
                        btn.Foreground = _fgMuted;
                    }
                }
                ApplyTreeForeground(child);
            }
        }

        private void AppendLog(string msg)
        {
            string line = string.Format("[{0}] {1}", DateTime.Now.ToString("HH:mm:ss"), msg);
            Dispatcher.BeginInvoke(new Action(delegate
            {
                _logBuffer.AppendLine(line);
                _logBox.Text = _logBuffer.ToString();
                _logBox.ScrollToEnd();
            }));
        }

        private void SetBusy(bool busy, string statusPrefix)
        {
            _isBusy = busy;
            _btnFix.IsEnabled = !busy;
            _btnTest.IsEnabled = !busy;
            _btnStable.IsEnabled = !busy;
            _btnRefresh.IsEnabled = !busy;
            _btnUndo.IsEnabled = !busy && (_codexEnv != null && _codexEnv.HasBackup);
            _busyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

            if (busy)
            {
                _busyStatusPrefix = string.IsNullOrEmpty(statusPrefix) ? "正在处理" : statusPrefix;
                _busyStart = DateTime.Now;
                _footerStatus.Text = _busyStatusPrefix + "...";
                _elapsedTimer.Start();
            }
            else
            {
                _elapsedTimer.Stop();
            }
        }

        private void SetInsight(string badge, string kind, string title, string desc)
        {
            _lastInsightKind = kind;
            SolidColorBrush color = KindToBrush(kind);
            _insightBadgeText.Text = badge;
            _insightBadgeText.Foreground = color;
            Color c = color.Color;
            _insightBadgeBg.Background = new SolidColorBrush(Color.FromArgb(40, c.R, c.G, c.B));
            _insightTitle.Text = title;
            _insightDesc.Text = desc;
        }

        private void SetCheck(int idx, string state, string text)
        {
            if (state == "ok")
            {
                _chkIcons[idx].Text = "✓";
                _chkIcons[idx].Foreground = _successBrush;
            }
            else if (state == "warn")
            {
                _chkIcons[idx].Text = "!";
                _chkIcons[idx].Foreground = _warningBrush;
            }
            else if (state == "fail")
            {
                _chkIcons[idx].Text = "✕";
                _chkIcons[idx].Foreground = _errorBrush;
            }
            else if (state == "run")
            {
                _chkIcons[idx].Text = "●";
                _chkIcons[idx].Foreground = _accentBrush;
            }
            else
            {
                _chkIcons[idx].Text = "○";
                _chkIcons[idx].Foreground = _fgMuted;
            }
            _chkTexts[idx].Text = text;
            _chkTexts[idx].Foreground = state == "fail" ? _errorBrush : _fgPrimary;
        }

        private void RefreshEnvironmentAsync()
        {
            SetBusy(true, "正在检测本地环境");
            SetInsight("i", "accent", "正在扫描本地代理与 Codex 状态...", "仅做只读检测，不会修改任何文件。");

            Task.Factory.StartNew(delegate
            {
                ProxyEnvInfo proxy = null;
                CodexEnvInfo codex = null;
                string err = null;
                try
                {
                    proxy = CoreLogic.InspectProxy();
                    codex = CoreLogic.InspectCodex();
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                }

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (err != null)
                    {
                        SetInsight("!", "error", "环境检测异常", err);
                        AppendLog("环境检测异常: " + err);
                        SetBusy(false, null);
                        return;
                    }

                    _proxyEnv = proxy;
                    _codexEnv = codex;
                    RenderEnvSnapshot(true);
                    SetBusy(false, null);
                }));
            });
        }

        private void RenderEnvSnapshot(bool writeLog)
        {
            _btnOpenDir.ToolTip = "打开目录: " + _codexEnv.RootDir;

            if (!_codexEnv.FeatureSupported)
            {
                _n1Dot.Fill = _errorBrush;
                _n1Sub.Text = string.IsNullOrEmpty(_codexEnv.CodexBin) ? "未找到 codex.exe" : "版本不支持代理开关";
            }
            else if (_codexEnv.IsRunning)
            {
                _n1Dot.Fill = _warningBrush;
                _n1Sub.Text = "运行中（建议先退出）";
            }
            else
            {
                _n1Dot.Fill = _successBrush;
                _n1Sub.Text = string.IsNullOrEmpty(_codexEnv.Version) ? "已退出 · 支持开关" : (_codexEnv.Version + " · 已退出");
            }

            if (_proxyEnv.SystemProxyEnabled && _proxyEnv.ProxyPort > 0 && _proxyEnv.PortReachable)
            {
                _n2Dot.Fill = _successBrush;
                _n2Sub.Text = string.Format("{0}:{1} (连通)", _proxyEnv.ProxyHost, _proxyEnv.ProxyPort);
                SetCheck(0, "ok", _proxyEnv.ProxyPort + " 端口通");
            }
            else if (_proxyEnv.SystemProxyEnabled && _proxyEnv.ProxyPort > 0)
            {
                _n2Dot.Fill = _errorBrush;
                _n2Sub.Text = string.Format("{0}:{1} (无响应)", _proxyEnv.ProxyHost, _proxyEnv.ProxyPort);
                SetCheck(0, "fail", "代理端口无响应");
            }
            else
            {
                _n2Dot.Fill = _warningBrush;
                _n2Sub.Text = _proxyEnv.PacEnabled ? "PAC 模式（需关闭）" : "未开系统代理 / TUN";
                SetCheck(0, "warn", "未开系统代理");
            }

            if (_codexEnv.FeatureEnabled)
            {
                _line1.Stroke = _successBrush;
                _l1Tag.Text = "已启用系统代理";
                _l1Tag.Foreground = _successBrush;
                SetCheck(3, "ok", _codexEnv.HasBackup ? "已启用 · 可还原" : "已启用");
            }
            else
            {
                _line1.Stroke = _warningBrush;
                _l1Tag.Text = "未走系统代理";
                _l1Tag.Foreground = _warningBrush;
                SetCheck(3, "idle", _codexEnv.HasBackup ? "存在旧备份" : "未修改");
            }

            _line2.Stroke = _fgMuted;
            _l2Tag.Text = "待检测 WS";
            _l2Tag.Foreground = _fgMuted;
            _n3Dot.Fill = _fgMuted;
            _n3Sub.Text = "点击按钮检测";

            SetCheck(1, "idle", "待检测");
            SetCheck(2, "idle", "待检测");

            string envWarn = _proxyEnv.ConflictEnvVars.Count > 0
                ? "（注意：检测到代理环境变量 " + string.Join(", ", _proxyEnv.ConflictEnvVars.ToArray()) + "，可能影响分流）"
                : "";

            if (!_codexEnv.FeatureSupported)
            {
                SetInsight("!", "error", "未找到支持代理开关的 Codex", "请确认已安装最新版 OpenAI Codex 桌面端或 CLI 后点击右上角 ↻ 重新扫描。");
            }
            else if (!_proxyEnv.SystemProxyEnabled || _proxyEnv.ProxyPort == 0 || !_proxyEnv.PortReachable)
            {
                SetInsight("!", "warning", "未检测到 Clash 系统代理（若使用 TUN 模式可直接点「仅诊断」）",
                    "如需启用 respect_system_proxy，请先在 Clash Verge 开启系统代理（127.0.0.1，关闭 PAC）。" + envWarn);
            }
            else if (_codexEnv.FeatureEnabled)
            {
                SetInsight("✓", "success", "respect_system_proxy 已处于启用状态",
                    "可点击「仅诊断」验证当前节点 HTTP 与 WebSocket 是否畅通" + (_codexEnv.HasBackup ? "，或点击「一键还原」恢复原配置。" : "。") + envWarn);
            }
            else if (_codexEnv.IsRunning)
            {
                SetInsight("!", "warning", "检测到 Codex 正在运行，修复前可帮你安全关闭",
                    "建议先保存任务。点击「智能检测并修复」时可直接选择由工具关闭 Codex 并继续。" + envWarn);
            }
            else
            {
                SetInsight("i", "accent", "环境就绪：点击「智能检测并修复」开始验证",
                    "会先执行官方网络诊断，确认开启系统代理后 HTTP 与 WebSocket 均正常才会备份并写入。" + envWarn);
            }

            if (writeLog)
            {
                AppendLog(string.Format("环境扫描完成 | Codex={0} | 开关={1} | 运行中={2} | 系统代理={3}:{4}(可达={5})",
                    _codexEnv.CodexBin ?? "无",
                    _codexEnv.FeatureEnabled,
                    _codexEnv.IsRunning,
                    _proxyEnv.ProxyHost ?? "无",
                    _proxyEnv.ProxyPort,
                    _proxyEnv.PortReachable));
                if (_proxyEnv.ConflictEnvVars.Count > 0)
                {
                    AppendLog("检测到代理环境变量: " + string.Join("; ", _proxyEnv.ConflictEnvVars.ToArray()));
                }
            }
            _footerStatus.Text = "就绪 · 无需管理员权限，不修改 Clash 与系统设置";
        }

        private void RunWorkflowAsync(bool onlyTest)
        {
            if (_isBusy) return;

            SetBusy(true, onlyTest ? "正在刷新环境并诊断" : "正在刷新环境并修复");
            SetInsight("●", "accent", "正在同步最新环境状态...", "自动重新检测代理端口与 Codex 进程，无需手动刷新。");

            Task.Factory.StartNew(delegate
            {
                try
                {
                    // 先静默刷新一次环境，彻底避免用户刚开 Clash / 刚退 Codex 却读到旧缓存
                    ProxyEnvInfo latestProxy = CoreLogic.InspectProxy();
                    CodexEnvInfo latestCodex = CoreLogic.InspectCodex();

                    Dispatcher.Invoke(new Action(delegate
                    {
                        _proxyEnv = latestProxy;
                        _codexEnv = latestCodex;
                        RenderEnvSnapshot(true);
                    }));

                    if (!_codexEnv.FeatureSupported)
                    {
                        Dispatcher.Invoke(new Action(delegate
                        {
                            MessageBox.Show("未找到支持 respect_system_proxy 的 Codex，请先安装或更新 Codex。", "无法继续", MessageBoxButton.OK, MessageBoxImage.Warning);
                            SetBusy(false, null);
                        }));
                        return;
                    }

                    bool proxyReady = _proxyEnv.SystemProxyEnabled && _proxyEnv.ProxyPort > 0 && _proxyEnv.PortReachable;
                    if (!onlyTest && !proxyReady)
                    {
                        Dispatcher.Invoke(new Action(delegate
                        {
                            MessageBox.Show("请先打开 Clash Verge，开启系统代理（使用 127.0.0.1，关闭 PAC），再点击「智能检测并修复」。\n\n如果使用的是 TUN 模式，可点击「仅诊断」直接测试当前链路。", "系统代理未就绪", MessageBoxButton.OK, MessageBoxImage.Warning);
                            SetBusy(false, null);
                        }));
                        return;
                    }

                    if (!onlyTest && _codexEnv.IsRunning && !_codexEnv.FeatureEnabled)
                    {
                        MessageBoxResult ans = MessageBoxResult.Cancel;
                        Dispatcher.Invoke(new Action(delegate
                        {
                            ans = MessageBox.Show(
                                "检测到 Codex 仍在运行，修改配置前建议先退出。\n\n· 点击「是」：由工具尝试安全关闭 Codex 并继续\n· 点击「否」：不关闭，直接继续检测\n· 点击「取消」：返回先手动保存任务",
                                "Codex 正在运行", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                        }));
                        if (ans == MessageBoxResult.Cancel)
                        {
                            Dispatcher.Invoke(new Action(delegate { SetBusy(false, null); }));
                            return;
                        }
                        if (ans == MessageBoxResult.Yes)
                        {
                            AppendLog("正在尝试关闭运行中的 Codex 进程...");
                            bool closed = CoreLogic.TryCloseCodexProcesses();
                            _codexEnv = CoreLogic.InspectCodex();
                            Dispatcher.Invoke(new Action(delegate { RenderEnvSnapshot(false); }));
                            AppendLog(closed ? "Codex 进程已安全退出。" : "仍有部分 Codex 进程未退出，将继续检测。");
                        }
                    }

                    Dispatcher.Invoke(new Action(delegate
                    {
                        SetCheck(1, "run", "检测中...");
                        SetCheck(2, "idle", proxyReady ? "排队中" : "无系统代理(跳过)");
                        SetCheck(3, "idle", onlyTest ? "仅诊断模式" : "待写入");
                        SetInsight("●", "accent", "正在检测当前网络链路（约需 10–15 秒）...", "正在后台调用 codex doctor --network-only，请稍候。");
                    }));

                    AppendLog("开始当前配置网络诊断...");
                    DoctorResult cur = CoreLogic.RunDoctor(_codexEnv.CodexBin, false);
                    AppendLog(string.Format("当前配置 doctor 结果 (exit={0}, 耗时={1:F1}s):\n{2}", cur.ExitCode, cur.ElapsedSeconds, cur.Output));

                    Dispatcher.Invoke(new Action(delegate
                    {
                        if (cur.Passed) SetCheck(1, "ok", string.Format("通 ({0:F1}s)", cur.ElapsedSeconds));
                        else if (cur.ReachabilityOk && !cur.WebSocketOk) SetCheck(1, "warn", "HTTP 通 / WS 失败");
                        else SetCheck(1, "fail", "当前链路不通");
                    }));

                    // 情况 A: 已经启用开关，或者 TUN 模式下仅诊断
                    if (_codexEnv.FeatureEnabled || (onlyTest && !proxyReady))
                    {
                        Dispatcher.Invoke(new Action(delegate
                        {
                            if (cur.Passed)
                            {
                                _line2.Stroke = _successBrush;
                                _l2Tag.Text = "WS 正常";
                                _l2Tag.Foreground = _successBrush;
                                _n3Dot.Fill = _successBrush;
                                _n3Sub.Text = "HTTP & WS 已连通";
                                SetCheck(2, "ok", proxyReady ? "已启用且连通" : "当前链路正常");
                                SetInsight("✓", "success",
                                    _codexEnv.FeatureEnabled ? "系统代理已启用，且 HTTP 与 WebSocket 均测试通过" : "当前网络（含 TUN/直连）HTTP 与 WebSocket 均测试通过",
                                    "当前连接状态正常，无需重复修改。");
                            }
                            else
                            {
                                _line2.Stroke = _errorBrush;
                                _l2Tag.Text = "连接异常";
                                _l2Tag.Foreground = _errorBrush;
                                _n3Dot.Fill = _errorBrush;
                                _n3Sub.Text = cur.ReachabilityOk ? "WS 握手失败" : "连接未通过";
                                SetCheck(2, "fail", "节点/规则不通");
                                SetInsight("!", "error",
                                    cur.ReachabilityOk ? "HTTP 可达，但 WebSocket 连接失败" : "当前网络诊断未通过",
                                    "请检查 Clash 节点是否支持 WebSocket、chatgpt.com 分流规则是否正确，或账号登录是否失效。");
                            }
                            _footerStatus.Text = "诊断完成";
                            SetBusy(false, null);
                        }));
                        return;
                    }

                    // 情况 B: 临时启用系统代理验证
                    Dispatcher.Invoke(new Action(delegate
                    {
                        SetCheck(2, "run", "临时代理验证中...");
                        _line1.Stroke = _accentBrush;
                        _l1Tag.Text = "临时代理验证中";
                        _l1Tag.Foreground = _accentBrush;
                        SetInsight("●", "accent", "正在临时启用系统代理验证连通性...", "验证通过才会修改 config.toml，失败不会改动任何文件。");
                    }));

                    AppendLog("开始临时启用 --enable respect_system_proxy 验证...");
                    DoctorResult temp = CoreLogic.RunDoctor(_codexEnv.CodexBin, true);
                    AppendLog(string.Format("临时代理 doctor 结果 (exit={0}, 耗时={1:F1}s):\n{2}", temp.ExitCode, temp.ElapsedSeconds, temp.Output));

                    if (!temp.Passed)
                    {
                        Dispatcher.Invoke(new Action(delegate
                        {
                            _line2.Stroke = _errorBrush;
                            _l2Tag.Text = "节点不通";
                            _l2Tag.Foreground = _errorBrush;
                            _n3Dot.Fill = _errorBrush;
                            _n3Sub.Text = temp.ReachabilityOk ? "WS 握手失败" : "连接超时";
                            SetCheck(2, "fail", temp.ReachabilityOk ? "WS 失败" : "连接超时");
                            SetCheck(3, "idle", "已保护 · 未写入");
                            SetInsight("!", "error",
                                temp.ReachabilityOk ? "已停止写入：HTTP 可达但 WebSocket 失败" : "已停止写入：临时代理连接测试未通过",
                                "说明当前 Clash 节点或分流规则无法建立 WebSocket 长连接，请换一个支持 WS 的节点后重试。原配置未做任何修改。");
                            _footerStatus.Text = "验证未通过，未修改配置";
                            SetBusy(false, null);
                        }));
                        return;
                    }

                    Dispatcher.Invoke(new Action(delegate
                    {
                        _line2.Stroke = _successBrush;
                        _l2Tag.Text = "WS 已连通";
                        _l2Tag.Foreground = _successBrush;
                        _n3Dot.Fill = _successBrush;
                        _n3Sub.Text = "HTTP & WS 正常";
                        SetCheck(2, "ok", string.Format("通 ({0:F1}s)", temp.ElapsedSeconds));
                    }));

                    if (onlyTest)
                    {
                        Dispatcher.Invoke(new Action(delegate
                        {
                            _line1.Stroke = _successBrush;
                            _l1Tag.Text = "临时代理通过";
                            _l1Tag.Foreground = _successBrush;
                            SetCheck(3, "idle", "仅诊断未写入");
                            SetInsight("✓", "success", "临时代理验证通过！启用系统代理可解决重连",
                                "当前为「仅诊断」模式，未修改配置文件。点击「智能检测并修复」即可应用。");
                            _footerStatus.Text = "仅诊断完成，未修改文件";
                            SetBusy(false, null);
                        }));
                        return;
                    }

                    if (cur.Passed)
                    {
                        bool proceed = false;
                        Dispatcher.Invoke(new Action(delegate
                        {
                            MessageBoxResult ans = MessageBox.Show(
                                "当前未启用代理开关时测试也能连接。\n如果平时依然经常间歇提示“重新连接”，点击「是」仍可安全启用系统代理开关。",
                                "确认启用", MessageBoxButton.YesNo, MessageBoxImage.Question);
                            proceed = (ans == MessageBoxResult.Yes);
                        }));
                        if (!proceed)
                        {
                            Dispatcher.Invoke(new Action(delegate
                            {
                                SetCheck(3, "idle", "用户取消写入");
                                SetInsight("i", "accent", "已取消写入，保持原配置不变", "如需启用，随时可以再次点击「智能检测并修复」。");
                                _footerStatus.Text = "已取消";
                                SetBusy(false, null);
                            }));
                            return;
                        }
                    }

                    Dispatcher.Invoke(new Action(delegate
                    {
                        SetCheck(3, "run", "备份并写入...");
                        SetInsight("●", "accent", "正在 SHA-256 校验、备份并启用配置...", "写入完成后会自动进行二次生效校验。");
                    }));

                    CoreLogic.BackupAndEnable(_codexEnv, AppendLog);
                    CodexEnvInfo refreshed = CoreLogic.InspectCodex();

                    Dispatcher.Invoke(new Action(delegate
                    {
                        _codexEnv = refreshed;
                        _line1.Stroke = _successBrush;
                        _l1Tag.Text = "已走系统代理";
                        _l1Tag.Foreground = _successBrush;
                        SetCheck(3, "ok", "已生效 · 可还原");
                        SetInsight("✓", "success", "修复完成！已安全启用 respect_system_proxy",
                            "原配置已备份至 clash-before.bak。请重新打开 Codex，新建对话发送消息验证。");
                        AppendLog("修复完成并二次验证通过。");
                        _footerStatus.Text = "修复成功 · 请重启 Codex 验证";
                        SetBusy(false, null);
                    }));
                }
                catch (Exception ex)
                {
                    AppendLog("操作中止: " + ex.Message);
                    Dispatcher.Invoke(new Action(delegate
                    {
                        SetCheck(3, "fail", "已中止");
                        SetInsight("!", "error", "操作已安全中止", ex.Message);
                        _footerStatus.Text = "操作中止";
                        SetBusy(false, null);
                    }));
                }
            });
        }

        private void RunStabilityTestAsync()
        {
            if (_isBusy) return;

            SetBusy(true, "正在执行 3 轮 WS 稳定性测速");
            SetInsight("●", "accent", "正在连续进行 3 次 WebSocket 稳定性测速...", "用于对比不同代理节点的连接成功率和响应延迟，不会修改任何配置。");

            Task.Factory.StartNew(delegate
            {
                try
                {
                    ProxyEnvInfo latestProxy = CoreLogic.InspectProxy();
                    CodexEnvInfo latestCodex = CoreLogic.InspectCodex();

                    Dispatcher.Invoke(new Action(delegate
                    {
                        _proxyEnv = latestProxy;
                        _codexEnv = latestCodex;
                        RenderEnvSnapshot(true);
                    }));

                    if (!_codexEnv.FeatureSupported)
                    {
                        Dispatcher.Invoke(new Action(delegate
                        {
                            MessageBox.Show("未找到支持诊断功能的 Codex，请先安装或更新 Codex。", "无法测速", MessageBoxButton.OK, MessageBoxImage.Warning);
                            SetBusy(false, null);
                        }));
                        return;
                    }

                    bool proxyReady = _proxyEnv.SystemProxyEnabled && _proxyEnv.ProxyPort > 0 && _proxyEnv.PortReachable;
                    bool useTempProxy = !_codexEnv.FeatureEnabled && proxyReady;
                    int total = 3;
                    int passedCount = 0;
                    List<double> passLatencies = new List<double>();

                    AppendLog(string.Format("开始 WS 稳定性测速（共 {0} 轮，模式={1}）...", total,
                        _codexEnv.FeatureEnabled ? "已启用系统代理" : (useTempProxy ? "临时启用系统代理" : "当前直连/TUN")));

                    Dispatcher.Invoke(new Action(delegate
                    {
                        SetCheck(1, "run", "第 1/3 轮...");
                        SetCheck(2, "run", "测速中...");
                        SetCheck(3, "idle", "仅测速未写入");
                    }));

                    for (int i = 1; i <= total; i++)
                    {
                        int round = i;
                        Dispatcher.Invoke(new Action(delegate
                        {
                            SetCheck(1, "run", string.Format("第 {0}/{1} 轮...", round, total));
                            SetInsight("●", "accent", string.Format("稳定性测速中（第 {0}/{1} 轮）...", round, total),
                                "正在检测当前节点 HTTP 与 WebSocket 握手延迟，请稍候。");
                        }));

                        DoctorResult r = CoreLogic.RunDoctor(_codexEnv.CodexBin, useTempProxy);
                        if (r.Passed)
                        {
                            passedCount++;
                            passLatencies.Add(r.ElapsedSeconds);
                        }
                        AppendLog(string.Format("第 {0}/{1} 轮结果: {2} | 耗时 {3:F2}s (HTTP={4}, WS={5})",
                            round, total, r.Passed ? "通过" : "失败", r.ElapsedSeconds, r.ReachabilityOk, r.WebSocketOk));
                    }

                    double avg = passLatencies.Count > 0 ? passLatencies.Average() : 0;
                    double jitter = passLatencies.Count >= 2 ? (passLatencies.Max() - passLatencies.Min()) : 0;

                    Dispatcher.Invoke(new Action(delegate
                    {
                        if (passedCount == total)
                        {
                            _line1.Stroke = _successBrush;
                            _l1Tag.Text = _codexEnv.FeatureEnabled ? "已走系统代理" : (useTempProxy ? "临时代理通过" : "当前链路");
                            _l1Tag.Foreground = _successBrush;
                            _line2.Stroke = _successBrush;
                            _l2Tag.Text = string.Format("均 {0:F1}s", avg);
                            _l2Tag.Foreground = _successBrush;
                            _n3Dot.Fill = _successBrush;
                            _n3Sub.Text = "3/3 稳定通过";
                            SetCheck(1, "ok", string.Format("3/3 通过"));
                            SetCheck(2, "ok", string.Format("均 {0:F1}s", avg));
                            SetInsight("✓", "success",
                                string.Format("当前节点稳定性优秀（3/3 通过 · 平均 {0:F2}s，波动 {1:F2}s）", avg, jitter),
                                "HTTP 与 WebSocket 连续 3 次均稳定连通，适合长期用于 Codex 对话。");
                        }
                        else if (passedCount > 0)
                        {
                            _line2.Stroke = _warningBrush;
                            _l2Tag.Text = string.Format("{0}/3 通过", passedCount);
                            _l2Tag.Foreground = _warningBrush;
                            _n3Dot.Fill = _warningBrush;
                            _n3Sub.Text = "存在偶发波动";
                            SetCheck(1, "warn", string.Format("{0}/3 通过", passedCount));
                            SetCheck(2, "warn", string.Format("均 {0:F1}s", avg));
                            SetInsight("!", "warning",
                                string.Format("当前节点存在波动（{0}/3 通过 · 成功均值 {1:F2}s）", passedCount, avg),
                                "偶发 WebSocket 超时容易导致对话中途提示重连，建议在 Clash Verge 切换更低延迟、更稳定的节点后重新测速。");
                        }
                        else
                        {
                            _line2.Stroke = _errorBrush;
                            _l2Tag.Text = "0/3 失败";
                            _l2Tag.Foreground = _errorBrush;
                            _n3Dot.Fill = _errorBrush;
                            _n3Sub.Text = "节点不可用";
                            SetCheck(1, "fail", "0/3 通过");
                            SetCheck(2, "fail", "WS 不可用");
                            SetInsight("!", "error", "当前节点 3 次测速全部失败（0/3）",
                                "请检查 Clash 节点是否支持 WebSocket、chatgpt.com 分流规则是否正确，或换一个节点后再点「稳定性测速」。");
                        }

                        _footerStatus.Text = string.Format("测速完成：{0}/3 通过", passedCount);
                        SetBusy(false, null);
                    }));
                }
                catch (Exception ex)
                {
                    AppendLog("稳定性测速异常: " + ex.Message);
                    Dispatcher.Invoke(new Action(delegate
                    {
                        SetInsight("!", "error", "稳定性测速异常", ex.Message);
                        _footerStatus.Text = "测速中止";
                        SetBusy(false, null);
                    }));
                }
            });
        }

        private void RunUndoAsync()
        {
            if (_isBusy || _codexEnv == null || !_codexEnv.HasBackup) return;

            SetBusy(true, "正在精准恢复原配置");

            Task.Factory.StartNew(delegate
            {
                try
                {
                    _codexEnv = CoreLogic.InspectCodex();
                    if (_codexEnv.IsRunning)
                    {
                        MessageBoxResult r = MessageBoxResult.Cancel;
                        Dispatcher.Invoke(new Action(delegate
                        {
                            r = MessageBox.Show(
                                "检测到 Codex 正在运行，恢复前请先退出。\n\n· 点击「是」：由工具安全关闭 Codex 并恢复\n· 点击「否」：直接尝试恢复\n· 点击「取消」：返回",
                                "Codex 正在运行", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
                        }));
                        if (r == MessageBoxResult.Cancel)
                        {
                            Dispatcher.Invoke(new Action(delegate { SetBusy(false, null); }));
                            return;
                        }
                        if (r == MessageBoxResult.Yes)
                        {
                            CoreLogic.TryCloseCodexProcesses();
                        }
                    }

                    CoreLogic.RestoreCodex(_codexEnv);
                    CodexEnvInfo refreshed = CoreLogic.InspectCodex();
                    AppendLog("已仅恢复 respect_system_proxy，并清理备份记录。");

                    Dispatcher.Invoke(new Action(delegate
                    {
                        _codexEnv = refreshed;
                        RenderEnvSnapshot(false);
                        SetInsight("✓", "success", "已安全还原 respect_system_proxy",
                            "仅恢复了代理开关项，config.toml 中的其他配置均保持不变。请重新打开 Codex。");
                        _footerStatus.Text = "恢复完成";
                        SetBusy(false, null);
                    }));
                }
                catch (Exception ex)
                {
                    AppendLog("恢复失败: " + ex.Message);
                    Dispatcher.Invoke(new Action(delegate
                    {
                        SetInsight("!", "error", "未能恢复配置", ex.Message);
                        _footerStatus.Text = "恢复中止";
                        SetBusy(false, null);
                    }));
                }
            });
        }
    }

    public static class Program
    {
        [STAThread]
        public static void Main()
        {
            Application app = new Application();
            app.Run(new MainWindow());
        }
    }
}
