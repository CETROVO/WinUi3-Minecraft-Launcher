using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>本机装的一份基岩版（微软商店包）。</summary>
    public sealed class BedrockInstall
    {
        public string Name { get; set; } = "";
        public string FamilyName { get; set; } = "";
        public string Version { get; set; } = "";
        public string InstallLocation { get; set; } = "";

        public bool IsPreview => Name.Contains("Beta", StringComparison.OrdinalIgnoreCase);

        public string DisplayName => IsPreview ? "Minecraft 基岩版（预览版）" : "Minecraft 基岩版";
    }

    /// <summary>
    /// 基岩版是 UWP/MSIX 应用，没法像 Java 版那样拼命令行启动。
    /// 这里只做两件事：问系统「装没装、装在哪」，然后用 shell:appsFolder 把它拉起来。
    /// 登录、正版校验全交给基岩版自己——WML 不碰 Xbox Live 令牌。
    /// </summary>
    public static class BedrockService
    {
        private const string StoreProductId = "9NBLGGH2JHXJ";
        private const string StoreUri = "ms-windows-store://pdp/?productid=" + StoreProductId;

        private static readonly SemaphoreSlim Gate = new(1, 1);

        /// <summary>扫描本机的基岩版（正式 + 预览）。没装返回空列表。</summary>
        public static async Task<List<BedrockInstall>> DetectAsync(CancellationToken ct = default)
        {
            var result = new List<BedrockInstall>();

            await Gate.WaitAsync(ct);
            try
            {
                var script = @"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$ErrorActionPreference = 'SilentlyContinue'
foreach ($n in @('Microsoft.MinecraftUWP','Microsoft.MinecraftWindowsBeta')) {
  Get-AppxPackage -Name $n | ForEach-Object {
    if ($_.Status -eq 'Ok' -and $_.PackageFamilyName) {
      ($_.Name, $_.PackageFamilyName, $_.Version.ToString(), $_.InstallLocation) -join '|'
    }
  }
}";

                var output = await RunPowerShellAsync(script, ct);

                foreach (var raw in output.Split('\n'))
                {
                    var line = raw.Trim();
                    if (line.Length == 0) continue;

                    var parts = line.Split('|');
                    if (parts.Length < 2) continue;

                    result.Add(new BedrockInstall
                    {
                        Name = parts[0].Trim(),
                        FamilyName = parts[1].Trim(),
                        Version = parts.Length > 2 ? parts[2].Trim() : "",
                        InstallLocation = parts.Length > 3 ? parts[3].Trim() : ""
                    });
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogService.Warn($"[Bedrock] 扫描基岩版失败：{ex.Message}");
            }
            finally
            {
                Gate.Release();
            }

            return result;
        }

        /// <summary>用 explorer 走 shell:appsFolder 拉起 UWP 应用。</summary>
        public static (bool ok, string message) Launch(BedrockInstall install)
        {
            if (install == null || string.IsNullOrWhiteSpace(install.FamilyName))
                return (false, "没拿到基岩版的包标识（PackageFamilyName），可能是商店包损坏。");

            try
            {
                var aumid = install.FamilyName + "!App";
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "shell:appsFolder\\" + aumid,
                    UseShellExecute = true
                });

                LogService.Info($"[Bedrock] 启动 {install.DisplayName} {install.Version}（{aumid}）");
                return (true, "");
            }
            catch (Exception ex)
            {
                LogService.Warn($"[Bedrock] 启动失败：{ex.Message}");

                // 最后的兜底：让系统按 minecraft:// 协议去找默认应用
                try
                {
                    Process.Start(new ProcessStartInfo("minecraft://") { UseShellExecute = true });
                    return (true, "");
                }
                catch { }

                return (false, ex.Message);
            }
        }

        public static void OpenStore()
        {
            try
            {
                Process.Start(new ProcessStartInfo(StoreUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                LogService.Warn($"[Bedrock] 打开商店失败：{ex.Message}");
            }
        }

        private static async Task<string> RunPowerShellAsync(string script, CancellationToken ct)
        {
            // -EncodedCommand 走 Base64(UTF-16LE)，省得为引号和中文转义打补丁
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };

            using var p = Process.Start(psi);
            if (p == null) return "";

            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();

            try
            {
                await p.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(20), ct);
            }
            catch (TimeoutException)
            {
                try { p.Kill(true); } catch { }
                LogService.Warn("[Bedrock] PowerShell 查询超时");
                return "";
            }

            return await stdoutTask;
        }
    }
}
