
<#
 SCM-2235 Local CI/CD Pipeline
 Docker Desktop Kubernetes
#>

param(
    [string]$Version = "1.0.1",
    [string]$Namespace = "scm-2235"
)

$ErrorActionPreference = "Stop"

# Repository root
$RepoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $RepoRoot

# Logging
New-Item -ItemType Directory -Force -Path ".\logs" | Out-Null
$LogFile = ".\logs\CI-CD-$(Get-Date -Format 'yyyyMMdd-HHmmss').log"
$TranscriptStarted = $false

$ServiceAImage = "scm-2235-servicea:$Version"
$ServiceBImage = "scm-2235-serviceb:$Version"

function Run-Step {
    param(
        [string]$Name,
        [scriptblock]$Command
    )

    Write-Host "`n========== $Name ==========" -ForegroundColor Cyan

    $global:LASTEXITCODE = 0
    & $Command | Out-Host

    if ($LASTEXITCODE -ne 0) {
        throw "$Name failed. Exit code: $LASTEXITCODE"
    }

    Write-Host "$Name : SUCCESS" -ForegroundColor Green
}

try {
    Start-Transcript -Path $LogFile | Out-Null
    $TranscriptStarted = $true

    Write-Host "SCM-2235 CI/CD PIPELINE" -ForegroundColor Green
    Write-Host "Version: $Version"
    Write-Host "Namespace: $Namespace"
    Write-Host "Project: $RepoRoot"

    # 1. Validate version
    if ($Version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+$') {
        throw "Invalid version format. Use x.y.z"
    }

    # 2. JWT secret
    if (-not $env:JWT_SECRET -and $env:Jwt__Secret) {
        $env:JWT_SECRET = $env:Jwt__Secret
    }

    if (-not $env:JWT_SECRET -and (Test-Path ".\.env")) {
        $secretLine = Get-Content ".\.env" |
            Where-Object { $_ -match '^(JWT_SECRET|Jwt__Secret)=' } |
            Select-Object -First 1

        if ($secretLine) {
            $env:JWT_SECRET = ($secretLine -split '=', 2)[1].Trim()
        }
    }

    if (-not $env:JWT_SECRET -or $env:JWT_SECRET.Length -lt 32) {
        throw "JWT secret is missing or shorter than 32 characters."
    }

    Write-Host "JWT secret validated." -ForegroundColor Green

    # 3. Verify required files
    $RequiredFiles = @(
        ".\SCM-2235.slnx",
        ".\ServiceA\Dockerfile",
        ".\ServiceB\Dockerfile",
        ".\ServiceB.Tests\ServiceB.Tests.csproj",
        ".\k8s\namespace.yaml",
        ".\k8s\servicea.yaml",
        ".\k8s\serviceb.yaml",
        ".\tests\api_tests.py"
    )

    foreach ($file in $RequiredFiles) {
        if (-not (Test-Path $file)) {
            throw "Required file not found: $file"
        }
    }

    Write-Host "Required files verified." -ForegroundColor Green

    # 4. Git information is optional.
    # Do not execute Git if this is a downloaded source folder.
    Write-Host "`n========== GIT COMMIT (OPTIONAL) ==========" -ForegroundColor Cyan

    $gitFolder = Join-Path $RepoRoot ".git"

    if (Test-Path $gitFolder) {
        git -C $RepoRoot log -1 --format="commit %h %s"

        if ($LASTEXITCODE -ne 0) {
            throw "Git commit information could not be read."
        }
    }
    else {
        Write-Host "No Git repository found. Skipping Git information." -ForegroundColor Yellow
    }

    # 5. Build solution
    Run-Step "BUILD SOLUTION" {
        dotnet build .\SCM-2235.slnx --configuration Release
    }

    # 6. Unit tests
    Run-Step "UNIT TESTS" {
        dotnet test .\ServiceB.Tests\ServiceB.Tests.csproj `
            --configuration Release `
            --no-build `
            --logger "console;verbosity=normal"
    }

    # 7. Docker must be running; pull the runtime base image once (with retry)
    Run-Step "CHECK DOCKER" {
        docker info --format "Docker server {{.ServerVersion}}"
        if ($LASTEXITCODE -ne 0) { throw "Docker Desktop is not running." }
    }

    Run-Step "PULL BASE IMAGE aspnet:10.0" {
        $ok = $false
        for ($i = 1; $i -le 3 -and -not $ok; $i++) {
            Write-Host "Attempt $i of 3..."
            docker pull mcr.microsoft.com/dotnet/aspnet:10.0
            if ($LASTEXITCODE -eq 0) { $ok = $true } else { Start-Sleep -Seconds 5 }
        }
        if (-not $ok) { throw "Could not pull mcr.microsoft.com/dotnet/aspnet:10.0 (check internet/DNS/VPN)." }
        $global:LASTEXITCODE = 0
    }

    # 8. Publish locally (no NuGet restore inside Docker -> fast, no network hang)
    Run-Step "PUBLISH SERVICES" {
        if (Test-Path .\publish) { Remove-Item .\publish -Recurse -Force }
        dotnet publish .\ServiceB\ServiceB.csproj -c Release --no-build -o .\publish\ServiceB /p:UseAppHost=false
        if ($LASTEXITCODE -ne 0) { throw "Publish ServiceB failed." }
        dotnet publish .\ServiceA\ServiceA.csproj -c Release --no-build -o .\publish\ServiceA /p:UseAppHost=false
        if ($LASTEXITCODE -ne 0) { throw "Publish ServiceA failed." }
    }

    # 9. Build Docker images (version-tagged)
    Run-Step "BUILD SERVICEB IMAGE $ServiceBImage" {
        docker build -t $ServiceBImage -f .\ServiceB\Dockerfile .
    }

    Run-Step "BUILD SERVICEA IMAGE $ServiceAImage" {
        docker build -t $ServiceAImage -f .\ServiceA\Dockerfile .
    }

    # 10. Verify Docker images
    Run-Step "VERIFY DOCKER IMAGES" {
        docker image inspect $ServiceBImage | Out-Null

        if ($LASTEXITCODE -ne 0) {
            throw "ServiceB image was not created."
        }

        docker image inspect $ServiceAImage | Out-Null

        if ($LASTEXITCODE -ne 0) {
            throw "ServiceA image was not created."
        }

        Write-Host "Both Docker images exist."
    }

    # 10. Verify Kubernetes context
    Run-Step "VERIFY KUBERNETES CONTEXT" {
        $context = kubectl config current-context

        if ($LASTEXITCODE -ne 0) {
            throw "Cannot read Kubernetes context."
        }

        Write-Host "Current context: $context"

        $script:UseKind = $context.Trim() -like "kind-*"
        if ($context.Trim() -ne "docker-desktop" -and -not $script:UseKind) {
            throw "Expected docker-desktop or kind-* context. Current context: $context"
        }

        kubectl get nodes

        if ($LASTEXITCODE -ne 0) {
            throw "Kubernetes cluster is unavailable."
        }
    }

    # 10b. kind clusters cannot see local images: load them
    if ($script:UseKind) {
        Run-Step "LOAD IMAGES INTO KIND" {
            $cluster = ((kubectl config current-context).Trim() -replace '^kind-','')
            kind load docker-image $ServiceBImage $ServiceAImage --name $cluster
        }
    }

    # 11. Apply namespace
    Run-Step "APPLY NAMESPACE" {
        kubectl apply -f .\k8s\namespace.yaml
    }

    # 12. Create/update JWT Kubernetes Secret
    Run-Step "CREATE JWT SECRET" {
        $SecretFile = Join-Path $env:TEMP "scm-2235-secret.yaml"

        try {
            $secretYaml = kubectl create secret generic scm-secrets `
                -n $Namespace `
                "--from-literal=JWT_SECRET=$env:JWT_SECRET" `
                --dry-run=client `
                -o yaml

            if ($LASTEXITCODE -ne 0) {
                throw "Failed to generate Kubernetes Secret."
            }

            [System.IO.File]::WriteAllText(
                $SecretFile,
                ($secretYaml | Out-String),
                (New-Object System.Text.UTF8Encoding($false))
            )

            kubectl apply -f $SecretFile

            if ($LASTEXITCODE -ne 0) {
                throw "Failed to apply Kubernetes Secret."
            }
        }
        finally {
            if (Test-Path $SecretFile) {
                Remove-Item $SecretFile -Force
            }
        }
    }

    # 13. Deploy ServiceB
    Run-Step "DEPLOY SERVICEB" {
        kubectl apply -f .\k8s\serviceb.yaml
    }

    # 14. Deploy ServiceA
    Run-Step "DEPLOY SERVICEA" {
        kubectl apply -f .\k8s\servicea.yaml
    }

    # 15. Update deployment images
    Run-Step "UPDATE DEPLOYMENT IMAGES" {
        kubectl set image deployment/serviceb `
            "serviceb=$ServiceBImage" `
            -n $Namespace

        if ($LASTEXITCODE -ne 0) {
            throw "Failed to update ServiceB image."
        }

        kubectl set image deployment/servicea `
            "servicea=$ServiceAImage" `
            -n $Namespace

        if ($LASTEXITCODE -ne 0) {
            throw "Failed to update ServiceA image."
        }
    }

    # 16. Wait for ServiceB rollout
    Run-Step "SERVICEB ROLLOUT" {
        kubectl rollout status deployment/serviceb `
            -n $Namespace `
            --timeout=180s
    }

    # 17. Wait for ServiceA rollout
    Run-Step "SERVICEA ROLLOUT" {
        kubectl rollout status deployment/servicea `
            -n $Namespace `
            --timeout=180s
    }

    # 18. Verify pods and services
    Run-Step "VERIFY PODS AND SERVICES" {
        kubectl get pods,svc,deploy -n $Namespace -o wide
    }

    # 19. Start temporary REST port-forward
    $pf = $null
    $pfOut = Join-Path $env:TEMP "scm-2235-portforward-out.log"
    $pfErr = Join-Path $env:TEMP "scm-2235-portforward-error.log"

    try {
        Write-Host "`nStarting temporary port-forward..." -ForegroundColor Cyan

        $pf = Start-Process kubectl `
            -ArgumentList @(
                "port-forward",
                "-n", $Namespace,
                "svc/servicea",
                "18080:8080"
            ) `
            -PassThru `
            -WindowStyle Hidden `
            -RedirectStandardOutput $pfOut `
            -RedirectStandardError $pfErr

        $PortReady = $false

        for ($i = 0; $i -lt 30; $i++) {
            if ($pf.HasExited) {
                throw "Port-forward stopped unexpectedly. Check: $pfErr"
            }

            $client = New-Object System.Net.Sockets.TcpClient

            try {
                $client.Connect("127.0.0.1", 18080)
                $PortReady = $true
                break
            }
            catch {
                Start-Sleep -Seconds 1
            }
            finally {
                $client.Close()
            }
        }

        if (-not $PortReady) {
            throw "Port-forward did not become ready."
        }

        # 20. API end-to-end tests
        Run-Step "E2E API TESTS" {
            python .\tests\api_tests.py `
                --base http://localhost:18080 `
                --secret $env:JWT_SECRET
        }
    }
    finally {
        if ($pf -and -not $pf.HasExited) {
            Stop-Process -Id $pf.Id -Force
        }
    }

    Write-Host "`n========================================" -ForegroundColor Green
    Write-Host "CI/CD COMPLETED SUCCESSFULLY" -ForegroundColor Green
    Write-Host "Version: $Version"
    Write-Host "========================================" -ForegroundColor Green
}
catch {
    Write-Host "`nCI/CD FAILED: $_" -ForegroundColor Red
    Write-Host "Check log: $LogFile" -ForegroundColor Yellow
    exit 1
}
finally {
    if ($TranscriptStarted) {
        Stop-Transcript | Out-Null
    }
}
