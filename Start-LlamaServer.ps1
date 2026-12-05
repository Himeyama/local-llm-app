<#
.SYNOPSIS
Starts the local Rust/ROCm API, or an explicitly selected llama.cpp server.

The llama.cpp Web UI is disabled; the GUI and OpenAI-compatible CLI clients
connect to the API directly.

.EXAMPLE
.\Start-LlamaServer.ps1

.EXAMPLE
.\Start-LlamaServer.ps1 -ContextSize 262144

.EXAMPLE
.\Start-LlamaServer.ps1 -MtpDraftTokens 0

.EXAMPLE
.\Start-LlamaServer.ps1 -LanAccess

.EXAMPLE
.\Start-LlamaServer.ps1 -ModelPath 'models\Qwen3.8-27B-Uncensored\Qwen3.8-27B-Uncensored-Q4_K_M.gguf'

.EXAMPLE
.\Start-LlamaServer.ps1 -ContextSize 262144 -MtpDraftTokens 0 -ModelPath 'models\Gemma4-12B-QAT-Uncensored-HauhauCS-Balanced-Q4_K_M.gguf' -MmprojPath 'models\mmproj-Gemma4-12B-QAT-Uncensored-HauhauCS-Balanced-BF16.gguf'

.EXAMPLE
.\Start-LlamaServer.ps1 -Help
#>

[CmdletBinding(PositionalBinding = $false)]
param(
    [ValidateRange(65536, 1000000)]
    [int]$ContextSize = 131072,

    [ValidateRange(1, 512)]
    [int]$Threads = 12,

    # 0 disables MTP for models without an embedded draft head.
    [ValidateRange(0, 16)]
    [int]$MtpDraftTokens = 2,

    [ValidateRange(1, 512)]
    [int]$ParallelSlots = 1,

    [ValidateRange(1, 1000000)]
    [int]$BatchSize = 2048,

    [ValidateRange(1, 1000000)]
    [int]$MicroBatchSize = 2048,

    [ValidateSet('on', 'off', 'auto')]
    [string]$FlashAttention = 'on',

    [ValidateSet('f16', 'q8_0')]
    [string]$KeyCacheType = 'f16',

    [ValidateSet('f16', 'q8_0')]
    [string]$ValueCacheType = 'f16',

    [ValidateSet('on', 'off')]
    [string]$CachePrompt = 'on',

    [ValidateSet('on', 'off')]
    [string]$UseJinja = 'on',

    [ValidateSet('low', 'medium', 'high', 'xhigh')]
    [string]$ReasoningEffort = 'high',

    [ValidateSet('auto', 'deepseek', 'none')]
    [string]$ReasoningFormat = 'deepseek',

    [ValidateNotNullOrEmpty()]
    [string]$ModelPath = 'models\Qwen3.8-27B-Uncensored\Qwen3.8-27B-Uncensored-Q4_K_M.gguf',

    [string]$MmprojPath = '',

    [string]$ServerExe,

    # Used only when ServerExe points to the independent Rust backend.
    [string]$RocmBin = $env:LOCAL_ROCM_BIN,

    [switch]$LanAccess,

    [switch]$Help,

    # Claude Code uses --effort max. Accept that redundant spelling here so
    # copied launcher commands do not get mis-bound to -Threads.
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$RemainingArguments
)

if ($RemainingArguments.Count -gt 0) {
    $remainingArgumentText = $RemainingArguments -join ' '
    if ($remainingArgumentText -notmatch '^(?:(?:--effort|-effort)\s+max\s*)+$') {
        Write-Error "未対応の追加引数です: $remainingArgumentText"
        exit 1
    }
    Write-Verbose '推論強度は -ReasoningEffort で指定します。 --effort max は無視します。'
}

if ($Help) {
    Get-Help -Name $PSCommandPath -Detailed
    exit 0
}

if ([string]::IsNullOrWhiteSpace($ServerExe)) {
    $ServerExe = 'runtime\native\local-rocm.exe'
}
if (-not [System.IO.Path]::IsPathRooted($ServerExe)) {
    $ServerExe = Join-Path $PSScriptRoot $ServerExe
}

# Defaults remain relative to this launcher; explicit absolute paths are accepted.
if ([System.IO.Path]::IsPathRooted($ModelPath)) { $modelPath = [System.IO.Path]::GetFullPath($ModelPath) }
else { $modelPath = Join-Path $PSScriptRoot $ModelPath }
if ([string]::IsNullOrWhiteSpace($MmprojPath)) { $mmprojPath = '' }
elseif ([System.IO.Path]::IsPathRooted($MmprojPath)) { $mmprojPath = [System.IO.Path]::GetFullPath($MmprojPath) }
else { $mmprojPath = Join-Path $PSScriptRoot $MmprojPath }
$modelAlias = [System.IO.Path]::GetFileNameWithoutExtension($modelPath)

if (-not (Test-Path -LiteralPath $ServerExe -PathType Leaf)) {
    Write-Error "llama-server.exe が見つかりません: $ServerExe（runtime\llama.cpp に実行環境を配置してください）"
    exit 1
}
if (-not (Test-Path -LiteralPath $modelPath -PathType Leaf)) {
    Write-Error "GGUF モデルが見つかりません: $modelPath"
    exit 1
}
if ([IO.Path]::GetFileName($ServerExe) -ieq 'local-rocm.exe') {
    if ([string]::IsNullOrWhiteSpace($RocmBin)) { $RocmBin = Join-Path $PSScriptRoot 'runtime\rocm\bin' }
    if (-not [IO.Path]::IsPathRooted($RocmBin)) { $RocmBin = Join-Path $PSScriptRoot $RocmBin }
    if (-not (Test-Path -LiteralPath (Join-Path $RocmBin 'amdhip64_7.dll') -PathType Leaf)) {
        Write-Error "ROCm 7 SDK not found: $RocmBin. Set -RocmBin or LOCAL_ROCM_BIN."
        exit 1
    }
    $nativeHost = if ($LanAccess) { '0.0.0.0' } else { '127.0.0.1' }
    Write-Host "Native ROCm server: text only / context $ContextSize / host $nativeHost / MTP disabled"
    & $ServerExe serve $modelPath $RocmBin ([string]$ContextSize) $nativeHost '9931'
    exit $LASTEXITCODE
}
if (-not $PSBoundParameters.ContainsKey('ContextSize')) { $ContextSize = 65536 }
if ($MicroBatchSize -gt $BatchSize) {
    Write-Error 'マイクロバッチサイズはバッチサイズ以下にしてください。'
    exit 1
}
if ($ValueCacheType -eq 'q8_0' -and $FlashAttention -eq 'off') {
    Write-Error 'V キャッシュを Q8 にするには Flash Attention を有効または自動にしてください。'
    exit 1
}
if ($mmprojPath -and -not (Test-Path -LiteralPath $mmprojPath -PathType Leaf)) {
    Write-Error "画像入力用 mmproj が見つかりません: $mmprojPath"
    exit 1
}
if (Get-NetTCPConnection -LocalPort 9931 -State Listen -ErrorAction SilentlyContinue) {
    Write-Error 'ポート 9931 は既に使用中です。既存の llama-server を停止してから実行してください。'
    exit 1
}

$listenAddress = if ($LanAccess) { '0.0.0.0' } else { '127.0.0.1' }
$promptCacheFlag = if ($CachePrompt -eq 'on') { '--cache-prompt' } else { '--no-cache-prompt' }
$jinjaFlag = if ($UseJinja -eq 'on') { '--jinja' } else { '--no-jinja' }
$serverArgs = @(
    '-m', $modelPath,
    '--alias', $modelAlias,
    '-c', [string]$ContextSize,
    '-np', [string]$ParallelSlots,
    '-b', [string]$BatchSize,
    '-ub', [string]$MicroBatchSize,
    '-fa', $FlashAttention,
    '-ctk', $KeyCacheType,
    '-ctv', $ValueCacheType,
    $promptCacheFlag,
    $jinjaFlag,
    '--reasoning', 'on',
    '--reasoning-effort', $ReasoningEffort,
    '--reasoning-format', $ReasoningFormat,
    '-t', [string]$Threads,
    '-tb', [string]$Threads,
    '--host', $listenAddress,
    '--port', '9931',
    '--cors-origins', 'localhost',
    # The GUI and CLI clients use the OpenAI-compatible API directly.
    '--no-webui'
)

if ($mmprojPath) { $serverArgs += @('--mmproj', $mmprojPath) }

if ($mmprojPath -and $modelAlias -eq 'Qwen3.8-27B-Uncensored-Q4_K_M') {
    $serverArgs += @('--image-min-tokens', '1024')
}

if ($MtpDraftTokens -gt 0) {
    $serverArgs += @(
        '--spec-type', 'draft-mtp',
        '--spec-draft-n-max', [string]$MtpDraftTokens
    )
}

Write-Host "ROCm llama-server を起動します（コンテキスト: $ContextSize / バッチ: $BatchSize / マイクロバッチ: $MicroBatchSize / MTP draft: $MtpDraftTokens / host: $listenAddress / reasoning: $ReasoningEffort）..." -ForegroundColor Cyan
& $ServerExe @serverArgs
exit $LASTEXITCODE
