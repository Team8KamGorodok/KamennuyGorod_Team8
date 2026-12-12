param(
    [Parameter(Mandatory)][string]$Python,
    [Parameter(Mandatory)][string]$Model,
    [Parameter(Mandatory)][string]$Data,
    [Parameter(Mandatory)][string]$Output
)
$script = Join-Path $PSScriptRoot 'qwen_quality.py'
$arguments = '"{0}" audit --model "{1}" --data "{2}" --output "{3}"' -f $script,(Resolve-Path $Model),(Resolve-Path $Data),[IO.Path]::GetFullPath($Output)
$action = New-ScheduledTaskAction -Execute (Resolve-Path $Python).Path -Argument $arguments
$trigger = New-ScheduledTaskTrigger -Weekly -DaysOfWeek Sunday -At 03:00
Register-ScheduledTask -TaskName 'KamGorod Qwen audit' -Action $action -Trigger $trigger -Settings (New-ScheduledTaskSettingsSet -StartWhenAvailable) -Force
