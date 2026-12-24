param(
    [switch]$SkipTests,
    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'

$projectRoot = $PSScriptRoot
$projectPath = Join-Path $projectRoot 'TokenStatistic.csproj'
$testProjectPath = Join-Path $projectRoot 'tests\TokenStatistic.Tests\TokenStatistic.Tests.csproj'
$outputDirectory = Join-Path $projectRoot 'dist'
$intermediateDirectory = Join-Path $projectRoot 'obj'
$stagingDirectory = Join-Path $intermediateDirectory ('publish-' + [Guid]::NewGuid().ToString('N'))

$env:DOTNET_CLI_HOME = Join-Path $intermediateDirectory '.dotnet-cli'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

function Read-LogText {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return ''
    }
    $rawBytes = [System.IO.File]::ReadAllBytes($Path)
    if ($rawBytes.Length -eq 0) {
        return ''
    }
    try {
        return ([System.Text.UTF8Encoding]::new($false, $true)).GetString($rawBytes)
    }
    catch {
        return [System.Text.Encoding]::Default.GetString($rawBytes)
    }
}

$dotnet = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue |
    Select-Object -First 1 -ExpandProperty Source
if (-not $dotnet) {
    $dotnet = @(
        (Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'dotnet\dotnet.exe')
    ) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (-not $dotnet) {
    throw '未找到 .NET CLI，请先安装 .NET 8 SDK。'
}

try {
    $publishArgs = @(
        'publish', $projectPath,
        '--configuration', 'Release',
        '--runtime', 'win-x64',
        '--output', $stagingDirectory,
        '-p:PublishSingleFile=true',
        '-p:PublishTrimmed=false',
        '--nologo'
    )

    if ($SelfContained) {
        Write-Output '正在发布 TokenStatistic (win-x64 自包含单文件)...'
        $publishArgs += @(
            '--self-contained', 'true',
            '-p:EnableCompressionInSingleFile=true',
            '-p:IncludeNativeLibrariesForSelfExtract=true'
        )
    }
    else {
        Write-Output '正在发布 TokenStatistic (win-x64 框架依赖极轻单文件)...'
        $publishArgs += @('--self-contained', 'false')
    }

    & $dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "发布失败，dotnet publish 退出码：$LASTEXITCODE"
    }

    $stagedExe = Join-Path $stagingDirectory 'TokenStatistic.exe'
    if (-not (Test-Path -LiteralPath $stagedExe -PathType Leaf)) {
        throw "发布完成但缺少成品文件：$stagedExe"
    }

    if (-not $SkipTests) {
        Write-Output '正在运行单元测试...'
        & $dotnet run --project $testProjectPath --configuration Release --nologo
        if ($LASTEXITCODE -ne 0) {
            throw "单元测试失败，退出码：$LASTEXITCODE"
        }

        Write-Output '正在运行成品冒烟测试 (--smoke-test)...'
        $smokeOut = Join-Path $stagingDirectory 'smoke-stdout.log'
        $smokeErr = Join-Path $stagingDirectory 'smoke-stderr.log'
        $process = Start-Process -FilePath $stagedExe `
            -ArgumentList '--smoke-test' `
            -PassThru `
            -WindowStyle Hidden `
            -RedirectStandardOutput $smokeOut `
            -RedirectStandardError $smokeErr
        $null = $process.Handle
        if (-not $process.WaitForExit(60000)) {
            Stop-Process -InputObject $process -Force -ErrorAction SilentlyContinue
            throw '冒烟测试超过 60 秒超时。'
        }
        $process.WaitForExit()
        $exitCode = $process.ExitCode

        $stdoutText = Read-LogText -Path $smokeOut
        $stderrText = Read-LogText -Path $smokeErr
        if ($exitCode -ne 0) {
            if ($stdoutText) { Write-Output $stdoutText.TrimEnd() }
            if ($stderrText) { Write-Error $stderrText.TrimEnd() -ErrorAction Continue }
            throw "冒烟测试失败，程序退出码：$exitCode"
        }
        if ($stdoutText) {
            Write-Output $stdoutText.TrimEnd()
        }
        Write-Output '冒烟测试通过。'
    }

    New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
    $outputPath = Join-Path $outputDirectory 'TokenStatistic.exe'

    $running = Get-Process TokenStatistic -ErrorAction SilentlyContinue | Where-Object {
        try { [string]::Equals($_.Path, $outputPath, [System.StringComparison]::OrdinalIgnoreCase) } catch { $false }
    }
    if ($running) {
        $pids = ($running | Select-Object -ExpandProperty Id) -join ', '
        throw "目标成品正被运行中的 TokenStatistic 进程占用 (PID: $pids)，请先退出后再重新构建。"
    }

    if (Test-Path -LiteralPath $outputPath -PathType Leaf) {
        [System.IO.File]::Replace($stagedExe, $outputPath, [NullString]::Value)
    } else {
        [System.IO.File]::Move($stagedExe, $outputPath)
    }

    $sizeKB = [math]::Round((Get-Item -LiteralPath $outputPath).Length / 1KB, 1)
    Write-Output "构建成功：$outputPath ($sizeKB KB)"
}
finally {
    if (Test-Path -LiteralPath $stagingDirectory -PathType Container) {
        $resolvedObj = (Resolve-Path -LiteralPath $intermediateDirectory).Path.TrimEnd('\') + '\'
        $resolvedStaging = (Resolve-Path -LiteralPath $stagingDirectory).Path
        if (-not $resolvedStaging.StartsWith($resolvedObj, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "拒绝清理非预期的临时目录：$resolvedStaging"
        }
        Remove-Item -LiteralPath $resolvedStaging -Recurse -Force
    }
}
