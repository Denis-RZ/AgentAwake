param([ValidateSet('codex', 'claude')][string]$Agent)

$ErrorActionPreference = 'Stop'
try {
    $hook = [Console]::In.ReadToEnd() | ConvertFrom-Json
    if ($hook.hook_event_name -eq 'Notification' -and $hook.notification_type -eq 'idle_prompt') {
        $hook.hook_event_name = 'Stop'
    }
    if ($hook.session_id -and $hook.hook_event_name -in @('UserPromptSubmit', 'Stop', 'StopFailure', 'Interrupt', 'SessionEnd')) {
        $signal = [ordered]@{
            Agent = $Agent
            Event = $hook.hook_event_name
            Session = $hook.session_id
            Turn = $hook.turn_id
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
            [void]$read.Wait(700)
        }
        finally {
            $pipe.Dispose()
        }
    }
}
catch [TimeoutException] {
    # The tray can be closed by the user.
}
catch {
    [Console]::Error.WriteLine('AgentAwake hook could not deliver its event.')
}
[Console]::Out.WriteLine('{}')
