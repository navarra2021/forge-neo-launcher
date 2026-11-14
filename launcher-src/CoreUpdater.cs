using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace ForgeNeoLauncher
{
    /// <summary>
    /// Forge Neo <b>内核</b>的检测与更新。
    ///
    /// <para>与插件侧（<see cref="ExtensionManager"/>）是两件不同的事，理由都写在
    /// <see cref="CoreUpdateInfo"/> 的注释里。这里只补一条最容易踩的：
    /// <b>内核的更新方式与插件不一样，而且不能改成一样</b> ——</para>
    ///
    /// <para><b>为什么内核要用 <c>checkout -f FETCH_HEAD -- .</c> 而不是 <c>reset --hard</c></b>：
    /// 整合包是「拷贝部署」来的，仓库里所有文件都已存在但<b>未被 git 跟踪</b>；
    /// 这种状态下 <c>reset --hard</c> <b>不会覆盖已存在的未跟踪文件</b>，
    /// 于是「更新」看起来成功了、实际一个字节都没变（实测验证过）。
    /// <c>checkout -f</c> 才是真的拿远端内容覆盖工作区。</para>
    ///
    /// <para>而插件的仓库是 <c>git clone</c> 出来的、文件本来就被跟踪，
    /// 所以那边 <c>reset --hard</c> 是对的。两条路各自成立，别互相抄。</para>
    /// </summary>
    public static class CoreUpdater
    {
        // ---- 上游仓库（Forge Neo 官方）----
        private const string GitUrl = "https://github.com/Haoming02/sd-webui-forge-classic.git";
        private const string BranchName = "neo";

        /// <summary>只读的版本文件 —— 拿它判版本不占 GitHub API 配额</summary>
        private const string RawVersionUrl =
            "https://raw.githubusercontent.com/Haoming02/sd-webui-forge-classic/neo/modules_forge/forge_version.py";

        /// <summary>上游最新提交（best-effort，限流时静默降级）</summary>
        private const string ApiCommitUrl =
            "https://api.github.com/repos/Haoming02/sd-webui-forge-classic/commits/neo";

        /// <summary>
        /// Forge Neo 安装根目录。默认随 <see cref="AppPaths.Root"/> 自适应，
        /// 保留 setter 是为了让测试能把整条链路指到临时目录上。
        /// </summary>
        public static string Root { get; set; } = AppPaths.Root;

        /// <summary>上游地址（界面上显示「远程地址」用）</summary>
        public static string RemoteUrl => GitUrl;

        /// <summary>跟踪的分支（界面上显示用）</summary>
        public static string Branch => BranchName;

        /// <summary>检测内核是否有新版本。任何失败都变成 <see cref="UpdateState.Error"/>，不抛异常。</summary>
        public static async Task<CoreUpdateInfo> CheckAsync()
        {
            var item = new CoreUpdateInfo
            {
                Path = Root,
                RemoteUrl = GitUrl,
                Branch = BranchName
            };

            string localRel = ReadLocalRelease();
            item.CurrentVersion = string.IsNullOrEmpty(localRel) ? "未知" : localRel;

            bool isRepo = GitRunner.IsRepo(Root);

            // 远程最新版本号（raw 文件，不占 API 配额）
            string upRel = "";
            try
            {
                string txt = await UpdateHttp.Client.GetStringAsync(RawVersionUrl);
                upRel = ParseRelease(txt);
            }
            catch (Exception ex)
            {
                item.State = UpdateState.Error;
                item.Message = "无法访问上游版本文件：" + ex.Message;
                return item;
            }

            // 远程最新提交信息（best-effort）
            string upSha = "", upMsg = "", upDate = "";
            try
            {
                using var doc = JsonDocument.Parse(await UpdateHttp.Client.GetStringAsync(ApiCommitUrl));
                var root = doc.RootElement;
                upSha = root.GetProperty("sha").GetString() ?? "";
                upMsg = root.GetProperty("commit").GetProperty("message").GetString() ?? "";
                upMsg = upMsg.Split('\n')[0];
                upDate = root.GetProperty("commit").GetProperty("committer").GetProperty("date").GetString() ?? "";
            }
            catch { /* API 限流时静默降级 */ }

            if (!string.IsNullOrEmpty(upSha)) item.LatestVersion = GitRunner.ShortSha(upSha);
            else if (!string.IsNullOrEmpty(upRel)) item.LatestVersion = upRel;
            item.LatestMessage = string.IsNullOrEmpty(upMsg) && !string.IsNullOrEmpty(upDate)
                ? upDate.Replace("T", " ").Replace("Z", "")
                : upMsg;

            if (isRepo)
            {
                // 是 git 仓库：用提交号精确对比
                var (c1, o1, _) = GitRunner.Run("rev-parse HEAD", Root, 15000);
                var (c2, o2, _) = GitRunner.Run($"ls-remote origin refs/heads/{BranchName}", Root, 60000);
                if (c1 == 0 && c2 == 0)
                {
                    string localSha = o1.Trim();
                    string remoteSha = o2.Trim().Split('\t').FirstOrDefault() ?? "";
                    item.CurrentVersion = GitRunner.ShortSha(localSha);
                    var (c3, o3, _) = GitRunner.Run("log -1 --format=%ci", Root, 15000);
                    if (c3 == 0) item.CurrentDate = o3.Trim();
                    item.State = (localSha == remoteSha) ? UpdateState.UpToDate : UpdateState.UpdateAvailable;
                    item.Message = item.State == UpdateState.UpToDate ? "已是最新" : "有新提交可更新";
                    return item;
                }
            }

            // 非 git 仓库（或 git 不可用）：退回按 release 版本号对比
            item.CurrentVersion = string.IsNullOrEmpty(localRel) ? "未知" : localRel;
            item.LatestVersion = string.IsNullOrEmpty(upRel) ? item.LatestVersion : upRel;
            if (!string.IsNullOrEmpty(localRel) && !string.IsNullOrEmpty(upRel))
            {
                item.State = (localRel == upRel) ? UpdateState.UpToDate : UpdateState.UpdateAvailable;
                item.Message = item.State == UpdateState.UpToDate
                    ? "已是最新"
                    : $"上游已发布 {upRel}";
            }
            else
            {
                item.State = UpdateState.Unknown;
                item.Message = "无法确定版本";
            }
            return item;
        }

        /// <summary>
        /// 从上游拉取并覆盖内核源码。返回 (是否成功, 说明)。
        ///
        /// <para>只覆盖<b>上游跟踪的文件</b>：<c>config.json</c> / 模型 / 插件 / venv /
        /// 启动器 exe 都不在仓库里，不会被动到。</para>
        /// </summary>
        public static async Task<(bool ok, string msg)> UpdateAsync()
        {
            if (!GitRunner.Available) return (false, "未找到 git.exe");

            if (!Directory.Exists(Path.Combine(Root, ".git")))
            {
                var (ci, _, ei) = await Task.Run(() => GitRunner.Run("init", Root, 30000));
                if (ci != 0) return (false, "初始化仓库失败：" + GitRunner.CleanErr(ei));
            }

            // 设置/修正 remote
            var (cs, _, _) = await Task.Run(() => GitRunner.Run($"remote set-url origin {GitUrl}", Root, 15000));
            if (cs != 0)
            {
                await Task.Run(() => GitRunner.Run($"remote add origin {GitUrl}", Root, 15000));
            }

            var (cf, _, ef) = await Task.Run(() => GitRunner.Run($"fetch origin {BranchName} --depth=1", Root, 300000));
            if (cf != 0) return (false, "拉取上游失败：" + GitRunner.CleanErr(ef));

            // 关键：用 checkout -f 强制覆盖仓库内文件。
            // 不能用 reset --hard —— 对于「拷贝部署」目录（所有文件已存在但未被跟踪），
            // reset --hard 不会覆盖已存在的未跟踪文件，会导致更新完全失效（实测验证）。
            var (cch, _, ech) = await Task.Run(() => GitRunner.Run("checkout -f FETCH_HEAD -- .", Root, 300000));
            if (cch != 0) return (false, "写入更新失败：" + GitRunner.CleanErr(ech));

            // ⚠ checkout -f **只覆盖、不删除** ⇒ 上游删掉的文件会以旧版本一直留着，
            //   严重时会把新版本顶掉（2026-11-14 的 gguf 事故：残留的 __init__.py 让本地目录
            //   重新变成"真包"，抢在 pip 的 gguf 前面，启动报 ImportError）。
            //   这里补一道精确清理，判据见 PruneStaleFiles。
            int pruned = await Task.Run(() => PruneStaleFiles());

            // 对齐本地分支与 HEAD，便于下次检测（检测用的是 rev-parse HEAD）
            await Task.Run(() => GitRunner.Run($"update-ref refs/heads/{BranchName} FETCH_HEAD", Root, 30000));
            await Task.Run(() => GitRunner.Run($"symbolic-ref HEAD refs/heads/{BranchName}", Root, 30000));
            await Task.Run(() => GitRunner.Run("reset --mixed FETCH_HEAD", Root, 60000));

            var (ch, oh, _) = await Task.Run(() => GitRunner.Run("rev-parse HEAD", Root, 15000));
            string sha = ch == 0 ? GitRunner.ShortSha(oh.Trim()) : "";

            // 清理结果要如实说：-1 是「没执行」，不是「删了 0 个」——静默会让人以为已经处理过
            string note = pruned > 0
                ? $"，并清理了 {pruned} 个上游已删除的文件"
                : (pruned < 0 ? "，残留清理已跳过（读不到上游文件表）" : "");
            return (true, "内核已更新到 " + (string.IsNullOrEmpty(sha) ? BranchName : sha) + note);
        }

        /// <summary>包根那份「本包发过哪些文件」的清单名（由 <c>pack.ps1</c> 生成）</summary>
        public const string ManifestName = "forge_files.txt";

        /// <summary>
        /// 删除「上游已删除、本地仍残留」的文件，返回删除个数。
        ///
        /// <para>判据是 <c>(清单 ∪ 旧上游树) − 新上游树</c>：</para>
        /// <list type="bullet">
        /// <item>清单 = 本包发过的文件（首次更新时还没有旧树，只能靠它）；</item>
        /// <item>旧树 = 上一次更新到的上游内容（老包没有清单时的兜底）；</item>
        /// <item>新树 = 这次 fetch 到的内容，减掉它 = 上游现在不要了。</item>
        /// </list>
        ///
        /// <para>⚠ 为什么不是「本地有、新树没有就删」：那样会把用户自己放的文件一起清掉
        /// （模型、`config.json`、插件、启动器 exe、文档……全都不在任何上限里）。
        /// 必须先证明「这个路径是我们发出去的」才允许删。</para>
        ///
        /// <para>返回 <c>-1</c> 表示<b>没有执行</b>（读不到上游文件表），与「删了 0 个」区分开。</para>
        /// </summary>
        private static int PruneStaleFiles()
        {
            var (cn, newTreeOut, _) = GitRunner.Run("ls-tree -r --name-only FETCH_HEAD", Root, 60000);
            if (cn != 0) return -1;

            var newTree = SplitLines(newTreeOut);
            // ⚠ 空树只可能是「读失败」—— 绝不能在此时把所有候选当成"上游删光了"全删掉
            if (newTree.Count == 0) return -1;

            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // ① 打包清单（v0.39 起的包才有）
            try
            {
                string mf = Path.Combine(Root, ManifestName);
                if (File.Exists(mf))
                {
                    foreach (var line in File.ReadAllLines(mf)) AddRel(candidates, line);
                }
            }
            catch { /* 清单读不了就只靠旧树兜底，不中断更新 */ }

            // ② 旧上游树（老包没有清单时唯一的依据）
            var (co, oldTreeOut, _) = GitRunner.Run("ls-tree -r --name-only HEAD", Root, 60000);
            if (co == 0)
            {
                foreach (var rel in SplitLines(oldTreeOut)) candidates.Add(rel);
            }

            return PruneByLists(Root, candidates, newTree);
        }

        /// <summary>
        /// <see cref="PruneStaleFiles"/> 的纯逻辑部分（不碰 git、不联网，便于测试）。
        /// </summary>
        /// <param name="root">安装根目录</param>
        /// <param name="candidates">「我们发过 / 上次上游有」的路径并集</param>
        /// <param name="keep">上游新树里仍存在的文件</param>
        /// <returns>实际删除个数；<paramref name="keep"/> 为空时返回 -1（一条都不删）</returns>
        public static int PruneByLists(string root, IEnumerable<string> candidates, IEnumerable<string> keep)
        {
            if (string.IsNullOrEmpty(root)) return -1;

            var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (keep != null)
            {
                foreach (var k in keep)
                {
                    string s = Norm(k);
                    if (s.Length > 0) live.Add(s);
                }
            }
            if (live.Count == 0) return -1;

            if (candidates == null) return 0;

            int n = 0;
            foreach (var c in candidates)
            {
                string rel = Norm(c);
                if (rel.Length == 0) continue;
                if (rel.StartsWith("#", StringComparison.Ordinal)) continue; // 清单头注释
                if (live.Contains(rel)) continue;                       // 上游还有，不动
                if (rel.EndsWith(".gitkeep", StringComparison.OrdinalIgnoreCase)) continue; // 骨架占位，不是上游内容
                if (!TryResolve(root, rel, out string full)) continue;  // 越界/可疑路径一律不碰
                try
                {
                    if (File.Exists(full)) { File.Delete(full); n++; }
                }
                catch { /* 单个删不掉（占用 / 权限）不该拖垮整次更新 */ }
            }
            return n;
        }

        /// <summary>清单里的一行 → 归一化路径并收进集合（跳过空行与 <c>#</c> 注释）</summary>
        private static void AddRel(HashSet<string> set, string line)
        {
            string s = Norm(line);
            if (s.Length == 0) return;
            if (s.StartsWith("#", StringComparison.Ordinal)) return;
            set.Add(s);
        }

        /// <summary>统一成「正斜杠 + 无首尾空白」；顺手剥掉 BOM（PS 5.1 的 UTF8 会写）</summary>
        private static string Norm(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Trim().TrimStart('\uFEFF').Replace('\\', '/').Trim();
        }

        private static List<string> SplitLines(string text)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(text)) return list;
            foreach (var line in text.Split('\n'))
            {
                string s = Norm(line);
                if (s.Length > 0) list.Add(s);
            }
            return list;
        }

        /// <summary>
        /// 把清单里的相对路径落到 <paramref name="root"/> 之下；越界的一律拒绝。
        ///
        /// <para>⚠ 清单是<b>随包发出去</b>的文件，在别人机器上是可以被改的。这里不能假定它可信：
        /// <c>..</c> / 绝对路径 / 盘符 / 解析后跑到根外，全部当作"不认"——宁可少删一个文件，
        /// 也不能让一份被改过的清单把用户盘上的东西删掉。</para>
        /// </summary>
        private static bool TryResolve(string root, string rel, out string full)
        {
            full = "";   // 失败时留空串 —— 调用方只看返回值，不当它是合法路径
            if (rel.Length == 0) return false;
            if (rel[0] == '/' || rel[0] == '\\') return false;
            if (rel.Length > 1 && rel[1] == ':') return false;          // C:/...
            foreach (var seg in rel.Split('/'))
            {
                if (seg.Length == 0 || seg == "." || seg == "..") return false;
            }
            try
            {
                string r = Path.GetFullPath(root)
                               .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string c = Path.GetFullPath(Path.Combine(r, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!c.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
                full = c;
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// 刚更新完的内核：<b>本地只读</b>地把它刷成"已是最新"（不联网）。
        ///
        /// <para>与 <see cref="ExtensionManager.MarkUpdated"/> 是对称的两件事，
        /// 理由也一样：更新完只需要刷新<b>受影响的那一项</b>。老写法是收尾再跑一次
        /// 完整检测（要打 GitHub 的 raw 文件 + API + <c>ls-remote</c> 三个网络请求），
        /// 只为了把一行字从"可更新"改成"已是最新"。</para>
        ///
        /// <para>⚠ 同样<b>只在更新成功之后调</b> —— 它直接断言
        /// <see cref="UpdateState.UpToDate"/>。</para>
        /// </summary>
        public static void MarkUpdated(CoreUpdateInfo item)
        {
            if (item == null) return;

            item.Path = Root;
            item.RemoteUrl = GitUrl;
            item.Branch = BranchName;

            string rel = ReadLocalRelease();

            // 优先用提交号：界面上两边显示的是同一种东西，才好对比
            if (GitRunner.IsRepo(Root))
            {
                var (sha, date) = GitRunner.HeadOf(Root);
                if (!string.IsNullOrEmpty(sha))
                {
                    item.CurrentVersion = GitRunner.ShortSha(sha);
                    item.CurrentDate = date;
                }
                else if (!string.IsNullOrEmpty(rel))
                {
                    item.CurrentVersion = rel;
                }
            }
            else if (!string.IsNullOrEmpty(rel))
            {
                item.CurrentVersion = rel;
            }

            item.LatestVersion = item.CurrentVersion;   // 刚对齐过，两边就是同一个提交
            item.LatestMessage = "";
            item.State = UpdateState.UpToDate;
            item.Message = "已是最新";
        }

        /// <summary>读本地 <c>modules_forge/forge_version.py</c> 里的 release 号（读不到返回空串）</summary>
        public static string ReadLocalRelease()
        {
            try
            {
                string f = Path.Combine(Root, "modules_forge", "forge_version.py");
                if (!File.Exists(f)) return "";
                return ParseRelease(File.ReadAllText(f));
            }
            catch { return ""; }
        }

        /// <summary>
        /// 从 <c>forge_version.py</c> 的内容里抓 <c>release = "..."</c> 那一行。
        ///
        /// <para>⚠ 必须用 <c>^release\s*=</c> 这种<b>行首锚定 + 等号</b>的判据，
        /// 不能只判 <c>StartsWith("release")</c> —— 同文件里还有
        /// <c>release_codename = "..."</c> 这个键，只判前缀的话，
        /// 只要它排在上面就会被取成版本号（值恰好也是一串带引号的文本，不报错）。</para>
        /// </summary>
        public static string ParseRelease(string content)
        {
            if (string.IsNullOrEmpty(content)) return "";

            foreach (var line in content.Split('\n'))
            {
                var m = System.Text.RegularExpressions.Regex.Match(line, @"^\s*release\s*=\s*(.+?)\s*$");
                if (m.Success) return m.Groups[1].Value.Trim().Trim('"', '\'', ' ');
            }
            return "";
        }
    }
}
