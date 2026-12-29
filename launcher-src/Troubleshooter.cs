using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ForgeNeoLauncher
{
    /// <summary>
    /// 「疑难解答」页的体检项。
    /// <para>⚠ 成员一律写成属性 —— WPF 绑定只反射属性，公共字段会被静默忽略（UI 空白且不报错）。</para>
    /// </summary>
    public sealed class FixCheckItem
    {
        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>状态等级：ok / warn / bad（XAML 据此着色）</summary>
        public string Level { get; set; } = "ok";
        public string StatusLabel { get; set; } = "";
        public string Detail { get; set; } = "";
        public string Advice { get; set; } = "";
        public bool HasAdvice => !string.IsNullOrEmpty(Advice);
    }

    /// <summary>
    /// 部署前预检结果：将阻塞项（必须先处理）与提醒项（不阻断）分开。
    /// </summary>
    public sealed class DeployPreflightResult
    {
        public List<FixCheckItem> Items { get; set; } = new List<FixCheckItem>();
        public List<FixCheckItem> Blockers { get; set; } = new List<FixCheckItem>();
        public List<FixCheckItem> Warnings { get; set; } = new List<FixCheckItem>();
        public bool CanDeploy => Blockers.Count == 0;
    }

    /// <summary>
    /// 环境体检与安全排障工具（供「疑难解答」页、「一键部署」预检与诊断包共用）。
    ///
    /// <para>设计边界：体检全部为<b>只读</b>（仅目录可写性探针会写一个临时文件并立即删掉）；
    /// 修复类动作只做<b>可逆操作</b>（备份重命名配置 / 清理 tmp），绝不硬删用户数据。</para>
    /// </summary>
    public static class Troubleshooter
    {
        public const int MaxRecommendedPathLen = 120;
        public const double MinFreeGbBeforeDeploy = 15.0;
        public const double MinFreeGbAfterDeploy = 5.0;
        public const double CriticalFreeGb = 2.0;

        private static readonly (string ProcName, string DisplayName)[] KnownAvProcesses =
        {
            ("360Tray", "360 安全卫士"),
            ("360sd", "360 杀毒"),
            ("zhudongfangyu", "360 主动防御"),
            ("360rp", "360 杀毒防护"),
            ("360safe", "360 安全卫士"),
            ("QQPCTray", "腾讯电脑管家"),
            ("QQPCRTP", "腾讯电脑管家"),
            ("HipsTray", "火绒安全"),
            ("HipsDaemon", "火绒安全"),
            ("wsctrl", "火绒安全"),
            ("kxetray", "金山毒霸"),
            ("kscan", "金山毒霸"),
            ("2345SafeCenter", "2345 安全卫士"),
            ("2345MPCSafe", "2345 安全卫士"),
        };

        /// <summary>执行完整环境体检（可在后台线程调用，避免阻塞 UI）。</summary>
        public static List<FixCheckItem> RunChecks(string root, bool includeGpu = true,
            IEnumerable<string>? processNames = null)
        {
            var list = new List<FixCheckItem>
            {
                CheckPath(root),
                CheckLongPaths(),
                CheckDiskSpace(root),
                CheckWritable(root),
                CheckConfigVersion(root),
                CheckAntivirus(processNames),
                CheckGit(),
                CheckProxy()
            };
            if (includeGpu)
                list.Add(CheckGpu());
            return list;
        }

        /// <summary>
        /// 部署前系统预检（供「一键部署」页展示与拦截使用）。
        /// 阻塞项：路径含中文/非 ASCII 或超过 120 字符、未装 torch 时剩余空间不足 15 GB、目录不可写。
        /// 提醒项：系统未开长路径、检测到第三方安全软件、未检测到 NVIDIA 驱动。
        /// </summary>
        public static DeployPreflightResult EvaluateDeployPreflight(string root, bool includeGpu = true,
            IEnumerable<string>? processNames = null)
        {
            var path = CheckPath(root);
            var disk = CheckDiskSpace(root, forcePreDeployThreshold: true);
            var write = CheckWritable(root);
            var lp = CheckLongPaths();
            var av = CheckAntivirus(processNames);

            var items = new List<FixCheckItem> { path, disk, write, lp, av };
            if (includeGpu) items.Add(CheckGpu());

            var res = new DeployPreflightResult { Items = items };

            // 硬拦截项：含中文/超长路径、磁盘不足 15 GB、目录不可写
            if (path.Level != "ok") res.Blockers.Add(path);
            if (disk.Level == "bad") res.Blockers.Add(disk);
            if (write.Level == "bad") res.Blockers.Add(write);

            foreach (var it in items)
            {
                if (res.Blockers.Contains(it)) continue;
                if (it.Level != "ok") res.Warnings.Add(it);
            }
            return res;
        }

        /// <summary>
        /// 启动前轻量检查（已有 venv 直接启动 Forge 时调用）：
        /// 识别 config.json 的 VERSION_UID 冲突并收集非阻塞提醒项。
        /// </summary>
        public static (FixCheckItem? configIssue, List<FixCheckItem> warnings) CheckStartPreflight(
            string root, IEnumerable<string>? processNames = null)
        {
            var cfg = CheckConfigVersion(root);
            FixCheckItem? configIssue = cfg.Level == "bad" ? cfg : null;

            var warnings = new List<FixCheckItem>();
            foreach (var item in new[]
            {
                CheckWritable(root),
                CheckDiskSpace(root),
                CheckPath(root),
                CheckAntivirus(processNames)
            })
            {
                if (item.Level != "ok") warnings.Add(item);
            }
            return (configIssue, warnings);
        }

        // ==================== 单项体检 ====================

        public static FixCheckItem CheckPath(string root)
        {
            string full = root ?? "";
            try { if (!string.IsNullOrWhiteSpace(full)) full = Path.GetFullPath(full); } catch { }

            bool nonAscii = HasNonAscii(full);
            int len = full.Length;
            bool tooLong = len > MaxRecommendedPathLen;

            if (!nonAscii && !tooLong)
            {
                return new FixCheckItem
                {
                    Key = "path",
                    Name = "安装路径",
                    Level = "ok",
                    StatusLabel = "正常",
                    Detail = $"{full}（{len} 字符，纯英文路径）"
                };
            }

            var reasons = new List<string>();
            if (nonAscii) reasons.Add("含中文或非 ASCII 字符");
            if (tooLong) reasons.Add($"长度 {len} 字符（建议 ≤ {MaxRecommendedPathLen}）");

            return new FixCheckItem
            {
                Key = "path",
                Name = "安装路径",
                Level = "warn",
                StatusLabel = "注意",
                Detail = $"{full}（{string.Join("，", reasons)}）",
                Advice = "Python 生态与部分 C++ 扩展对中文或超长路径兼容性较差，建议把整合包放到盘符根目录的短英文目录（如 D:\\ForgeNeo）。移动后如提示待修复，请在【一键部署】修复虚拟环境。"
            };
        }

        public static FixCheckItem CheckLongPaths()
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\FileSystem");
                object? val = key?.GetValue("LongPathsEnabled");
                bool enabled = val is int iv && iv == 1;
                if (enabled)
                {
                    return new FixCheckItem
                    {
                        Key = "longpath",
                        Name = "Windows 长路径",
                        Level = "ok",
                        StatusLabel = "已开启",
                        Detail = "LongPathsEnabled = 1（支持超过 260 字符的路径）"
                    };
                }
                return new FixCheckItem
                {
                    Key = "longpath",
                    Name = "Windows 长路径",
                    Level = "warn",
                    StatusLabel = "未开启",
                    Detail = "LongPathsEnabled = 0（系统默认 260 字符上限）",
                    Advice = "部分深层依赖或缓存路径较长时可能触发 FileNotFoundError。保持安装目录尽量短（如 D:\\ForgeNeo）通常可避开；或在管理员终端开启系统长路径支持。"
                };
            }
            catch (Exception ex)
            {
                return new FixCheckItem
                {
                    Key = "longpath",
                    Name = "Windows 长路径",
                    Level = "warn",
                    StatusLabel = "未知",
                    Detail = "无法读取注册表：" + ex.Message
                };
            }
        }

        public static FixCheckItem CheckDiskSpace(string root, bool forcePreDeployThreshold = false)
        {
            try
            {
                string full = Path.GetFullPath(root);
                string? driveRoot = Path.GetPathRoot(full);
                if (string.IsNullOrEmpty(driveRoot))
                    return new FixCheckItem { Key = "disk", Name = "磁盘空间", Level = "warn", StatusLabel = "未知", Detail = "无法识别所在盘符" };

                var di = new DriveInfo(driveRoot);
                double freeGb = di.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                bool hasTorch = !forcePreDeployThreshold &&
                                Directory.Exists(Path.Combine(full, "venv", "Lib", "site-packages", "torch"));
                double needGb = hasTorch ? MinFreeGbAfterDeploy : MinFreeGbBeforeDeploy;
                string freeStr = freeGb.ToString("0.0", CultureInfo.InvariantCulture);
                string needStr = needGb.ToString("0", CultureInfo.InvariantCulture);

                if (freeGb >= needGb)
                {
                    return new FixCheckItem
                    {
                        Key = "disk",
                        Name = "磁盘空间",
                        Level = "ok",
                        StatusLabel = "充足",
                        Detail = $"{driveRoot} 剩余 {freeStr} GB（当前建议 ≥ {needStr} GB）"
                    };
                }

                // 首次部署前低于 15 GB 直接标为不足（部署前拦截）；已装好 torch 后低于 2 GB 为严重不足
                string lvl = (!hasTorch || freeGb < CriticalFreeGb) ? "bad" : "warn";
                return new FixCheckItem
                {
                    Key = "disk",
                    Name = "磁盘空间",
                    Level = lvl,
                    StatusLabel = lvl == "bad" ? "空间不足" : "偏低",
                    Detail = $"{driveRoot} 仅剩 {freeStr} GB（建议 ≥ {needStr} GB）",
                    Advice = hasTorch
                        ? "剩余空间偏紧，生图输出或下载模型时可能写入失败；可点下方【清理 tmp 缓存】或清理盘符空间。"
                        : "首次部署需下载并解压约 4~5 GB 依赖包（含 uv 缓存），空间不足 15 GB 极易在半途失败。"
                };
            }
            catch (Exception ex)
            {
                return new FixCheckItem
                {
                    Key = "disk",
                    Name = "磁盘空间",
                    Level = "warn",
                    StatusLabel = "未知",
                    Detail = "无法读取磁盘空间：" + ex.Message
                };
            }
        }

        public static FixCheckItem CheckWritable(string root)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                return new FixCheckItem
                {
                    Key = "writable",
                    Name = "目录写入权限",
                    Level = "bad",
                    StatusLabel = "不可用",
                    Detail = $"目录不存在：{root}"
                };
            }

            string probe = Path.Combine(root, ".launcher_write_probe_" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(probe, "ok", Encoding.UTF8);
                File.Delete(probe);
                return new FixCheckItem
                {
                    Key = "writable",
                    Name = "目录写入权限",
                    Level = "ok",
                    StatusLabel = "可写",
                    Detail = $"可正常读写 {root}"
                };
            }
            catch (Exception ex)
            {
                try { if (File.Exists(probe)) File.Delete(probe); } catch { }
                return new FixCheckItem
                {
                    Key = "writable",
                    Name = "目录写入权限",
                    Level = "bad",
                    StatusLabel = "只读/受限",
                    Detail = $"无法写入 {root}（{ex.Message}）",
                    Advice = "请勿把整合包放在 C:\\Program Files 等系统受保护目录或只读介质中，建议移到普通磁盘目录（如 D:\\ForgeNeo）。"
                };
            }
        }

        public static FixCheckItem CheckConfigVersion(string root)
        {
            string expected = ReadExpectedVersionUid(root);
            string cfgPath = Path.Combine(root, "config.json");
            if (!File.Exists(cfgPath))
            {
                return new FixCheckItem
                {
                    Key = "config",
                    Name = "WebUI 配置兼容",
                    Level = "ok",
                    StatusLabel = "正常",
                    Detail = string.IsNullOrEmpty(expected)
                        ? "config.json 尚未生成（首次启动时会自动创建）"
                        : $"config.json 尚未生成（首次启动将自动写入 VERSION_UID={expected}）"
                };
            }

            string actual = ReadConfigVersionUid(cfgPath, out bool parseError);
            if (parseError)
            {
                return new FixCheckItem
                {
                    Key = "config",
                    Name = "WebUI 配置兼容",
                    Level = "bad",
                    StatusLabel = "文件损坏",
                    Detail = "config.json 不是有效的 JSON，WebUI 启动时会解析失败",
                    Advice = "可点下方【备份并重置 WebUI 配置】，旧文件会保留为 .bak 备份。"
                };
            }

            if (!string.IsNullOrEmpty(expected) && !string.Equals(actual, expected, StringComparison.Ordinal))
            {
                string got = string.IsNullOrEmpty(actual) ? "（空）" : actual;
                return new FixCheckItem
                {
                    Key = "config",
                    Name = "WebUI 配置兼容",
                    Level = "bad",
                    StatusLabel = "版本不匹配",
                    Detail = $"config.json 的 VERSION_UID={got}，但当前内核期望 {expected}",
                    Advice = "Forge 会在启动时触发 ! ALERT ! 并直接退出（非交互窗口下不会等待回车）。请点下方【备份并重置 WebUI 配置】后重启。"
                };
            }

            return new FixCheckItem
            {
                Key = "config",
                Name = "WebUI 配置兼容",
                Level = "ok",
                StatusLabel = "匹配",
                Detail = string.IsNullOrEmpty(expected)
                    ? "config.json 可正常解析"
                    : $"config.json 的 VERSION_UID={actual} 与内核一致"
            };
        }

        public static FixCheckItem CheckAntivirus(IEnumerable<string>? processNames = null)
        {
            var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (processNames != null)
            {
                foreach (var n in processNames)
                {
                    if (!string.IsNullOrWhiteSpace(n)) running.Add(n.Trim());
                }
            }
            else
            {
                try
                {
                    foreach (var p in Process.GetProcesses())
                    {
                        try { running.Add(p.ProcessName); }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
                catch { }
            }

            var hits = new List<string>();
            foreach (var (proc, label) in KnownAvProcesses)
            {
                if (running.Contains(proc) && !hits.Contains(label))
                    hits.Add(label);
            }

            if (hits.Count > 0)
            {
                return new FixCheckItem
                {
                    Key = "av",
                    Name = "安全软件提醒",
                    Level = "warn",
                    StatusLabel = "已运行",
                    Detail = "检测到正在运行：" + string.Join("、", hits),
                    Advice = "部分安全软件可能误报或静默隔离 ForgeNeoLauncher.exe、runtime\\uv\\uv.exe 或 venv 脚本；若启动/部署异常，请将整合包目录加入信任区/白名单。"
                };
            }

            return new FixCheckItem
            {
                Key = "av",
                Name = "安全软件提醒",
                Level = "ok",
                StatusLabel = "未见拦截",
                Detail = "未检测到常见第三方拦截软件（若使用系统 Defender 且文件被误删，请将本目录加入排除项）"
            };
        }

        public static FixCheckItem CheckGit()
        {
            if (GitRunner.Available)
            {
                return new FixCheckItem
                {
                    Key = "git",
                    Name = "Git 工具链",
                    Level = "ok",
                    StatusLabel = "就绪",
                    Detail = GitRunner.Exe ?? ""
                };
            }
            return new FixCheckItem
            {
                Key = "git",
                Name = "Git 工具链",
                Level = "warn",
                StatusLabel = "未安装",
                Detail = "本机未找到 git.exe（不影响运行 Forge Neo 本体）",
                Advice = "如需在【版本管理】更新内核或在【插件管理】安装/更新插件，请先安装 Git for Windows（git-scm.com/download/win）后重启启动器。"
            };
        }

        public static FixCheckItem CheckProxy()
        {
            string? hp = Environment.GetEnvironmentVariable("HTTP_PROXY")
                      ?? Environment.GetEnvironmentVariable("http_proxy");
            string? hps = Environment.GetEnvironmentVariable("HTTPS_PROXY")
                       ?? Environment.GetEnvironmentVariable("https_proxy");
            bool hasProxy = !string.IsNullOrWhiteSpace(hp) || !string.IsNullOrWhiteSpace(hps);
            string merged = ProxyEnv.MergeNoProxy(
                Environment.GetEnvironmentVariable("NO_PROXY") ?? Environment.GetEnvironmentVariable("no_proxy"));

            return new FixCheckItem
            {
                Key = "proxy",
                Name = "本机代理绕过",
                Level = "ok",
                StatusLabel = "已保护",
                Detail = hasProxy
                    ? $"检测到环境代理，启动时会自动注入 NO_PROXY={merged}"
                    : $"未检测到环境变量代理；启动时仍会自动注入 NO_PROXY={merged}（防止全局代理拦截 localhost）"
            };
        }

        public static FixCheckItem CheckGpu()
        {
            try
            {
                var psi = new ProcessStartInfo("nvidia-smi",
                    "--query-gpu=name,driver_version,memory.total --format=csv,noheader,nounits")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                using var p = Process.Start(psi);
                if (p == null)
                {
                    return new FixCheckItem
                    {
                        Key = "gpu",
                        Name = "NVIDIA 显卡与驱动",
                        Level = "warn",
                        StatusLabel = "未检测到",
                        Detail = "无法启动 nvidia-smi"
                    };
                }

                var soTask = p.StandardOutput.ReadToEndAsync();
                var seTask = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(3500))
                {
                    try { p.Kill(true); } catch { }
                    return new FixCheckItem
                    {
                        Key = "gpu",
                        Name = "NVIDIA 显卡与驱动",
                        Level = "warn",
                        StatusLabel = "超时",
                        Detail = "nvidia-smi 响应超时"
                    };
                }

                string outp = soTask.Result.Trim();
                if (p.ExitCode != 0 || string.IsNullOrWhiteSpace(outp))
                {
                    return new FixCheckItem
                    {
                        Key = "gpu",
                        Name = "NVIDIA 显卡与驱动",
                        Level = "warn",
                        StatusLabel = "不可用",
                        Detail = "nvidia-smi 未返回显卡信息（无 N 卡或驱动未装好）",
                        Advice = "NVIDIA 显卡请确认已安装最新 Game Ready / Studio 驱动；老卡（GTX 10 系）请在【版本管理 → PyTorch 环境】选择 cu126。"
                    };
                }

                var lines = outp.Split('\n')
                    .Select(x => x.Trim())
                    .Where(x => x.Length > 0)
                    .Select(FormatGpuLine)
                    .ToArray();

                return new FixCheckItem
                {
                    Key = "gpu",
                    Name = "NVIDIA 显卡与驱动",
                    Level = "ok",
                    StatusLabel = "正常",
                    Detail = string.Join("；", lines)
                };
            }
            catch
            {
                return new FixCheckItem
                {
                    Key = "gpu",
                    Name = "NVIDIA 显卡与驱动",
                    Level = "warn",
                    StatusLabel = "未检测到",
                    Detail = "系统 PATH 中未找到 nvidia-smi（无 NVIDIA 显卡或驱动异常时会出现）",
                    Advice = "如使用 NVIDIA 显卡且无法调用 CUDA，请更新或重装 NVIDIA 显卡驱动。"
                };
            }
        }

        private static string FormatGpuLine(string csvLine)
        {
            var parts = csvLine.Split(',');
            if (parts.Length < 3) return csvLine;
            string name = parts[0].Trim();
            string drv = parts[1].Trim();
            if (double.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double mb))
            {
                string gb = (mb / 1024.0).ToString("0.1", CultureInfo.InvariantCulture);
                return $"{name} · {gb} GB 显存 · 驱动 {drv}";
            }
            return $"{name} · 驱动 {drv}";
        }

        // ==================== 纯辅助 & 修复动作 ====================

        public static bool HasNonAscii(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (char c in s)
                if (c > 127) return true;
            return false;
        }

        public static string ReadExpectedVersionUid(string root)
        {
            try
            {
                string f = Path.Combine(root, "modules", "launch_utils.py");
                if (!File.Exists(f)) return "";
                string txt = File.ReadAllText(f, Encoding.UTF8);
                var m = Regex.Match(txt, @"^\s*VERSION_UID(?:\s*:\s*[^=]+)?\s*=\s*""([^""]+)""", RegexOptions.Multiline);
                return m.Success ? m.Groups[1].Value.Trim() : "";
            }
            catch { return ""; }
        }

        public static string ReadConfigVersionUid(string configPath, out bool parseError)
        {
            parseError = false;
            try
            {
                if (!File.Exists(configPath)) return "";
                using var doc = JsonDocument.Parse(File.ReadAllText(configPath, Encoding.UTF8));
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    parseError = true;
                    return "";
                }
                if (doc.RootElement.TryGetProperty("VERSION_UID", out var val) && val.ValueKind == JsonValueKind.String)
                    return val.GetString() ?? "";
                return "";
            }
            catch
            {
                parseError = true;
                return "";
            }
        }

        /// <summary>
        /// 备份并重置 WebUI 的 config.json / ui-config.json（重命名为 *.bak_时间戳，绝不硬删）。
        /// </summary>
        public static (bool ok, int count, string msg) BackupAndResetWebUiConfig(string root)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return (false, 0, "包根目录不存在");

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            var backedUp = new List<string>();

            foreach (var name in new[] { "config.json", "ui-config.json" })
            {
                string src = Path.Combine(root, name);
                if (!File.Exists(src)) continue;

                string dst = Path.Combine(root, $"{name}.bak_{stamp}");
                int idx = 1;
                while (File.Exists(dst))
                {
                    dst = Path.Combine(root, $"{name}.bak_{stamp}_{idx++}");
                }

                try
                {
                    File.Move(src, dst);
                    backedUp.Add($"{name} → {Path.GetFileName(dst)}");
                }
                catch (Exception ex)
                {
                    return (false, backedUp.Count, $"备份 {name} 失败：{ex.Message}");
                }
            }

            if (backedUp.Count == 0)
                return (true, 0, "当前没有 config.json 或 ui-config.json，无需重置");

            return (true, backedUp.Count, "已备份并重置：" + string.Join("；", backedUp));
        }

        /// <summary>
        /// 清理 tmp 目录下的临时文件与子目录（保留 tmp 目录本身与 .gitkeep，跳过链接）。
        /// </summary>
        public static (bool ok, int removed, string msg) ClearTmpDir(string tmpDir)
        {
            if (string.IsNullOrWhiteSpace(tmpDir) || !Directory.Exists(tmpDir))
                return (true, 0, "tmp 目录不存在，无需清理");

            int removed = 0;
            try
            {
                foreach (var f in Directory.GetFiles(tmpDir))
                {
                    string leaf = Path.GetFileName(f);
                    if (string.Equals(leaf, ".gitkeep", StringComparison.OrdinalIgnoreCase)) continue;
                    try { File.Delete(f); removed++; } catch { }
                }

                foreach (var d in Directory.GetDirectories(tmpDir))
                {
                    try
                    {
                        var di = new DirectoryInfo(d);
                        if (di.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                        Directory.Delete(d, recursive: true);
                        removed++;
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                return (false, removed, "清理 tmp 时出错：" + ex.Message);
            }

            return (true, removed, removed == 0 ? "tmp 目录已是干净的" : $"已清理 {removed} 项临时缓存");
        }

        // ==================== 诊断包附加摘要 ====================

        /// <summary>生成诊断包附加证据段（体检结果 / deploy.json / 脱敏配置 / 扩展列表 / pip 与崩溃日志尾）。</summary>
        public static string BuildDiagnosticsAppendix(string root, string configFile)
        {
            var sb = new StringBuilder();

            sb.AppendLine("---------------- 环境体检快照 ----------------");
            try
            {
                foreach (var c in RunChecks(root, includeGpu: true))
                {
                    sb.AppendLine($"[{c.StatusLabel}] {c.Name}: {c.Detail}");
                    if (c.HasAdvice) sb.AppendLine($"    建议: {c.Advice}");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("体检异常: " + ex.Message);
            }
            sb.AppendLine();

            sb.AppendLine("---------------- 部署记录 (deploy.json) ----------------");
            try
            {
                string dp = Path.Combine(root, "deploy.json");
                if (File.Exists(dp))
                    sb.AppendLine(File.ReadAllText(dp, Encoding.UTF8).TrimEnd());
                else
                    sb.AppendLine("(不存在)");
            }
            catch (Exception ex) { sb.AppendLine("(读取失败: " + ex.Message + ")"); }
            sb.AppendLine();

            sb.AppendLine("---------------- 启动器配置 (launcher.cfg，已脱敏) ----------------");
            try
            {
                if (!string.IsNullOrEmpty(configFile) && File.Exists(configFile))
                {
                    foreach (var raw in File.ReadAllLines(configFile))
                    {
                        if (raw.StartsWith("Adv.GradioAuth=", StringComparison.OrdinalIgnoreCase))
                        {
                            string v = raw.Substring("Adv.GradioAuth=".Length);
                            sb.AppendLine(string.IsNullOrWhiteSpace(v) ? raw : "Adv.GradioAuth=***（已脱敏）***");
                        }
                        else
                        {
                            sb.AppendLine(raw);
                        }
                    }
                }
                else
                {
                    sb.AppendLine("(不存在)");
                }
            }
            catch (Exception ex) { sb.AppendLine("(读取失败: " + ex.Message + ")"); }
            sb.AppendLine();

            sb.AppendLine("---------------- 扩展目录概览 ----------------");
            try
            {
                string extDir = Path.Combine(root, "extensions");
                string cfgJson = Path.Combine(root, "config.json");
                var exts = ExtensionManager.Scan(extDir, cfgJson);
                if (exts.Count == 0)
                {
                    sb.AppendLine("(无扩展)");
                }
                else
                {
                    foreach (var e in exts)
                    {
                        string st = e.Enabled ? "启用" : "禁用";
                        string ver = string.IsNullOrEmpty(e.CurrentVersion) ? "非git" : e.CurrentVersion;
                        sb.AppendLine($"- {e.Name} [{st}] ({ver}) {e.SourceText}");
                    }
                }
            }
            catch (Exception ex) { sb.AppendLine("(扫描失败: " + ex.Message + ")"); }
            sb.AppendLine();

            AppendLogTail(sb, "pip-install.log（末尾 120 行）", Path.Combine(root, "logs", "pip-install.log"), 120);
            AppendLogTail(sb, "launcher-crash.log（末尾 80 行）", Path.Combine(root, "launcher-crash.log"), 80);

            return sb.ToString();
        }

        private static void AppendLogTail(StringBuilder sb, string title, string path, int maxLines)
        {
            sb.AppendLine($"---------------- {title} ----------------");
            try
            {
                if (!File.Exists(path))
                {
                    sb.AppendLine("(无此日志)");
                    sb.AppendLine();
                    return;
                }
                var all = File.ReadAllLines(path, Encoding.UTF8);
                int start = Math.Max(0, all.Length - maxLines);
                if (start > 0) sb.AppendLine($"...(已省略前面 {start} 行)...");
                for (int i = start; i < all.Length; i++)
                    sb.AppendLine(all[i]);
            }
            catch (Exception ex)
            {
                sb.AppendLine("(读取失败: " + ex.Message + ")");
            }
            sb.AppendLine();
        }
    }
}
