using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 基岩版旁加载：官方只通过微软商店/MSIX 分发，WML 不提供盗版包下载。
    /// 用户自备合法的 .msixbundle/.appx/.msix/.appxbundle 后，这里负责调用
    /// PowerShell 的 Add-AppxPackage 完成当前用户级安装（等价于双击安装包，但能拿到错误输出）。
    /// </summary>
    public static class BedrockSideloadService
    {
        public static readonly string[] SupportedExtensions =
            { ".msixbundle", ".appxbundle", ".msix", ".appx" };

        public static bool IsSupportedPackage(string path)
        {
            var ext = Path.GetExtension(path);
            return Array.Exists(SupportedExtensions, e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 安装一个本地 MSIX 包。返回是否成功 + 给用户看的说明（含常见 HRESULT 的人话解释）。
        /// </summary>
        public static async Task<(bool ok, string message)> InstallAsync(string packagePath, IProgress<string>? output = null)
        {
            if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
                return (false, "安装包不存在，请重新选择文件。");

            if (!IsSupportedPackage(packagePath))
                return (false, "不支持的文件类型，请选择 .msixbundle / .appxbundle / .msix / .appx 安装包。");

            try
            {
                // 单引号转义：PowerShell 路径里的 ' 要写成 ''
                var psPath = packagePath.Replace("'", "''");
                var args =
                    "-NoProfile -ExecutionPolicy Bypass -NonInteractive -Command \"" +
                    $"$ErrorActionPreference='Stop';" +
                    $"Add-AppxPackage -Path '{psPath}' -ForceApplicationShutdown;" +
                    "\"";

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using var p = Process.Start(psi);
                if (p == null) return (false, "无法启动 PowerShell 进行安装。");

                var stdout = new StringBuilder();
                var stderr = new StringBuilder();

                p.OutputDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    stdout.AppendLine(e.Data);
                    output?.Report(e.Data);
                };
                p.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    stderr.AppendLine(e.Data);
                    output?.Report(e.Data);
                };

                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                await p.WaitForExitAsync();

                if (p.ExitCode == 0)
                {
                    return (true, "安装完成。回到 WML 再点一次启动即可。");
                }

                var raw = stderr.Length > 0 ? stderr.ToString() : stdout.ToString();
                return (false, ExplainFailure(p.ExitCode, raw));
            }
            catch (Exception ex)
            {
                return (false, $"调用安装程序失败：{ex.Message}");
            }
        }

        /// <summary>把 Add-AppxPackage 常见错误码翻译成可操作的建议。</summary>
        private static string ExplainFailure(int exitCode, string raw)
        {
            var text = raw ?? "";

            if (text.Contains("0x80073CFF") || text.Contains("部署失败") && text.Contains("开发人员"))
            {
                return "系统拒绝旁加载（0x80073CFF）。\n\n" +
                       "请在「设置 → 隐私和安全性 → 开发者选项」里打开“开发人员模式”，" +
                       "或在“开发者选项 → 应用安装”里允许旁加载应用，然后重试。\n\n原始信息：" + Trim(text);
            }

            if (text.Contains("0x80073D02"))
            {
                return "基岩版正在运行，文件被占用（0x80073D02）。请先完全关闭游戏（含后台进程）再安装。";
            }

            if (text.Contains("0x80073CF3") || text.Contains("依赖") || text.Contains("Dependency"))
            {
                return "缺少依赖组件（通常是 Windows App Runtime / VC++ 运行库或 Xbox 相关组件）。\n" +
                       "请先通过微软商店完成系统组件更新，或安装包自带的依赖后重试。\n\n原始信息：" + Trim(text);
            }

            if (text.Contains("0x80073CFB") || text.Contains("已安装") || text.Contains("already installed"))
            {
                return "已经安装了同版本或更高版本，无需重复安装。\n\n原始信息：" + Trim(text);
            }

            if (text.Contains("0x80070005") || text.Contains("拒绝访问") || text.Contains("Access is denied"))
            {
                return "权限不足或被安全软件拦截（0x80070005）。请用管理员身份运行 WML，或检查杀毒软件拦截记录。";
            }

            return $"安装失败（退出码 {exitCode}）。\n\n{Trim(text)}";
        }

        private static string Trim(string text)
        {
            text = text.Trim();
            return text.Length > 800 ? text[..800] + "…" : text;
        }
    }
}
