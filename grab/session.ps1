# 一问一答地驱动 TpacGrab serve：发一行请求、等它回一行再发下一行，打出每条请求的耗时（ms，从发出到收到回行）。
# 不能把请求文件整个管道进 serve：读线程一下子读完，末尾的 quit / EOF 把还排着的全部取消（td-test-2 实测只做了 connect，2026-11-30）。
# 用法：powershell -NoProfile -ExecutionPolicy Bypass -File session.ps1 -Requests req.jsonl [-Exe ...\TpacGrab.exe] [-Mock]
#   req.jsonl 每行一个 JSON 请求（空行、# 开头的行跳过）；真机先 set UNDT_TPAC_SDK=...（子进程继承）。日志（stderr）照常打到控制台。
#   脚本结束时关 stdin：TpacGrab 先关发射（读回确认）再断开、退出——请求里漏了 stop / quit 也不会把发射留着。
param(
    [Parameter(Mandatory = $true)][string]$Requests,
    [string]$Exe = '',
    [switch]$Mock
)
if ($Exe -eq '') {
    $Exe = Join-Path $PSScriptRoot 'bin\TpacGrab.exe'                                   # 远程：和 bin\ 放在一起
    if (-not (Test-Path $Exe)) { $Exe = Join-Path $PSScriptRoot '..\bin\TpacGrab.exe' }  # 仓库里：grab\session.ps1
}
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $Exe
$psi.Arguments = $(if ($Mock) { '--mock serve' } else { 'serve' })
$psi.UseShellExecute = $false
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$p = [System.Diagnostics.Process]::Start($psi)
try {
    foreach ($line in [System.IO.File]::ReadAllLines((Resolve-Path $Requests).Path)) {
        if ($line.Trim().Length -eq 0 -or $line.TrimStart().StartsWith('#')) { continue }
        $cmd = if ($line -match '"cmd"\s*:\s*"(\w+)"') { $Matches[1] } else { '?' }
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $p.StandardInput.WriteLine($line)
        $p.StandardInput.Flush()
        $resp = $p.StandardOutput.ReadLine()
        if ($null -eq $resp) { Write-Output 'TpacGrab exited'; break }
        $short = $resp -replace '"ascan":\[[^\]]*\]', '"ascan":[...]'
        if ($short.Length -gt 520) { $short = $short.Substring(0, 340) + ' ... ' + $short.Substring($short.Length - 170) }   # 留尾巴：status 的 emission_off_pending 在最后
        Write-Output ('{0,8} ms  {1,-9} {2}' -f $sw.ElapsedMilliseconds, $cmd, $short)
    }
}
finally {
    $p.StandardInput.Close()
    if (-not $p.WaitForExit(60000)) { Write-Output 'TpacGrab did not exit within 60 s' }
}