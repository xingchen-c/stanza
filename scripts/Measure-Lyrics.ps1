#requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'Logs')]
param(
    [Parameter(ParameterSetName = 'Logs')]
    [string]$LogDirectory,
    [Parameter(ParameterSetName = 'Logs')]
    [string]$SamplePath,
    [Parameter(ParameterSetName = 'Logs')]
    [string]$Version,
    [Parameter(Mandatory, ParameterSetName = 'Review')]
    [string]$ReviewPath
)

$ErrorActionPreference = 'Stop'
if ($PSCmdlet.ParameterSetName -eq 'Review') {
    # 每行标注该段最终结果；复核模式只读样本，不加载日志或写回文件。
    $rows = @(Import-Csv -LiteralPath $ReviewPath)
    if ($rows.Count -and 'ManualLabel' -notin $rows[0].PSObject.Properties.Name) { throw '样本 CSV 缺少 ManualLabel 列。' }
    $reviews = @(for ($i = 0; $i -lt $rows.Count; $i++) {
        $label = ([string]$rows[$i].ManualLabel).Trim()
        if ($label -notin @('', '选对', '错选', '漏选', '不确定')) { throw "样本 CSV 第 $($i + 2) 行 ManualLabel 无效：$label。允许：选对/错选/漏选/不确定。" }
        $reviewVersion = ([string]$rows[$i].Version).Trim()
        [pscustomobject]@{ Version = if ($reviewVersion) { $reviewVersion } else { 'unknown' }; Label = $label }
    })
    foreach ($group in $reviews | Group-Object Version | Sort-Object Name) {
        $correct = @($group.Group | Where-Object Label -EQ '选对').Count
        $wrong = @($group.Group | Where-Object Label -EQ '错选').Count
        $missed = @($group.Group | Where-Object Label -EQ '漏选').Count
        $uncertain = @($group.Group | Where-Object Label -EQ '不确定').Count
        $unreviewed = @($group.Group | Where-Object Label -EQ '').Count
        $denominator = $correct + $wrong + $missed
        [pscustomobject]@{
            Version = $group.Name; Total = $group.Count; Reviewed = $group.Count - $unreviewed; Unreviewed = $unreviewed
            Correct = $correct; Wrong = $wrong; Missed = $missed; Uncertain = $uncertain
            AccuracyPercent = if ($denominator) { [Math]::Round(100 * $correct / $denominator, 2) } else { $null }
        }
    }
    return
}
if (!$LogDirectory) {
    $data = if ($env:STANZA_DATA_DIR) { $env:STANZA_DATA_DIR } else { Join-Path $env:APPDATA 'Stanza' }
    $LogDirectory = Join-Path $data 'logs'
}
if ($SamplePath -and (Test-Path -LiteralPath $SamplePath)) { throw '样本文件已存在，不覆盖。' }
$files = @(Get-ChildItem -LiteralPath $LogDirectory -Filter 'stanza-*.log' -File | Sort-Object Name)
if (!$files.Count) { throw '未找到 stanza-*.log。' }
$segments = [Collections.Generic.List[object]]::new()
$adoptions = [Collections.Generic.List[object]]::new()
$fileStats = [Collections.Generic.List[object]]::new()
$versions = [Collections.Generic.HashSet[string]]::new()

# 最近秩：取排序后第 ceiling(p × n) 个值；没有样本时返回空值。
function Get-Latency($Values) {
    $sorted = @($Values | Sort-Object)
    [pscustomobject]@{
        Count = $sorted.Count
        P50Ms = if ($sorted.Count) { $sorted[[int][Math]::Ceiling(0.50 * $sorted.Count) - 1] } else { $null }
        P95Ms = if ($sorted.Count) { $sorted[[int][Math]::Ceiling(0.95 * $sorted.Count) - 1] } else { $null }
    }
}

foreach ($file in $files) {
    # 文件、启动、开始加载均截断关联；不跨滚动文件延续未完成段。
    $current = $null; $pending = $null; $lineNumber = 0; $fileVersion = 'unknown'
    $stats = [pscustomobject]@{
        File = $file.FullName; DateFrom = $null; DateTo = $null
        CurrentInfoLines = 0; OtherLines = 0; Starts = 0; CompletionLines = 0; DecisionLines = 0; AdoptionLines = 0
        WarningLines = 0; UserChoiceEvents = 0; TimeoutWarnings = 0
    }
    foreach ($line in Get-Content -LiteralPath $file.FullName -Encoding utf8) {
        $lineNumber++
        if ($line -notmatch '^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) \[(INF|WRN)\] \[Stanza\] (.*)$') {
            $stats.OtherLines++; continue
        }
        $at = [datetime]::ParseExact($Matches[1], 'yyyy-MM-dd HH:mm:ss.fff', [Globalization.CultureInfo]::InvariantCulture)
        $level = $Matches[2]; $message = $Matches[3]
        # 版本只沿用同文件内的启动记录；提交哈希不参与版本筛选。
        $startup = $level -eq 'INF' -and $message -match '^应用启动(?: |$)'
        if ($startup) {
            $current = $null; $pending = $null
            $fileVersion = if ($message -match '^应用启动 v([^\s+，,]+)(?:\+[^\s，,]+)?(?:[，, ]|$)') { $Matches[1] } else { 'unknown' }
        }
        $null = $versions.Add($fileVersion)
        if ($Version -and $Version -cne $fileVersion) { continue }
        if ($null -eq $stats.DateFrom -or $at -lt $stats.DateFrom) { $stats.DateFrom = $at }
        if ($null -eq $stats.DateTo -or $at -gt $stats.DateTo) { $stats.DateTo = $at }
        if ($level -eq 'WRN') {
            $stats.WarningLines++
            if ($message -match '^候选获取失败 .+ timed out') {
                $stats.TimeoutWarnings++
                if ($null -ne $current) { $current.HasTimeoutWarning = $true }
            }
            continue
        }
        $stats.CurrentInfoLines++
        if ($startup) { continue }
        if ($message.StartsWith('已应用用户选择的歌词:')) {
            $stats.UserChoiceEvents++
            if ($null -ne $current) { $current.UserChoiceEvents++ }
            continue
        }
        if ($null -ne $current -and $message -match '^QQ 搜索响应: .* 耗时=(\d+)ms(?: |$)') {
            $current.QQMaxSearchMs = [Math]::Max([long]$current.QQMaxSearchMs, [long]$Matches[1])
        }
        if ($message -match '^开始加载歌词: (.*)$') {
            $stats.Starts++; $pending = $null
            $current = [pscustomobject]@{
                File = $file.FullName; Version = $fileVersion; StartLine = $lineNumber; Track = $Matches[1]; Start = $at
                FirstStatus = 'NoCompletion'; FirstLine = $null; FirstAt = $null; FirstMs = $null; FirstDecisionMs = $null
                ResolvedMs = $null; SamePlatform = $null; UserChoiceEvents = 0; QQMaxSearchMs = $null; HasTimeoutWarning = $false
                RecoveryStatus = $null; Exhaustion = $null; Evidence = [Collections.Generic.List[string]]::new()
                InitialEvidence = [Collections.Generic.List[string]]::new()
                Sources = [Collections.Generic.List[string]]::new(); Ids = [Collections.Generic.List[string]]::new()
                AdoptionMs = [Collections.Generic.List[long]]::new()
            }
            $segments.Add($current); continue
        }
        if ($message -match '^歌词加载完成: (Loaded|Instrumental|Ambiguous|NotFound)$') {
            $stats.CompletionLines++
            if ($null -ne $current -and $current.FirstStatus -eq 'NoCompletion') {
                $current.FirstStatus = $Matches[1]; $current.FirstAt = $at; $current.FirstLine = $lineNumber
                $current.FirstMs = ($at - $current.Start).TotalMilliseconds
                if ($current.FirstStatus -in @('Loaded', 'Instrumental')) { $current.ResolvedMs = $current.FirstMs }
            }
            $pending = $null; continue
        }
        if ($message.StartsWith('歌词决策: ')) {
            $stats.DecisionLines++; $pending = $null
            if ($null -ne $current -and
                $message -match "^歌词决策: '(.*)' / (.*) 时长=(?:\d+|\?)ms 候选=\d+ 结果=(Loaded|Instrumental|Ambiguous|NotFound) 偏好=.+$" -and
                "$($Matches[1]) / $($Matches[2])" -ceq $current.Track) {
                if ($current.FirstStatus -eq 'NoCompletion' -and $null -eq $current.FirstDecisionMs -and $at -ge $current.Start) {
                    $current.FirstDecisionMs = ($at - $current.Start).TotalMilliseconds
                }
                if ($Matches[3] -eq 'Loaded') {
                    $pending = [pscustomobject]@{
                        Evidence = "${lineNumber}: $message"
                        AfterFirst = $current.FirstStatus -in @('Ambiguous', 'NotFound') -and $at -ge $current.FirstAt
                    }
                }
            }
            continue
        }
        if ($message.StartsWith('歌词采用: ')) {
            $stats.AdoptionLines++
            if ($message -match '^歌词采用: 来源=(\S+) ID=(\S+) 匹配=\S+ 同平台=(True|False) 结果=(Loaded|Instrumental) 行数=\d+ 耗时=(\d+)ms$') {
                $adopt = [pscustomobject]@{ Source = $Matches[1]; Id = $Matches[2]; SamePlatform = $Matches[3] -eq 'True'; Status = $Matches[4]; Ms = [long]$Matches[5] }
                $adoptions.Add($adopt)
                if ($pending) {
                    $evidence = "$($pending.Evidence) -> ${lineNumber}: $message"
                    if ($pending.AfterFirst -and $at -ge $current.FirstAt) {
                        if (!$current.RecoveryStatus) {
                            $current.RecoveryStatus = $adopt.Status; $current.ResolvedMs = ($at - $current.Start).TotalMilliseconds
                        }
                        $current.Evidence.Add($evidence)
                    } else { $current.InitialEvidence.Add($evidence) }
                    $current.Sources.Add($adopt.Source); $current.Ids.Add($adopt.Id); $current.AdoptionMs.Add($adopt.Ms)
                    # 多次采用取最后一条已关联证据，无证据不根据词源猜测。
                    $current.SamePlatform = $adopt.SamePlatform
                }
            }
            $pending = $null; continue
        }
        if ($null -ne $current -and $current.FirstStatus -in @('Ambiguous', 'NotFound')) {
            if ($message -match '^歌词补抓 \d+ 次未确定，保留结果=(Ambiguous|NotFound)$') {
                $current.Exhaustion = 'Exhausted'; $current.Evidence.Add("${lineNumber}: $message"); $pending = $null
            } elseif ($message -match '^歌词恢复等待超过 \d+ms 仍不可读，保留结果=(Ambiguous|NotFound): key=') {
                $current.Exhaustion = 'WaitExpired'; $current.Evidence.Add("${lineNumber}: $message"); $pending = $null
            }
        }
    }
    $fileStats.Add($stats)
}
$available = @($versions | Sort-Object)
if (!$Version -and $available.Count -gt 1) { throw "日志含多个版本：$($available -join ', ')。请用 -Version 选择。" }
if ($Version -and $Version -cnotin $available) { throw "未找到版本 $Version。可用版本：$($available -join ', ')。" }

# 首次、最终确定和词源链耗时分别统计；手动选择独立计数，不作为自动错误或准确率。
$samples = @(foreach ($segment in $segments) {
    $followUp = if ($segment.RecoveryStatus) { "Inferred$($segment.RecoveryStatus)" }
        elseif ($segment.Exhaustion) { $segment.Exhaustion }
        elseif ($segment.FirstStatus -in @('Ambiguous', 'NotFound')) { 'Unknown' } else { 'NotApplicable' }
    [pscustomobject]@{
        File = $segment.File; Version = $segment.Version; StartLine = $segment.StartLine; Start = $segment.Start; Track = $segment.Track
        FirstStatus = $segment.FirstStatus; FirstLine = $segment.FirstLine; FirstMs = $segment.FirstMs; FirstDecisionMs = $segment.FirstDecisionMs
        ResolvedMs = $segment.ResolvedMs; SamePlatform = $segment.SamePlatform; UserChoiceEvents = $segment.UserChoiceEvents
        QQMaxSearchMs = $segment.QQMaxSearchMs; HasTimeoutWarning = $segment.HasTimeoutWarning
        FollowUp = $followUp; Evidence = $segment.Evidence -join ' | '; InitialEvidence = $segment.InitialEvidence -join ' | '
        Source = $segment.Sources -join ' | '
        Id = $segment.Ids -join ' | '; AdoptionMs = $segment.AdoptionMs -join ' | '
        ManualLabel = ''; ManualNotes = ''
    }
})
if ($SamplePath) { $samples | Export-Csv -LiteralPath $SamplePath -Encoding utf8BOM -NoClobber }
$dates = @($fileStats | Where-Object { $_.CurrentInfoLines + $_.WarningLines -gt 0 })
[pscustomobject]@{
    Files = $fileStats.ToArray()
    Versions = @(if ($Version) { $Version } else { $available })
    DateFrom = ($dates.DateFrom | Measure-Object -Minimum).Minimum
    DateTo = ($dates.DateTo | Measure-Object -Maximum).Maximum
    Segments = $segments.Count
    FirstStates = @(foreach ($state in @('Loaded', 'Instrumental', 'Ambiguous', 'NotFound', 'NoCompletion')) {
        $items = @($segments | Where-Object FirstStatus -EQ $state)
        [pscustomobject]@{ Status = $state; Count = $items.Count; Latency = Get-Latency @($items.FirstMs | Where-Object { $null -ne $_ }) }
    })
    FirstLatency = Get-Latency @($segments.FirstMs | Where-Object { $null -ne $_ })
    ResolvedLatency = Get-Latency @($segments.ResolvedMs | Where-Object { $null -ne $_ })
    UserChoiceEvents = ($fileStats | Measure-Object UserChoiceEvents -Sum).Sum
    TimeoutWarnings = ($fileStats | Measure-Object TimeoutWarnings -Sum).Sum
    FollowUp = @(foreach ($status in @('InferredLoaded', 'InferredInstrumental', 'Exhausted', 'WaitExpired', 'Unknown')) {
        [pscustomobject]@{ Status = $status; Count = @($samples | Where-Object FollowUp -EQ $status).Count }
    })
    DecisionLines = ($fileStats | Measure-Object DecisionLines -Sum).Sum
    AdoptionLines = ($fileStats | Measure-Object AdoptionLines -Sum).Sum
    AdoptionBySource = @($adoptions | Group-Object Source | ForEach-Object {
        [pscustomobject]@{ Source = $_.Name; Count = $_.Count; Latency = Get-Latency @($_.Group.Ms) }
    })
    AdoptionByPlatform = @(foreach ($same in @($true, $false)) {
        [pscustomobject]@{ Platform = if ($same) { '同平台' } else { '非同平台' }; Count = @($adoptions | Where-Object SamePlatform -EQ $same).Count }
    })
    SamplePath = $SamplePath
}
