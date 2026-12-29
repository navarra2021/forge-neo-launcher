using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ForgeNeoLauncher
{
    /// <summary>
    /// <c>deploy.json</c> —— 部署产物的清单，放在包根目录。
    ///
    /// 它回答三个问题：
    /// <list type="number">
    ///   <item>这个包是在哪台机器、什么时候装好的（出问题时能对得上）</item>
    ///   <item>装的哪条 CUDA 支线、哪个 torch、用的哪个镜像档位（换机器时能照抄）</item>
    ///   <item>Python 是随包带的还是现场下载的（排查环境来源）</item>
    /// </list>
    ///
    /// <para><b>⚠ 这个文件绝对不能进发布包</b>：它记录了部署机器的绝对路径与时间戳，
    /// 部署向导以实际文件状态为准，旧记录只用于诊断及识别原 Python 路径。
    /// 打包脚本已把它列入排除清单（见 <c>pack.ps1</c>）。</para>
    /// </summary>
    internal sealed class DeployState
    {
        [JsonPropertyName("schema")] public int Schema { get; set; } = 1;

        /// <summary>部署时的包根目录（绝对路径）</summary>
        [JsonPropertyName("rootDir")] public string RootDir { get; set; } = "";

        /// <summary>部署完成时间（本地时间，ISO 8601）</summary>
        [JsonPropertyName("deployedAt")] public string DeployedAt { get; set; } = "";

        /// <summary>CUDA 支线，如 cu130</summary>
        [JsonPropertyName("cudaBranch")] public string CudaBranch { get; set; } = "";

        /// <summary>torch 版本，如 2.13.0</summary>
        [JsonPropertyName("torchVersion")] public string TorchVersion { get; set; } = "";

        /// <summary>venv 里解释器的版本，如 3.13.14</summary>
        [JsonPropertyName("pythonVersion")] public string PythonVersion { get; set; } = "";

        /// <summary>下载源档位：cn / official / custom</summary>
        [JsonPropertyName("mirrorProfile")] public string MirrorProfile { get; set; } = "";

        /// <summary>Python 来源：bundled（随包携带）/ downloaded（现场下载）</summary>
        [JsonPropertyName("runtimeSource")] public string RuntimeSource { get; set; } = "bundled";

        /// <summary>写入这份状态的启动器版本，便于回溯</summary>
        [JsonPropertyName("launcherVersion")] public string LauncherVersion { get; set; } = "";

        private static readonly JsonSerializerOptions WriteOpts = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        /// <summary>读取；文件不存在或内容损坏都返回 null。</summary>
        public static DeployState? TryLoad(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json)) return null;
                return JsonSerializer.Deserialize<DeployState>(json);
            }
            catch
            {
                // 状态文件坏掉时仍可以检查实际环境。
                return null;
            }
        }

        /// <summary>写入；失败返回 false（不抛异常，调用方提示即可）</summary>
        public bool Save(string path)
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, JsonSerializer.Serialize(this, WriteOpts));
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>按当前实际环境采集一份状态</summary>
        public static DeployState Capture(string cudaBranch, string torchVersion,
                                          string mirrorProfile, string pythonVersion)
        {
            return new DeployState
            {
                Schema = 1,
                RootDir = AppPaths.Root,
                DeployedAt = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
                CudaBranch = cudaBranch ?? "",
                TorchVersion = torchVersion ?? "",
                PythonVersion = pythonVersion ?? "",
                MirrorProfile = mirrorProfile ?? "",
                RuntimeSource = AppPaths.FindBundledPython() != null ? "bundled" : "downloaded",
                LauncherVersion = AppInfo.Version
            };
        }

        /// <summary>是否需要创建或修复部署环境。</summary>
        public static bool NeedsDeploy() => Inspect() != DeployStatus.Ready;

        /// <summary>
        /// 检测包的就位状态 —— 界面据此决定「显示体检清单 / 亮一键部署按钮 / 还是提示重解压」。
        ///
        /// 已有环境可使用随包或外部 Python。只在创建和重建时要求随包 uv。
        /// </summary>
        public static DeployStatus Inspect()
        {
            // 内核是跑起来的前提，缺了它什么都免谈
            if (!AppPaths.CoreOk) return DeployStatus.Broken;

            return VenvEnvironment.Inspect().Status switch
            {
                VenvStatus.Ready => DeployStatus.Ready,
                VenvStatus.Relocated => DeployStatus.NeedsRelocationRepair,
                VenvStatus.Invalid => DeployStatus.InvalidVenv,
                _ => AppPaths.CanCreateVenv ? DeployStatus.NeedsVenv : DeployStatus.Broken
            };
        }

        /// <summary>一行摘要，写日志用</summary>
        public string Summary()
        {
            if (string.IsNullOrEmpty(DeployedAt)) return "（无部署记录）";
            var parts = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrEmpty(CudaBranch)) parts.Add(CudaBranch);
            if (!string.IsNullOrEmpty(TorchVersion)) parts.Add("torch " + TorchVersion);
            if (!string.IsNullOrEmpty(PythonVersion)) parts.Add("Python " + PythonVersion);
            if (!string.IsNullOrEmpty(MirrorProfile)) parts.Add("源=" + MirrorProfile);
            return $"部署于 {DeployedAt} · {string.Join(" · ", parts)}";
        }
    }

    /// <summary>包的就位状态 —— 决定启动时是否自动切到「一键部署」页</summary>
    internal enum DeployStatus
    {
        /// <summary>虚拟环境结构已就位，启动前仍需运行解释器校验。</summary>
        Ready,

        /// <summary>包是完整的（源码 / Python / uv 都在），只差 venv 没建 —— 一键部署能修</summary>
        NeedsVenv,

        NeedsRelocationRepair,

        InvalidVenv,

        /// <summary>包里缺必需文件（解压不完整 / 被杀软吞了）—— 部署也救不了，只能重新解压</summary>
        Broken
    }
}
