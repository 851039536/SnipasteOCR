<#
.SYNOPSIS
    SnipasteOCR 的一键 AOT 发布脚本。

.DESCRIPTION
    把 README「从源码构建」里的手工步骤固化下来, 并自动处理几处实测踩过的坑:

      1. 残留文件导致 LNK1104 —— AOT 的最后一步 link.exe 打不开
         src/bin/Release/.../native/SnipasteOcr.exe 时, 绝大多数情况不是代码问题,
         而是上次构建残留(实测是一个 46MB 的 .pdb)或 exe 仍在运行占用文件。
         本脚本发布前自动清理并结束占用进程。
      2. 单实例互斥 —— SnipasteOcr 启动时有 Mutex, 旧实例在跑会导致产物无法覆盖,
         也让发布后的手工验收毫无意义。清理阶段一并结束。
      3. AVX2 指令集 —— IlcInstructionSet 已固定在 csproj 里, 本脚本不覆盖它。
         这是 SimdPaddleOCR 在 NativeAOT 下启用 SIMD 内核的硬性要求, 去掉会慢一个数量级。
      4. 绝不使用 -p:PublishSingleFile=true —— 单文件是 AOT 本身产出的,
         模型靠嵌入资源加载, 另加该开关会破坏模型加载。
      5. SDK 环境守门 —— 前置检查把「SDK 安装不完整导致 CLI 崩溃」翻译成人话,
         警告 global.json 缺失/漂移, 并守护 csproj 的 PublishDocumentationFile=false
         (SDK 11 RC 下没有它, AOT publish 必现 MSB3030 无法复制 SnipasteOcr.xml)。

    脚本不做任何"聪明"的隐式操作: 只发布、校验产物、按需自检与打包。

.PARAMETER Configuration
    构建配置。默认 Release。AOT 单文件只在 Release 下发布才有意义。

.PARAMETER OutputDir
    打包输出目录。默认 'dist' —— 即双击/无参数运行时也会真的打出 zip, 避免"以为没打包成功"。
    产物为该目录下的 SnipasteOCR-<日期>\ 子目录, 并生成同名 zip。
    只想要 publish 目录里的 exe、不打包时传 -OutputDir '' 显式关闭。

.PARAMETER SkipClean
    跳过清理步骤。仅在你确定没有残留与占用时使用 —— 跳过能省几十秒,
    但 LNK1104 会原样复现。

.PARAMETER SelfTest
    发布后运行离线自检 (tests/AnnotationTests, 627 项, 无需桌面会话)。
    产物能不能跑不等于逻辑没坏, 建议正式出包时开启。

.PARAMETER IncludePdb
    打包时一并带上 .pdb (46MB 调试符号)。默认不带 —— 分发不需要它,
    只有在需要收集线上崩溃栈时才用。

.PARAMETER NoZip
    打包时只复制文件到输出目录, 不生成 zip。

.PARAMETER NoModels
    不附带离线翻译模型。默认会把仓库根 models\ (或 %LOCALAPPDATA%\SnipasteOCR\models\)
    里的 OPUS-MT 中↔英 int8 包复制进发布目录并打进 zip (约 330MB) —— 收到包就能完全离线翻译。
    只做纯 exe 分发 (让用户自己下载模型) 时加这个开关, 产物体积会小 330MB。

.PARAMETER NoLaunch
    发布成功后不自动启动产物。
    默认会启动 PublishDir 里的 SnipasteOcr.exe, 便于双击 publish.cmd 后直接验收;
    只想出包、不想被弹出来的托盘程序打断时加这个开关。

.NOTES
    Windows 下 .ps1 双击默认是用记事本打开, 并不会执行。
    要"双击就发布", 请双击同目录的 publish.cmd (或在资源管理器里右键
    publish.ps1 -> 使用 PowerShell 运行)。

.EXAMPLE
    # 最常用: 双击 publish.cmd 等效于下面这条 (发布 + 打包到 dist)
    .\scripts\publish.ps1

.EXAMPLE
    # 发布 + 自检 + 打包 (正式出包)
    .\scripts\publish.ps1 -SelfTest

.EXAMPLE
    # 只要发布产物, 不打包
    .\scripts\publish.ps1 -OutputDir '' -SelfTest

.EXAMPLE
    # 只出包, 不自动启动程序
    .\scripts\publish.ps1 -NoLaunch
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    # 默认 dist: 双击运行(不带任何参数)也要真的打包出 zip。
    # 踩过的坑: 原先默认空值 -> 双击后只发布不打包, 用户以为"没打包成功"。
    # 只想要发布产物、不打包时传 -OutputDir '' 显式关闭。
    [string]$OutputDir = 'dist',
    [switch]$SkipClean,
    [switch]$SelfTest,
    [switch]$IncludePdb,
    [switch]$NoZip,
    # 默认附带离线翻译模型 (仓库根 models 或 AppData 里已下载的那份)
    [switch]$NoModels,
    # 发布成功后不自动启动产物。默认启动 —— 双击 publish.cmd 就能立刻验收效果。
    [switch]$NoLaunch
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------------------
# 路径: 以脚本自身位置推导仓库根, 不依赖调用者的当前目录
# (README 里所有命令都要求在仓库根执行, 但脚本不该有这个约束)
# ---------------------------------------------------------------------------
$RepoRoot    = Split-Path -Parent $PSScriptRoot
$ProjectPath = Join-Path $RepoRoot 'src\SnipasteOcr.csproj'
$Rid         = 'win-x64'
$PublishDir  = Join-Path $RepoRoot "src\bin\$Configuration\net10.0-windows\$Rid\publish"
$ExePath     = Join-Path $PublishDir 'SnipasteOcr.exe'
# 离线翻译模型母本: 放在仓库根而不是 bin 下, 否则每次清理都会把它一起删掉
$ModelsMaster = Join-Path $RepoRoot 'models'
$ModelsLegacy = Join-Path $env:LOCALAPPDATA 'SnipasteOCR\models'

function Write-Step([string]$Text) { Write-Host "`n=== $Text ===" -ForegroundColor Cyan }
function Write-Ok([string]$Text)   { Write-Host "  [OK] $Text"   -ForegroundColor Green }
function Write-Warn([string]$Text) { Write-Host "  [警告] $Text" -ForegroundColor Yellow }

# ---------------------------------------------------------------------------
# 0. 前置检查
# ---------------------------------------------------------------------------
Write-Step '检查前置条件'

if (-not (Test-Path $ProjectPath)) {
    throw "找不到工程文件: $ProjectPath`n(脚本应位于 <仓库根>\scripts\ 下)"
}
Write-Ok "工程: $ProjectPath"

# dotnet CLI 自身可能因 SDK 安装不完整而崩: 本机 10.0.100-rc.1 缺
# Microsoft.Extensions.Logging.*, 表现为任何 dotnet 命令抛 TypeInitializationException。
# 这里把崩溃翻译成人话, 避免误判成"没装 SDK"。
$sdkVersion = (& dotnet --version 2>&1)
$sdkVersionText = "$sdkVersion".Trim()
if ($LASTEXITCODE -ne 0 -or $sdkVersionText -match 'Exception|Error') {
    Write-Host $sdkVersionText -ForegroundColor DarkGray
    throw "dotnet CLI 无法运行 (exit $LASTEXITCODE) —— global.json 指向的 SDK 可能安装不完整。`n" +
          "  现象对照: TypeInitializationException 缺 Microsoft.Extensions.Logging.* (本机 10.0.100-rc.1 即如此)。`n" +
          "  处理: 检查 C:\Program Files\dotnet\sdk\<版本>\ 是否缺 dll; 重装该 SDK 或把 global.json 改指可用版本。"
}
Write-Ok "dotnet SDK: $sdkVersionText"

# SDK 漂移防护: 不钉版本时 dotnet 取最高已装 SDK, 机器装新 SDK 后发布行为可能静默变化
# (2026-11-27 的 MSB3030 正是 SDK 11 RC 的发布目标行为变化所致)。
$globalJson = Join-Path $RepoRoot 'global.json'
if (Test-Path $globalJson) {
    $gjText = Get-Content $globalJson -Raw
    # global.json 允许注释, PS 5.1 的 ConvertFrom-Json 不容忍, 这里用正则取 version。
    $pinned = if ($gjText -match '"version"\s*:\s*"([^"]+)"') { $Matches[1] } else { $null }
    if ($pinned -and -not $sdkVersionText.StartsWith($pinned)) {
        Write-Warn "global.json 钉的是 $pinned, 实际解析到 $sdkVersionText —— 请确认这是预期改动。"
    }
} else {
    Write-Warn "仓库根没有 global.json: dotnet 会取最高版本 SDK, 换机器/装新 SDK 后行为可能漂移。"
}

# MSB3030 守门: 开了文档生成却不关发布拷贝时, SDK 11 RC 的 AOT publish 必现
# 「无法复制 SnipasteOcr.xml」。文档 xml 只用于构建期 CS1574/CS1587 检查, 不需进发布产物。
$csprojText = Get-Content $ProjectPath -Raw
if ($csprojText -match '<GenerateDocumentationFile>\s*true\s*</GenerateDocumentationFile>' -and
    $csprojText -notmatch '<PublishDocumentationFile>\s*false\s*</PublishDocumentationFile>') {
    throw "SnipasteOcr.csproj 开了 GenerateDocumentationFile 但缺 PublishDocumentationFile=false:`n" +
          "  该组合在 SDK 11 RC 下 AOT publish 必现 MSB3030 (无法复制 SnipasteOcr.xml)。`n" +
          "  恢复或移除该配置前, 请先在 SDK 11 下真跑一次发布验证 (见 csproj / AGENTS.md 注释)。"
}

# link.exe 由 MSVC 提供; AOT 最后一步依赖它。缺失时的报错较晦涩, 这里提前提示。
$linkFound = Get-Command link.exe -ErrorAction SilentlyContinue
if (-not $linkFound) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $msvc = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
        if ($msvc) { $linkFound = "VS: $msvc" }
    }
}
if ($linkFound) {
    Write-Ok "MSVC 链接器可用"
} else {
    Write-Warn "未能确认 MSVC 链接器 (link.exe)。若 AOT 失败, 请安装 Visual Studio 的「使用 C++ 的桌面开发」工作负载。"
}

# ---------------------------------------------------------------------------
# 1. 清理: 结束占用进程 + 删除残留构建输出
#    这两步是 LNK1104 (无法打开 ...native\SnipasteOcr.exe) 的根因
# ---------------------------------------------------------------------------
if (-not $SkipClean) {
    Write-Step '清理占用与残留'

    $procs = @(Get-Process -Name 'SnipasteOcr' -ErrorAction SilentlyContinue)
    if ($procs.Count -gt 0) {
        Write-Host "  发现 $($procs.Count) 个正在运行的 SnipasteOcr, 正在结束…"
        foreach ($p in $procs) {
            try   { $p.Kill(); $p.WaitForExit(5000) | Out-Null }
            catch { Write-Warn "无法结束 PID $($p.Id): $($_.Exception.Message)" }
        }
        Start-Sleep -Milliseconds 800
        $left = @(Get-Process -Name 'SnipasteOcr' -ErrorAction SilentlyContinue).Count
        if ($left -gt 0) { throw "仍有 $left 个 SnipasteOcr 进程无法结束, 请手工处理后再试。" }
        Write-Ok '已结束旧实例'
    } else {
        Write-Ok '没有正在运行的实例'
    }

    $binDir = Join-Path $RepoRoot "src\bin\$Configuration"
    if (Test-Path $binDir) {
        Remove-Item $binDir -Recurse -Force
        Write-Ok "已清理 $binDir"
    } else {
        Write-Ok '无需清理 (bin 目录不存在)'
    }
} else {
    Write-Step '清理'
    Write-Warn '已按 -SkipClean 跳过; 若报 LNK1104 请去掉该参数重试'
}

# ---------------------------------------------------------------------------
# 2. 发布
# ---------------------------------------------------------------------------
Write-Step 'AOT 发布'
$publishArgs = @(
    'publish', $ProjectPath,
    '-c', $Configuration,
    '-r', $Rid,
    '--self-contained',
    '-p:PublishAot=true'
)
Write-Host "  dotnet $($publishArgs -join ' ')" -ForegroundColor DarkGray

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    Write-Host ''
    throw @"
发布失败 (exit $LASTEXITCODE)。
若上面出现 LNK1104「无法打开文件 …native\SnipasteOcr.exe」:
  1) 确认没有 SnipasteOcr 进程在跑;
  2) 删除 src\bin\$Configuration 后重试 (去掉 -SkipClean 即可自动完成);
  3) 不要改用 -p:PublishSingleFile=true —— 会破坏模型加载。
若上面出现 MSB3030「无法复制 …SnipasteOcr.xml」:
  文档 xml 被列进了发布清单但 AOT 不产出它 —— 已由 csproj 的
  PublishDocumentationFile=false 修复; 复发即说明该行被移除, 恢复它即可。
"@
}
Write-Ok '发布成功'

# ---------------------------------------------------------------------------
# 3. 校验产物
# ---------------------------------------------------------------------------
Write-Step '校验产物'

if (-not (Test-Path $ExePath)) { throw "发布报告成功, 但找不到产物: $ExePath" }

$exeItem = Get-Item $ExePath
$exeMB   = [math]::Round($exeItem.Length / 1MB, 1)
Write-Ok "SnipasteOcr.exe  $exeMB MB  ($($exeItem.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss')))"

# 单文件判定: 同目录若出现大量托管 dll, 说明不是 AOT 单文件产出, 应视为异常
$strayDll = @(Get-ChildItem $PublishDir -Filter '*.dll' -File -ErrorAction SilentlyContinue)
if ($strayDll.Count -gt 0) {
    Write-Warn "publish 目录下有 $($strayDll.Count) 个 .dll, 疑似不是 AOT 单文件产出:"
    $strayDll | Select-Object -First 5 | ForEach-Object { Write-Host "      $($_.Name)" -ForegroundColor DarkGray }
} else {
    Write-Ok '单文件产出 (publish 目录无附带 dll)'
}

# 两套模型程序集必须都被嵌入, 否则运行时切换档位会找不到资源
# 这里通过 exe 体积做粗判: 两套中文模型合计约 138MB, 缺失会显著变小
if ($exeItem.Length -lt 100MB) {
    Write-Warn "产物仅 $exeMB MB, 明显小于预期(约 163 MB) —— 可能缺少模型程序集或裁剪过度。"
} else {
    Write-Ok '体积符合预期 (两套中文模型已内嵌)'
}

# ---------------------------------------------------------------------------
# 3.5 离线翻译模型 (默认附带)
#    母本放仓库根 models\ 而不是 bin 下 —— 每次清理都会删 bin, 放那里必丢。
#    也认 %LOCALAPPDATA% 里用户下载过的那份, 免得为了打包再下一遍 330MB。
# ---------------------------------------------------------------------------
Write-Step '离线翻译模型'

$modelsSource = $null
foreach ($candidate in @($ModelsMaster, $ModelsLegacy)) {
    if (Test-Path (Join-Path $candidate 'translate\en-zh')) { $modelsSource = $candidate; break }
}

$withModels = $false
if ($NoModels) {
    Write-Host '  已按 -NoModels 跳过 (产物不含离线模型)' -ForegroundColor DarkGray
}
elseif (-not $modelsSource) {
    Write-Warn '未找到离线翻译模型 (仓库根 models\ 或 %LOCALAPPDATA%\SnipasteOCR\models\)'
    Write-Host '  将打包纯 exe: 翻译需联网或接本机 OpenAI 兼容服务' -ForegroundColor DarkGray
}
else {
    $dstModels = Join-Path $PublishDir 'models'
    if (Test-Path $dstModels) { Remove-Item $dstModels -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $dstModels | Out-Null
    Copy-Item (Join-Path $modelsSource 'translate') $dstModels -Recurse -Force

    $modelMB = [math]::Round(((Get-ChildItem $dstModels -Recurse -File |
            Measure-Object -Property Length -Sum).Sum) / 1MB, 0)
    Write-Ok "已复制离线翻译模型 $modelMB MB -> $dstModels"
    $withModels = $true
}

# 打包说明里的翻译段落: 带模型与不带模型说法不同, 避免收包的人以为还要再下 330MB
$offlineNote = if ($withModels) {
    '翻译: 已附带离线模型(models\ 目录)。右键托盘图标 -> 翻译设置..., 勾选「使用本机离线翻译模型(中↔英)」即可完全离线翻译, 不需要联网, 也不需要 API Key。'
}
else {
    '翻译: 可选联网功能, 默认关闭。可在翻译设置里接本机 OpenAI 兼容服务(Ollama / LM Studio), 或点「下载」获取离线模型(约 330 MB)后完全离线翻译。'
}

# ---------------------------------------------------------------------------
# 4. 自检 (可选)
# ---------------------------------------------------------------------------
if ($SelfTest) {
    Write-Step '离线自检 (625 项, 装了离线模型时 627 项)'
    & dotnet run --project (Join-Path $RepoRoot 'tests\AnnotationTests') -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw "自检未通过 (exit $LASTEXITCODE)" }
    Write-Ok '自检通过'
} else {
    Write-Step '自检'
    Write-Host '  已跳过 (加 -SelfTest 开启)' -ForegroundColor DarkGray
}

# ---------------------------------------------------------------------------
# 5. 打包 (可选)
# ---------------------------------------------------------------------------
if ($OutputDir) {
    Write-Step '打包'

    $OutputDir = if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $RepoRoot $OutputDir }
    $stamp     = Get-Date -Format 'yyyyMMdd'
    $pkgName   = "SnipasteOCR-$stamp"
    $pkgDir    = Join-Path $OutputDir $pkgName

    if (Test-Path $pkgDir) { Remove-Item $pkgDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $pkgDir | Out-Null

    Copy-Item $ExePath $pkgDir
    Write-Ok "已复制 SnipasteOcr.exe"

    if (Test-Path (Join-Path $PublishDir 'models')) {
        Copy-Item (Join-Path $PublishDir 'models') $pkgDir -Recurse
        Write-Ok '已附带离线翻译模型 (models\)'
    }

    if ($IncludePdb) {
        $pdb = Join-Path $PublishDir 'SnipasteOcr.pdb'
        if (Test-Path $pdb) { Copy-Item $pdb $pkgDir; Write-Ok '已附带 SnipasteOcr.pdb' }
    }

    # 附一份极简说明, 收包的人不必回头翻仓库
    $readme = @"
SnipasteOCR ($stamp)
====================

运行: 直接双击 SnipasteOcr.exe, 程序驻留系统托盘, 无需安装 .NET 运行时。

  F1  截图 OCR   —— 框选区域, 弹出识别结果
  F3  截图标注   —— 框选后可画矩形/椭圆/箭头/画笔/马赛克/文字, 结果复制到剪贴板

右键托盘图标可切换识别模型(高精度 / 快速)、修改热键与翻译设置。

系统要求: Windows 10 1809+ / 11 (x64), CPU 需支持 AVX2。
识别全程离线, OCR 模型已内嵌。
$offlineNote
"@
    Set-Content -Path (Join-Path $pkgDir '使用说明.txt') -Value $readme -Encoding UTF8
    Write-Ok '已生成 使用说明.txt'

    if (-not $NoZip) {
        $zipPath = Join-Path $OutputDir "$pkgName.zip"
        if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

        # 这里刻意不用 Compress-Archive: Windows PowerShell 5.1 的实现
        # 对 162MB 的单个文件会误报 "being used by another process"
        # (实测此时文件可独占打开, 且 .NET ZipFile 能正常压缩), 属于该 cmdlet 自身缺陷。
        # 改用 .NET 的 ZipFile, 行为稳定且更快。
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::CreateFromDirectory(
            $pkgDir, $zipPath,
            [System.IO.Compression.CompressionLevel]::Optimal,
            $false)   # $false = 不把 pkgDir 本身作为顶层目录打进 zip

        $zipMB = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
        Write-Ok "已生成 $zipPath  ($zipMB MB)"
    }

    Write-Host ""
    Write-Host "  输出目录: $pkgDir" -ForegroundColor White
} else {
    Write-Step '打包'
    Write-Host '  已跳过 (加 -OutputDir <目录> 开启)' -ForegroundColor DarkGray
}

# ---------------------------------------------------------------------------
Write-Step '完成'
Write-Host "  产物: $ExePath" -ForegroundColor White
Write-Host ""
Write-Host '  提醒: 发布只证明能编译并产出 exe。首次出包请手工验收一遍 ——' -ForegroundColor DarkGray
Write-Host '        托盘图标出现 -> F1 框选出文字 -> 右键托盘切换一次模型档位' -ForegroundColor DarkGray
Write-Host '        (切档位能验证 Medium/Tiny 两套模型程序集都被正确保留)' -ForegroundColor DarkGray

# ---------------------------------------------------------------------------
Write-Step '启动'
if ($NoLaunch) {
    Write-Host '  已跳过 (-NoLaunch)' -ForegroundColor DarkGray
}
elseif (-not (Test-Path $ExePath)) {
    Write-Warn "找不到产物, 未启动: $ExePath"
}
else {
    # 用 Start-Process 而不是 &: 脚本还要走完收尾, 不能被前台进程阻塞。
    # 工作目录设成产物目录, 避免相对路径落到调用者的当前目录。
    try {
        Start-Process -FilePath $ExePath -WorkingDirectory $PublishDir | Out-Null
        Write-Ok "已启动程序: $ExePath"
    }
    catch {
        Write-Warn "启动失败: $($_.Exception.Message)"
    }
}
