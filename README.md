<div align="center">

<img src="launcher-src/Assets/home-banner.jpg" width="760" alt="Forge Neo 启动器 · 首页">

# Forge Neo 启动器

**给 [sd-webui-forge-neo](https://github.com/Haoming02/sd-webui-forge-classic/tree/neo) 的 Windows 图形化启动器**

一键启动 · 实时日志 · 环境体检 · 便携部署 · 疑难解答 · 主题切换

![License](https://img.shields.io/badge/license-AGPL--3.0-blue)
![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20x64-0078D4)
![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)

</div>

---

一个单文件、免安装的 WPF 启动器。把 exe 丢进 Forge Neo 根目录双击就行 —— 不用记命令行参数，不用开黑窗口；环境缺什么它会告诉你，缺虚拟环境能一键建好。

**系统要求**：Windows 10 / 11（x64）。**不需要预装 .NET** —— 运行时已经打进 exe 了。

## 功能

| 模块 | 说明 |
|---|---|
| **首页** | 大字启动按钮、常用文件夹快捷入口、运行状态一览 |
| **一键部署** | 打开即体检：内核文件 → venv → 随包运行时；部署前还做系统预检（路径 / 磁盘 / 权限 / 长路径 / 杀软 / 显卡），硬性不合格会直接拦截并把现有文件留在原地 |
| **实时日志** | 直接读 Forge 的 stdout，不伪造百分比；跑图时进度按真实 tqdm 走 |
| **内核更新** | 检测上游仓库的分支与提交，只更新 Forge Neo 本体 |
| **插件管理** | 独立一页：列出全部扩展（含手动解压、没有 `.git` 的那些），装 / 卸 / 启停 / 逐项更新 |
| **模型管理** | 独立一页：列出每个模型目录里**有什么文件、多大**（含你自己建的目录与高级选项里追加的目录），可搜索、可一键打开。**只列模型本身** —— 伴生的 `.civitai.info` / `.preview.png` / `.json` / `.sha256`、以及上游自带的占位说明会被自动收起来（收掉了多少会写在界面上） |
| **PyTorch 环境** | 按显卡挑选 CUDA 支线（cu134 默认 / cu130 / cu132 / cu128 / cu126）与对应的 torch / torchvision，独立安装进 venv |
| **疑难解答** | 独立一页：8 项只读环境体检 + 安全可逆的排障操作（安全模式启动、备份并重置 WebUI 配置、打开日志、清 tmp 缓存）+ 一键导出脱敏诊断包 |
| **高级选项** | 常用命令行参数可视化（含服务端口，被占用时可自动让位），含参数预览 |
| **依赖下载源** | 国内加速（清华 TUNA PyPI + 上海交大 torch wheel，默认）/ 官方源，一键切换 |
| **主题** | 浅色 / 深色，偏好写进 `launcher.cfg` |

## 快速开始

1. 到 [Releases](../../releases) 下载 `ForgeNeoLauncher.exe`；
2. 把它放进 **Forge Neo 的根目录**（与 `launch.py`、`webui.py` 同级）；
3. 双击运行。

启动器用 exe 自身的位置推断 Forge 根目录，不需要配置路径。部署完成之后**不要再移动目录** —— `venv` 里的 `pyvenv.cfg` 记的是解释器的绝对路径。

### 首次启动会发生什么

打开时先做一次体检，结果是三态之一：

| 状态 | 条件 | 界面表现 |
|---|---|---|
| `Ready` | 内核齐备 + venv 可用 | 直接进日志页，无角标 |
| `NeedsVenv` | 内核齐备，但没有 venv | 自动切到【一键部署】，按钮亮起 |
| `Broken` | 内核文件缺失 | 切到部署页但按钮禁用，提示重新解压 |

`NeedsVenv` 时点【开始部署】即可。它只做一件事：用随包的 Python 与 uv 建好 venv（约 1 秒）。**之后 Forge 自己会去装 torch 等依赖**，首次约 4–5 GB，耗时取决于网速。

> 为什么依赖不代劳：哪个 torch 配哪个 torchvision、xformers / sageattention / flash-attn 各配什么版本，上游 `prepare_environment()` 里写得清清楚楚，而且**随版本变化**。启动器另起一套等于把它抄第二遍，上游一升级就失配。

## 自己构建

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

产物为 `_published\ForgeNeoLauncher.exe` —— 自包含单文件，约 63 MB。

## 目录结构

```
launcher-src/
  App.xaml(.cs)          程序入口
  MainWindow.xaml(.cs)   主界面（侧栏导航 + 各视图）
  AppPaths.cs            所有路径的唯一来源（随 exe 位置自适应）
  AppInfo.cs             版本号与代号
  LauncherConfig.cs      launcher.cfg 读写
  AdvancedOptions.cs     高级选项模型 → 启动参数
  DownloadSource.cs      下载源（镜像 / 官方）
  DeployState.cs         三态体检
  DeployManager.cs       建 venv 与部署/启动前预检的落地
  VenvEnvironment.cs     随包环境检查与搬移后修复（pyvenv.cfg / 解释器 / pip）
  TorchManager.cs        PyTorch 环境
  PortGuard.cs           端口探测与归属判断（是谁占着）
  Troubleshooter.cs      疑难解答：环境体检、可逆排障操作、诊断包
  ProxyEnv.cs            子进程环境变量（NO_PROXY 合并等）
  ExtensionPatches.cs    扩展补丁（拉起 Forge 前重打）
  UpdateHttp.cs          HTTPS 拉取（GitHub 要带 UA，否则 403）
  UpdateInfo.cs          两个更新模型 + UpdateState
  CoreUpdater.cs         内核的检测与更新
  ExtensionManager.cs    插件：扫描 / 检测 / 更新 / 装 / 卸 / 启停
  ModelCatalog.cs        模型目录的扫描 / 体积 / 过滤（清单派生自磁盘）
  GitRunner.cs           所有 git 调用的唯一收口
  RecycleBin.cs          删除走系统回收站
  HomeFolders.cs         首页文件夹入口
  Theme.cs  UiFx.cs      主题与动效
build.ps1                构建脚本
```

> 更新检测一旦成功，界面只刷新**受影响的那一项**（读一次本地 HEAD，不联网）—— 会发网络请求的只有你亲手点的【检测内核更新】/【检测插件更新】。

## 设计上的一条主线

界面不直接拼命令行，命令行也不反向解析界面 —— 两边都从同一个模型投影出来，所以**预览里看到什么，实际启动就用什么**。`AppPaths` 同理：所有路径只从一个地方推导，没有第二份真相。

同样的道理也用在【模型管理】上：那一页显示的目录**来自磁盘本身**（扫 `models\` 下真实存在的子目录），
而不是照着一张写死的清单念 —— 所以你**自己建的目录**、以及上游新增的目录都会自动出现，不会"明明放在那儿、列表里却没有"。

搜索也是这条主线的延伸：**数据层给全量，显示层才裁剪**。卡片一次只画前 50 项是为了界面不卡，
但**搜索是在全部文件里搜**的 —— 磁盘上有几百个 LoRA 时，敲名字照样能翻到排在第 60、第 100 位的那一个。
（如果反过来、先把数据砍到 50 项再搜，就会变成"模型明明躺着、搜索却命中 0 张卡"——`v0.35` 修掉的正是这个。）

同一页还有一条同样"只错一头"的取舍：**该显示什么，也得一分为二**。真实目录里 `xxx.safetensors`
旁边常常挨着 `xxx.civitai.info`、`xxx.preview.png`、`xxx.json`，老下载还会带 `xxx.sha256`
和上游的 `Put LoRA here.txt`（一个 814 项的 Lora 目录里有 593 项不是模型）。`v0.36` 起把它们收起来，
但方向只有一个 —— **错误只能是"多显示一个附属文件"，绝不能是"少显示一个模型"**：
只有"名字带明确标记"、或"元数据后缀且旁边真有同名模型"的才收，拿不准则保留
（`interrogators\model.json` 这种就是被正确留下来的）。数据层依旧是全量，卡片头的计数与体积
依然是磁盘事实，只是画出来的那一份换成了 `Visible()` 的产出。

## 与 Forge Neo 的关系

本仓库**只包含启动器源码**，不含 sd-webui-forge-neo 的任何代码。启动器以「启动子进程 + 传递命令行参数」的方式驱动 Forge，属于独立程序。

Forge Neo 本体请到上游仓库获取。

## 许可证

[AGPL-3.0](LICENSE)。© 2026 NavarraCN
