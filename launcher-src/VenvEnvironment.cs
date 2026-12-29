using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace ForgeNeoLauncher
{
    internal enum VenvStatus { Missing, Ready, Relocated, Invalid }

    internal readonly record struct VenvCheck(VenvStatus Status, string Detail, string? NewHome = null,
                                               string? Version = null);

    internal static class VenvEnvironment
    {
        private static string Cfg => Path.Combine(AppPaths.VenvDir, "pyvenv.cfg");
        internal static string? ProbeFailure { get; private set; }
        internal static string? RestartRequired { get; private set; }

        internal static void RecordProbeFailure(string? error) => ProbeFailure = error;
        internal static void BlockUntilRestart(string error) => RestartRequired = error;

        // UI refreshes only inspect files. Launch, creation and repair also run the interpreter.
        public static VenvCheck Inspect()
        {
            try
            {
                if (RestartRequired is string detail) return new(VenvStatus.Invalid, detail);
                if (!Directory.Exists(AppPaths.VenvDir) ||
                    (!File.Exists(AppPaths.PythonExe) && !Directory.EnumerateFileSystemEntries(AppPaths.VenvDir).Any()))
                    return new(VenvStatus.Missing, "尚未创建（一键部署可以现场建好）");

                if (!File.Exists(AppPaths.PythonExe) || !File.Exists(Cfg))
                    return new(VenvStatus.Invalid, "虚拟环境不完整：缺少 python.exe 或 pyvenv.cfg。");

                var config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string line in File.ReadLines(Cfg))
                {
                    int eq = line.IndexOf('=');
                    if (eq >= 0 && !config.TryAdd(line[..eq].Trim(), line[(eq + 1)..].Trim()))
                        return new(VenvStatus.Invalid, "pyvenv.cfg 有重复的配置项，请检查配置。");
                }
                if (!config.TryGetValue("home", out string? home) || !Path.IsPathFullyQualified(home))
                    return new(VenvStatus.Invalid, "pyvenv.cfg 未记录有效的 Python 基础运行时路径。");

                home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
                if (!IsUnder(home, AppPaths.BundlePyDir))
                {
                    // Only rebind an uv environment that used the portable bundle. Find the matching
                    // runtime by its relative path, even if the previous copy still exists.
                    string? candidate = RelocatedHome(home);
                    if (candidate != null && config.ContainsKey("uv") &&
                        config.TryGetValue("version_info", out string? version) && System.Version.TryParse(version, out _))
                        return new(VenvStatus.Relocated, $"虚拟环境仍指向原目录：{home}", candidate, version);

                    string? oldRoot = DeployState.TryLoad(AppPaths.DeployStateFile)?.RootDir;
                    if (!string.IsNullOrEmpty(oldRoot) && Path.IsPathFullyQualified(oldRoot) &&
                        IsUnder(home, Path.Combine(oldRoot, "runtime", "python")))
                        return new(VenvStatus.Invalid, $"找不到与原目录匹配的随包 Python：{home}");
                }

                if (!File.Exists(Path.Combine(home, "python.exe")))
                    return new(VenvStatus.Invalid, $"虚拟环境的基础解释器不存在：{home}");

                if (config.ContainsKey("uv") && config.GetValueOrDefault("seed") == "true" &&
                    !File.Exists(Path.Combine(AppPaths.VenvDir, "Lib", "site-packages", "pip", "__main__.py")))
                    return new(VenvStatus.Invalid, "虚拟环境缺少 pip，可能在首次创建时中断。");

                return ProbeFailure == null ? new(VenvStatus.Ready, AppPaths.PythonExe)
                                            : new(VenvStatus.Invalid, ProbeFailure);
            }
            catch (Exception ex)
            {
                return new(VenvStatus.Invalid, "无法读取虚拟环境配置：" + ex.Message);
            }
        }

        private static bool IsUnder(string path, string directory)
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            return string.Equals(path, full, StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        private static string? RelocatedHome(string home)
        {
            var parent = Directory.GetParent(home);
            string? relative = string.Equals(Path.GetFileName(home), "python", StringComparison.OrdinalIgnoreCase) &&
                               string.Equals(parent?.Name, "runtime", StringComparison.OrdinalIgnoreCase) ? "" : null;
            if (parent != null && string.Equals(parent.Name, "python", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(parent.Parent?.Name, "runtime", StringComparison.OrdinalIgnoreCase))
                relative = Path.GetFileName(home);
            if (relative == null) return null;

            string candidate = Path.Combine(AppPaths.BundlePyDir, relative);
            return File.Exists(Path.Combine(candidate, "python.exe")) ? candidate : null;
        }

        public static async Task<(bool ok, string detail)> ProbeAsync(string? expectedHome = null, string? version = null)
        {
            try
            {
                var psi = new ProcessStartInfo(AppPaths.PythonExe)
                {
                    WorkingDirectory = AppPaths.Root,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (string arg in new[] { "-I", "-X", "utf8", "-c", """
                    import os, sys
                    assert os.path.samefile(sys.prefix, sys.argv[1]), sys.prefix
                    version = '%d.%d.%d' % sys.version_info[:3]
                    if len(sys.argv) > 2:
                        assert os.path.samefile(sys._base_executable, sys.argv[2]), sys._base_executable
                    if len(sys.argv) > 3:
                        assert version == sys.argv[3], version
                    print(version)
                    """, AppPaths.VenvDir }) psi.ArgumentList.Add(arg);
                if (expectedHome != null)
                {
                    psi.ArgumentList.Add(Path.Combine(expectedHome, "python.exe"));
                    if (version != null) psi.ArgumentList.Add(version);
                }
                using var proc = Process.Start(psi);
                if (proc == null) return (false, "无法运行虚拟环境的 Python。");
                var stdout = proc.StandardOutput.ReadToEndAsync();
                var stderr = proc.StandardError.ReadToEndAsync();
                try { await Task.WhenAll(proc.WaitForExitAsync(), stdout, stderr).WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (TimeoutException)
                {
                    try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    return (false, "虚拟环境的 Python 校验超时。");
                }
                string output = (await stdout).Trim();
                return proc.ExitCode == 0 && System.Version.TryParse(output, out _)
                    ? (true, output)
                    : (false, $"虚拟环境的 Python 校验失败（退出码 {proc.ExitCode}）：{(await stderr).Trim()}");
            }
            catch (Exception ex) { return (false, "无法运行虚拟环境的 Python：" + ex.Message); }
        }

        public static async Task<(bool ok, string msg)> RepairRelocationAsync(Action<string> log)
        {
            var check = Inspect();
            if (check is not { Status: VenvStatus.Relocated, NewHome: string home }) return (false, check.Detail);

            string temp = Cfg + ".tmp-" + Guid.NewGuid().ToString("N");
            string backup = Cfg + ".bak-" + Guid.NewGuid().ToString("N");
            bool replaced = false;
            string? previousFailure = ProbeFailure;
            try
            {
                string[] lines = File.ReadAllLines(Cfg);
                int index = Array.FindIndex(lines, line => line.Contains('=') &&
                    string.Equals(line[..line.IndexOf('=')].Trim(), "home", StringComparison.OrdinalIgnoreCase));
                if (index < 0) return (false, "pyvenv.cfg 缺少 home，已保留原文件。");
                lines[index] = "home = " + home;
                File.WriteAllLines(temp, lines);
                File.Replace(temp, Cfg, backup);
                replaced = true;

                var (ok, detail) = await ProbeAsync(home, check.Version);
                if (!ok) throw new InvalidOperationException(detail);

                RecordProbeFailure(null);
                var verified = Inspect();
                if (verified.Status != VenvStatus.Ready) throw new InvalidOperationException(verified.Detail);
                var state = DeployState.TryLoad(AppPaths.DeployStateFile) ?? DeployState.Capture("", "", "", detail);
                state.RootDir = AppPaths.Root;
                state.PythonVersion = detail;
                state.LauncherVersion = AppInfo.Version;
                if (!state.Save(AppPaths.DeployStateFile)) log("⚠ 无法更新部署记录，解释器已校验通过。");
                log($"原虚拟环境配置备份：{backup}");
                return (true, "已修复虚拟环境的 Python 路径，保留现有依赖。启动 Forge 可继续检查并补齐依赖。");
            }
            catch (Exception ex)
            {
                if (!replaced) return (false, ex.Message);
                try
                {
                    File.Replace(backup, Cfg, null);
                    RecordProbeFailure(previousFailure);
                }
                catch (Exception rollback) { return (false, $"{ex.Message}；配置恢复失败：{rollback.Message}。原配置备份：{backup}"); }
                return (false, ex.Message + " 已恢复原配置。");
            }
            finally
            {
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
