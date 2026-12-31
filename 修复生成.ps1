# WML 清理并重新生成脚本
# 用法：在本文件上右键“使用 PowerShell 运行”；
#       或在项目目录执行  .\修复生成.ps1            （默认 x64）
#                        .\修复生成.ps1 x86        （32 位调试机）
# 作用：关闭残留编译进程 -> 删除 bin/obj -> 清 NuGet 缓存 -> 还原 -> 编译，
#       专门处理 MSB4068 / “interop.targets 未能导入” / WMC9999 / 生成失败但无报错 这类缓存损坏。

param(
    [string]$Platform = "x64"
)

$ErrorActionPreference = "Continue"
Set-Location -Path $PSScriptRoot

function Write-Step($msg) {
    Write-Host ""
    Write-Host "==> $msg" -ForegroundColor Cyan
}

Write-Host "WML 清理重新生成（平台：$Platform）" -ForegroundColor Green
Write-Host "项目目录：$PSScriptRoot"

# 1) 提示关闭 VS / 结束可能锁文件的进程
$vs = Get-Process -Name devenv -ErrorAction SilentlyContinue
if ($vs) {
    Write-Host ""
    Write-Host "检测到 Visual Studio 正在运行。请先完全关闭 VS（包括这个解决方案），" -ForegroundColor Yellow
    Write-Host "否则 bin/obj 里的文件可能被占用删不掉。" -ForegroundColor Yellow
    $ans = Read-Host "已经关闭 VS 了吗？输入 Y 继续，其它键退出"
    if ($ans -ne "Y" -and $ans -ne "y") { exit 0 }
}

Get-Process -Name "WinUi3-Minecraft-Launcher" -ErrorAction SilentlyContinue |
    Stop-Process -Force -ErrorAction SilentlyContinue

# 2) 删除所有项目的 bin / obj（脚本放在解决方案根或项目目录都能递归找到）
Write-Step "删除 bin / obj"
$dirs = @()
if (Test-Path ".\bin") { $dirs += ".\bin" }
if (Test-Path ".\obj") { $dirs += ".\obj" }
$dirs += Get-ChildItem -Path . -Recurse -Directory -Force -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -in @("bin", "obj") -and $_.FullName -notmatch "\\packages\\" }

foreach ($d in $dirs | Select-Object -Unique FullName) {
    try {
        Remove-Item -LiteralPath $d.FullName -Recurse -Force -ErrorAction Stop
        Write-Host "  已删除 $($d.FullName)"
    }
    catch {
        Write-Host "  删除失败（可能被占用）：$($d.FullName)" -ForegroundColor Red
        Write-Host "  $($_.Exception.Message)" -ForegroundColor DarkRed
    }
}

# 3) 清 NuGet HTTP 缓存（不删已解压的包，安全；只清下载缓存，损坏的 nupkg 会重下）
Write-Step "清理 NuGet 缓存"
try { dotnet nuget locals http-cache --clear | Out-Host } catch { }

# 4) 还原（必须带 Platform，否则 WinUI 的 x86/x64 条件包还原不对）
Write-Step "还原 NuGet 包（-$Platform）"
dotnet restore -p:Platform=$Platform
if ($LASTEXITCODE -ne 0) {
    Write-Host "NuGet 还原失败。若提示 WindowsAppSDK 2.7.0 包损坏，可手动删除：" -ForegroundColor Yellow
    Write-Host "  $env:USERPROFILE\.nuget\packages\microsoft.windowsappsdk\2.7.0" -ForegroundColor Yellow
    Write-Host "然后重新运行本脚本。" -ForegroundColor Yellow
    Read-Host "按回车退出"; exit 1
}

# 5) 命令行编译 Debug，验证 markup targets 是否恢复
Write-Step "编译 Debug（-$Platform）"
dotnet build -c Debug -p:Platform=$Platform --no-restore
if ($LASTEXITCODE -eq 0) {
    Write-Host ""
    Write-Host "编译成功。现在可以重新打开 Visual Studio 按 F5。" -ForegroundColor Green
}
else {
    Write-Host ""
    Write-Host "仍然失败。请把本窗口里【最前面的红色 error 行】完整复制发给我" -ForegroundColor Yellow
    Write-Host "（VS 错误列表常常只显示连带错误，命令行输出里才有真正的根因）。" -ForegroundColor Yellow
}

Write-Host ""
Read-Host "按回车关闭"
