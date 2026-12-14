#Requires -Version 5.1
<#
.SYNOPSIS
自动创建数据库和表，并交互式创建管理员账号。
.DESCRIPTION
复用后端的数据库初始化逻辑；已有数据库、表和账号不会删除或覆盖。
按提示填写邮箱、用户名、显示昵称、密码和确认密码。密码输入不回显。
执行前应准备好数据库连接配置并启动 PostgreSQL；本脚本不启动基础设施或 API。
本地开发默认使用 API 启动配置，读取仓库根目录现有 .env。
.EXAMPLE
powershell.exe -NoExit -ExecutionPolicy Bypass -File ./scripts/Initialize-Database.ps1
#>
[CmdletBinding()]
param(
    [switch]$NoPause
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$commandExitCode = 1
try {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw '未找到 dotnet，请先安装项目需要的 .NET SDK。'
    }

    $repositoryRoot = Split-Path -Parent $PSScriptRoot
    $projectPath = Join-Path $repositoryRoot 'ShineMusicApi/ShineMusic.Api/ShineMusic.Api.csproj'
    if (-not (Test-Path -LiteralPath $projectPath -PathType Leaf)) {
        throw "未找到后端项目：$projectPath"
    }

    Write-Host '即将创建数据库、初始化表和角色，然后创建管理员账号。'
    Write-Host '已有数据会保留；请确保 PostgreSQL 已运行且连接账号具备建库权限。'

    Push-Location -LiteralPath $repositoryRoot
    try {
        & dotnet run --project $projectPath -- --create-database --create-admin
        $commandExitCode = $LASTEXITCODE
    }
    finally {
        Pop-Location
    }
}
catch {
    Write-Host ('初始化执行出错：' + $_.Exception.Message) -ForegroundColor Red
}

if ($commandExitCode -eq 0) {
    Write-Host '数据库、表和管理员初始化完成。'
}
else {
    Write-Warning '初始化未完成，请根据上方错误检查数据库配置或管理员输入。'
    if (-not $NoPause -and -not [Console]::IsInputRedirected) {
        [void](Read-Host '按回车键结束（上方为错误详情）')
    }
}
exit $commandExitCode
