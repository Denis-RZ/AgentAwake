param([ValidateSet('codex', 'claude')][string]$Agent)

$ErrorActionPreference = 'Stop'
$deliveryError = $null
try {
    # Read stdin as UTF-8: the console code page would garble non-English prompts.
    $stdin = New-Object IO.StreamReader([Console]::OpenStandardInput(), (New-Object Text.UTF8Encoding $false))
    $hook = $stdin.ReadToEnd() | ConvertFrom-Json
    if ($hook.hook_event_name -eq 'Notification' -and $hook.notification_type -eq 'idle_prompt') {
        $hook.hook_event_name = 'Stop'
    }
    $pending = $null
    if ($Agent -eq 'claude' -and $hook.hook_event_name -in @('Stop', 'SubagentStop')) {
        $snapshot = [ordered]@{}
        if ($hook.background_tasks -is [array]) {
            $inFlight = @($hook.background_tasks | Where-Object {
                $_.id -is [string] -and $_.id.Length -in 1..64 -and
                $_.status -notin @('completed', 'failed', 'stopped', 'cancelled', 'canceled', 'succeeded')
            } | Select-Object -First 32)
            $snapshot.Monitors = @($inFlight | Where-Object type -eq 'monitor' | ForEach-Object { $_.id })
            $snapshot.Background = @($inFlight | Where-Object type -ne 'monitor' | ForEach-Object { $_.id })
        }
        if ($hook.session_crons -is [array]) {
            $snapshot.Scheduled = @($hook.session_crons | Where-Object {
                $_.id -is [string] -and $_.id.Length -in 1..64
            } | Select-Object -First 50 | ForEach-Object { $_.id })
        }
        if ($snapshot.Count) { $pending = $snapshot }
    }

    $cancelledId = $null
    if ($Agent -eq 'claude' -and $hook.hook_event_name -eq 'PostToolUse') {
        if ($hook.tool_name -eq 'CronDelete') { $cancelledId = $hook.tool_input.id }
        elseif ($hook.tool_name -eq 'TaskStop') { $cancelledId = $hook.tool_input.task_id }
        if ($cancelledId -is [string] -and $cancelledId.Length -in 1..64) {
            $hook.hook_event_name = $hook.tool_name
        }
    }
    $events = @('UserPromptSubmit', 'Stop', 'StopFailure', 'Interrupt', 'SessionEnd', 'CronDelete', 'TaskStop')
    $subagent = $Agent -eq 'claude' -and $hook.hook_event_name -in @('SubagentStart', 'SubagentStop')
    if ($hook.session_id -and ($hook.hook_event_name -in $events -or ($subagent -and $hook.agent_id))) {
        $signal = [ordered]@{
            Agent = $Agent
            Event = $hook.hook_event_name
            Session = $hook.session_id
            Turn = $hook.turn_id
            Subagent = if ($subagent) { $hook.agent_id } else { $null }
            Prompt = if ($hook.hook_event_name -eq 'UserPromptSubmit' -and $hook.prompt) {
                $text = ([string]$hook.prompt).Trim()
                if ($text.Length -gt 400) { $text.Substring(0, 400) } else { $text }
            } else { $null }
            Pending = $pending
            CancelledId = $cancelledId
            Transcript = if ($hook.transcript_path -and ([string]$hook.transcript_path).Length -le 1024) { [string]$hook.transcript_path } else { $null }
        } | ConvertTo-Json -Compress

        $sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
        $pipe = New-Object IO.Pipes.NamedPipeClientStream('.', "AgentAwake-$sessionId", [IO.Pipes.PipeDirection]::InOut)
        try {
            $pipe.Connect(700)
            $data = [Text.Encoding]::UTF8.GetBytes($signal + [char]10)
            $pipe.Write($data, 0, $data.Length)
            $pipe.Flush()
            $ack = New-Object byte[] 1
            $read = $pipe.ReadAsync($ack, 0, 1)
            if (-not $read.Wait(700)) {
                $deliveryError = 'confirmation timed out'
            }
            elseif ($read.Result -ne 1 -or $ack[0] -ne 49) {
                $deliveryError = 'event was not confirmed'
            }
        }
        finally {
            $pipe.Dispose()
        }
    }
}
catch [TimeoutException] {
    $deliveryError = 'tray connection timed out'
}
catch {
    $deliveryError = 'hook failed (' + $_.Exception.GetType().Name + ')'
}
if ($deliveryError) {
    try {
        $entry = '{0:O} {1} {2}{3}' -f [DateTimeOffset]::Now, $Agent, $deliveryError, [Environment]::NewLine
        [IO.File]::AppendAllText((Join-Path $PSScriptRoot 'hook-errors.log'), $entry)
    }
    catch {
        [Console]::Error.WriteLine("AgentAwake $Agent hook: $deliveryError")
    }
}
[Console]::Out.WriteLine('{}')
