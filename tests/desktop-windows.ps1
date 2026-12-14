# Exercise the real Windows batch scripts without requiring a nested Linux VM.
$ErrorActionPreference = "Stop"
$root = Join-Path $env:RUNNER_TEMP ("TraceCase " + [char]0x6e2c + [char]0x8a66 + " " + [guid]::NewGuid())
New-Item -ItemType Directory -Path $root | Out-Null
Copy-Item TraceCase.cmd, Stop-TraceCase.cmd -Destination $root
$env:PATH = "$root;$env:PATH"
Push-Location -LiteralPath $root
try {
    Add-Type -OutputType ConsoleApplication -OutputAssembly "$root\docker.exe" -TypeDefinition @'
using System;
using System.IO;
public class Commands {
    public static int Main(string[] args) {
        string cmd = String.Join(" ",args);
        File.AppendAllText("commands.log",cmd + Environment.NewLine);
        if (cmd.StartsWith("context inspect")) Console.WriteLine("npipe:////./pipe/docker_engine");
        if (cmd.StartsWith("info --format")) Console.WriteLine("linux");
        if (cmd.StartsWith("volume ls") && File.Exists("existing")) Console.WriteLine("tracecase_pgdata");
        if (cmd.EndsWith("ps --status running -q worker")) {
            Console.WriteLine("first");
            if (!File.Exists("degraded")) Console.WriteLine("second");
        }
        return 0;
    }
}
'@
    Copy-Item docker.exe curl.exe
    function Invoke-LauncherCheck([string]$Action, [int]$Expected) {
        & .\TraceCase.cmd $Action
        if ($LASTEXITCODE -ne $Expected) { throw "Unexpected exit code for $Action" }
    }
    New-Item existing -ItemType File | Out-Null
    Invoke-LauncherCheck start 1
    if (Test-Path data\stack.env) { throw "Replaced credentials for existing volumes" }
    Rename-Item existing old-marker
    Invoke-LauncherCheck start 0
    $keys = @(Get-Content data\stack.env)
    if ($keys.Count -ne 4 -or ($keys -notmatch '^(PG|OBJECT|METRICS|DASHBOARD)_SECRET=[0-9a-f]{48}$')) {
        throw "Incorrect configuration format"
    }
    $before = (Get-FileHash data\stack.env).Hash
    Invoke-LauncherCheck start 0
    Invoke-LauncherCheck status 0
    Invoke-LauncherCheck login 0
    New-Item degraded -ItemType File | Out-Null
    Invoke-LauncherCheck status 1
    & .\Stop-TraceCase.cmd
    if ($LASTEXITCODE -ne 0 -or (Get-FileHash data\stack.env).Hash -ne $before) {
        throw "Stop or secret reuse failed"
    }
    $log = Get-Content commands.log -Raw
    foreach ($expected in "up --build --wait", "enterprise.desktop check", "enterprise.desktop login", "--profile monitor stop") {
        if (!$log.Contains($expected)) { throw "Missing $expected" }
    }
    if ($log.Contains("down -v")) { throw "Destructive volume removal" }
} finally {
    Pop-Location
}
