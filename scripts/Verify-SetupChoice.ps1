param([string]$File)
$ErrorActionPreference='Stop'
if($env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Disposable Windows VM only'}
$dest="$env:RUNNER_TEMP/DropSpace-Setup-$([guid]::NewGuid().ToString('N'))"
$root=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'DropSpace'
if(Test-Path $root){throw 'Unexpected profile'}
$null=New-Item -ItemType Directory "$root/data"
[IO.File]::WriteAllText("$root/data/marker.txt","keep")
function Install-Silent([string[]]$Params){
 $job=Start-Process -FilePath $File -PassThru -ArgumentList (@('/LANG=english','/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/DIR="{0}"' -f $dest))+$Params)
 if(!$job.WaitForExit(70000)-or $job.ExitCode){throw "Install failed $($job.ExitCode)"}
 if(!(Test-Path "$dest/DropSpace.exe") -or !(Test-Path "$root/data/marker.txt")){throw 'Missing payload or user data'}
}
Install-Silent @('/TASKS=cleaninstall')
Install-Silent @('/TASKS=cleaninstall','/UPDATE')
@{safe=$true}|ConvertTo-Json|Set-Content receipts/silent.json
