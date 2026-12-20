<#
 One command that builds, runs all tests and saves the evidence logs.
 Run from the repository root, with Docker Desktop running:
     .\scripts\Run-Evidence.ps1
 Output: logs\build.log, unit-tests.log, docker-ps.log, docker-images.log, api-tests.log, grpc-down.log
#>
param([string]$Base = "http://localhost:8081")
$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path .\logs | Out-Null

if (-not $env:JWT_SECRET -and (Test-Path .\.env)) {
    $line = Get-Content .\.env | Where-Object { $_ -like "JWT_SECRET=*" } | Select-Object -First 1
    if ($line) { $env:JWT_SECRET = $line.Substring(11).Trim() }
}
if (-not $env:JWT_SECRET -or $env:JWT_SECRET.Length -lt 32) { throw "Put JWT_SECRET (32+ chars) in .env first." }

function Step([string]$Name, [scriptblock]$Cmd) {
    Write-Host "`n========== $Name ==========" -ForegroundColor Cyan
    $global:LASTEXITCODE = 0
    & $Cmd
    if ($LASTEXITCODE -ne 0) { throw "$Name FAILED (exit $LASTEXITCODE)" }
    Write-Host "$Name : OK" -ForegroundColor Green
}

Step "BUILD"       { dotnet build .\SCM-2235.slnx -c Release 2>&1 | Tee-Object .\logs\build.log }
Step "UNIT TESTS"  { dotnet test .\ServiceB.Tests -c Release --no-build 2>&1 | Tee-Object .\logs\unit-tests.log }
Step "PUBLISH"     { if (Test-Path .\publish) { Remove-Item .\publish -Recurse -Force }; dotnet publish .\ServiceB\ServiceB.csproj -c Release --no-build -o .\publish\ServiceB /p:UseAppHost=false; dotnet publish .\ServiceA\ServiceA.csproj -c Release --no-build -o .\publish\ServiceA /p:UseAppHost=false }
Step "DOCKER UP"   { docker compose up --build -d }
Start-Sleep -Seconds 10
Step "DOCKER PS"     { docker ps 2>&1 | Tee-Object .\logs\docker-ps.log }
Step "DOCKER IMAGES" { docker images 2>&1 | Select-String "scm-2235|REPOSITORY" | Tee-Object .\logs\docker-images.log }
Step "API TESTS"   { python .\tests\api_tests.py --base $Base 2>&1 | Tee-Object .\logs\api-tests.log }

Write-Host "`n========== gRPC FAILURE TEST (stopping Service B) ==========" -ForegroundColor Cyan
docker stop scm-serviceb | Out-Null
try {
    $global:LASTEXITCODE = 0
    python .\tests\api_tests.py --base $Base --phase grpc-down 2>&1 | Tee-Object .\logs\grpc-down.log
    $grpcExit = $LASTEXITCODE
}
finally {
    docker start scm-serviceb | Out-Null
}
if ($grpcExit -ne 0) { throw "gRPC failure test FAILED" }

Write-Host "`nALL EVIDENCE SAVED IN .\logs  -> now run .\scripts\Demo.ps1 and take screenshots" -ForegroundColor Green
