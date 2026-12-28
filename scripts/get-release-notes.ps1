#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '..'
[xml]$project = Get-Content -LiteralPath (Join-Path $root 'src\StellaTide\StellaTide.csproj') -Raw
$properties = $project.Project.PropertyGroup
$tag = "v$($properties.Version)"
$repo = $properties.RepositoryUrl
$path = Join-Path $root "docs\releases\$tag.md"
$changes = (Get-Content -LiteralPath $path -Raw -Encoding utf8) -replace "`r`n", "`n"

# Each section needs one or more single-line bullets. Reject extra sections and prose.
$bullets = '\n+(- \S[^\n]*\n)+'
if ("$changes`n" -cnotmatch "\A## 更新内容$bullets\n*## What’s new$bullets\n*\z") {
    throw "Expected Simplified Chinese and English release notes in docs/releases/$tag.md."
}

@"
## 下载 · Downloads

**[下载星汐 · Download StellaTide $tag (Windows x64 ZIP)]($repo/releases/download/$tag/StellaTide-win-x64.zip)**

$($changes.TrimEnd())

## 安装 · Installation

将压缩包解压到固定目录，运行 StellaTide.exe。已包含 .NET 运行时。首次启动可选择 Codex、Google Antigravity 或两者，也可稍后设置。只需登录所选来源的 CLI。[使用指南]($repo/blob/$tag/docs/USAGE.zh-CN.md)

Extract the ZIP to a permanent folder and run StellaTide.exe. The .NET runtime is included. On first launch, choose Codex, Google Antigravity or both, or set up later. Sign in only to the CLI for each source you use. [User guide]($repo/blob/$tag/docs/USAGE.md)

## 可选插件 · Optional plugin

在 Obsidian 中使用 Claudian 时，可单独安装或更新 [StellaTide Bridge](https://github.com/XingHaiHuShen/StellaTide-Bridge/blob/main/README.zh-CN.md#安装与更新)。

If you use Claudian in Obsidian, [install or update StellaTide Bridge separately](https://github.com/XingHaiHuShen/StellaTide-Bridge#install-and-update).
"@.Replace("`r`n", "`n")
