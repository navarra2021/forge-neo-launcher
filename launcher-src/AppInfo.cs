namespace ForgeNeoLauncher
{
    /// <summary>
    /// 版本由 .csproj 的 &lt;Version&gt; 生成，单文件发布时也可直接读取程序集元数据。
    /// </summary>
    public static class AppInfo
    {
        /// <summary>
        /// 启动器版本号。0.x 阶段采用「线性递进」编号：
        /// 0.1 → 0.9 → 0.10 → 0.19 → 0.100（十进制进位，不是语义化的 major.minor.patch）。
        /// 故用两段式写法，以便自然支持 0.10、0.100 这类编号。
        /// </summary>
        private static readonly System.Version BuildVersion = typeof(AppInfo).Assembly.GetName().Version!;
        public static string Version { get; } = BuildVersion.ToString(2);

        /// <summary>版本代号 / 里程碑说明</summary>
        public const string Codename = "防微杜渐";

        /// <summary>带 v 前缀的简短版本（如 v0.9）</summary>
        public static string Short => "v" + Version;

        /// <summary>完整显示（如 v0.9 · 高级选项）</summary>
        public static string Full => $"v{Version} · {Codename}";

        /// <summary>诊断日志中的完整程序集版本。</summary>
        public static string AssemblyVersionText => BuildVersion.ToString();
    }
}
