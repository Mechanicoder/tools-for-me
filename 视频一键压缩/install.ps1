param([switch]$Uninstall)

$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'VideoShrink.exe'
$exts = @('.mp4', '.mkv', '.mov', '.avi', '.wmv', '.flv', '.m4v', '.ts', '.webm', '.mpg', '.mpeg', '.3gp')
$verbs = @(
    @{ Key = 'VideoShrinkCompat'; Label = '一键压缩（兼容 H.264）'; Mode = 'compat' },
    @{ Key = 'VideoShrinkMin';    Label = '一键极限压缩（体积最小）'; Mode = 'min' }
)

if ($Uninstall) {
    foreach ($ext in $exts) {
        foreach ($v in $verbs) {
            $path = "HKCU:\Software\Classes\SystemFileAssociations\$ext\shell\$($v.Key)"
            if (Test-Path $path) { Remove-Item -Path $path -Recurse -Force }
        }
    }
    Write-Host '右键菜单已移除。'
    return
}

if (-not (Test-Path $exe)) {
    throw "未找到 $exe，请先运行 build.ps1 编译。"
}
if (-not (Test-Path (Join-Path $PSScriptRoot 'bin\ffmpeg.exe'))) {
    Write-Warning '未找到 bin\ffmpeg.exe，转换将因缺少组件而失败。'
}

foreach ($ext in $exts) {
    $base = "HKCU:\Software\Classes\SystemFileAssociations\$ext\shell"
    foreach ($v in $verbs) {
        $key = Join-Path $base $v.Key
        New-Item -Path $key -Force | Out-Null
        Set-ItemProperty -Path $key -Name '(default)' -Value $v.Label
        New-ItemProperty -Path $key -Name 'MultiSelectModel' -Value 'Player' -PropertyType String -Force | Out-Null
        Set-ItemProperty -Path $key -Name 'Icon' -Value "$exe,0"
        $cmd = Join-Path $key 'command'
        New-Item -Path $cmd -Force | Out-Null
        Set-ItemProperty -Path $cmd -Name '(default)' -Value "`"$exe`" --mode $($v.Mode) `"%1`""
    }
}

Write-Host '右键菜单已安装：一键压缩（兼容 H.264）/ 一键极限压缩（体积最小）'
Write-Host 'Windows 11 中请右键后选择“显示更多选项”查看。'
