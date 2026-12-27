param()

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    throw "未找到系统自带 C# 编译器：$csc"
}

$out = Join-Path $root 'VideoShrink.exe'
& $csc /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 `
    /out:"$out" `
    /win32manifest:"$root\src\app.manifest" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    "$root\src\VideoShrink.cs"

if ($LASTEXITCODE -ne 0) {
    throw "编译失败，退出码 $LASTEXITCODE"
}

Write-Host "已生成 $out"
