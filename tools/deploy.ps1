[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$clusterName = 'scm-4287'
$kubectlContext = "kind-$clusterName"
$namespace = 'scm-4287'
$imageTag = '1.0.0'
$orderImage = "scm-4287-order-service:$imageTag"
$inventoryImage = "scm-4287-inventory-service:$imageTag"
$timestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$temporaryLog = Join-Path ([System.IO.Path]::GetTempPath()) "scm-4287-deploy-$timestamp.log"
$evidenceDirectory = Join-Path $repositoryRoot 'evidence'
$evidenceLog = Join-Path $evidenceDirectory "deploy-$timestamp.log"
$worktreeWasClean = $false
$temporarySecretManifest = $null

$dockerDirectories = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\DockerDesktop\resources\bin'),
    (Join-Path $env:ProgramFiles 'Docker\Docker\resources\bin')
)
foreach ($directory in $dockerDirectories) {
    if (Test-Path -LiteralPath (Join-Path $directory 'docker.exe')) {
        $env:Path = "$directory;$env:Path"
        break
    }
}
$wingetPackageRoot = Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Packages'
if (Test-Path -LiteralPath $wingetPackageRoot) {
    $kindDirectory = Get-ChildItem -LiteralPath $wingetPackageRoot -Directory -Filter 'Kubernetes.kind_*' |
        ForEach-Object { Join-Path $_.FullName 'kind.exe' } |
        Where-Object { Test-Path -LiteralPath $_ } |
        Select-Object -First 1 |
        ForEach-Object { Split-Path -Parent $_ }
    if ($kindDirectory) {
        $env:Path = "$kindDirectory;$env:Path"
    }
}
$kubectlPackageRoot = Join-Path $wingetPackageRoot 'Kubernetes.kubectl_Microsoft.Winget.Source_8wekyb3d8bbwe'
if (Test-Path -LiteralPath $kubectlPackageRoot) {
    $kubectlDirectory = Get-ChildItem -LiteralPath $kubectlPackageRoot -File -Filter 'kubectl.exe' |
        Select-Object -First 1 |
        ForEach-Object { Split-Path -Parent $_.FullName }
    if ($kubectlDirectory) {
        $env:Path = "$kubectlDirectory;$env:Path"
    }
}

function Invoke-Native {
    param(
        [Parameter(Mandatory = $true)][string]$Executable,
        [Parameter(Mandatory = $true)][string[]]$Arguments
    )

    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Executable failed with exit code $LASTEXITCODE."
    }
}

function Invoke-NativeOutput {
    param(
        [Parameter(Mandatory = $true)][string]$Executable,
        [Parameter(Mandatory = $true)][string[]]$Arguments
    )

    $output = & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Executable failed with exit code $LASTEXITCODE."
    }

    return ,$output
}

function Invoke-VerifiedTestProject {
    param([Parameter(Mandatory = $true)][string]$ProjectPath)

    $output = Invoke-NativeOutput 'dotnet' @(
        'test', $ProjectPath, '--configuration', 'Release', '--verbosity', 'normal'
    )
    $testOutput = $output -join "`n"
    if ($testOutput -match 'No test is available|Skipping:.*could not load dependent assembly') {
        throw "The test runner did not load tests from '$ProjectPath'."
    }

    $summary = [regex]::Match($testOutput, '(?m)^Total tests:\s*(\d+)\s*$')
    if (-not $summary.Success -or [int]$summary.Groups[1].Value -lt 1) {
        throw "The test runner did not report any executed tests for '$ProjectPath'."
    }

    Write-Output $testOutput
}

Start-Transcript -Path $temporaryLog -Force | Out-Null
try {
    Set-Location $repositoryRoot

    $gitStatus = Invoke-NativeOutput 'git' @('status', '--porcelain', '--untracked-files=all')
    if (-not [string]::IsNullOrWhiteSpace(($gitStatus -join "`n"))) {
        throw 'Deployment requires a clean Git worktree. Commit or remove local changes first.'
    }
    $worktreeWasClean = $true

    $requiredTools = @('git', 'dotnet', 'docker', 'kind', 'kubectl')
    foreach ($tool in $requiredTools) {
        if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) {
            throw "Required command '$tool' is not available on PATH."
        }
    }
    if ([string]::IsNullOrEmpty($env:JWT_SECRET) -or
        [System.Text.Encoding]::UTF8.GetByteCount($env:JWT_SECRET) -lt 32) {
        throw 'Set JWT_SECRET to a value containing at least 32 UTF-8 bytes.'
    }

    $commit = ((Invoke-NativeOutput 'git' @('rev-parse', '--verify', 'HEAD')) -join '').Trim()
    Write-Output "Deploying clean commit $commit."

    Invoke-VerifiedTestProject 'tests\Inventory.Tests\Inventory.Tests.csproj'
    Invoke-VerifiedTestProject 'tests\Integration.Tests\Integration.Tests.csproj'
    Invoke-Native 'dotnet' @('build', 'Retail.sln', '--configuration', 'Release', '--no-restore', '--verbosity', 'minimal')

    Invoke-Native 'docker' @('info', '--format', '{{.ServerVersion}}')
    Invoke-Native 'docker' @('build', '--tag', $inventoryImage, '--file', 'Inventory\Dockerfile', '.')
    Invoke-Native 'docker' @('build', '--tag', $orderImage, '--file', 'Orders\Dockerfile', '.')

    $composeProject = 'scm-4287-smoke'
    $composeStarted = $false
    try {
        $composeStarted = $true
        Invoke-Native 'docker' @('compose', '--project-name', $composeProject, 'up', '--detach', '--no-build')

        $soapRequest = Get-Content -LiteralPath 'Orders\soap\valid-request.xml' -Raw
        $soapHeaders = @{ SOAPAction = '"urn:scm4287:inventory/GetAvailability"' }
        $soapResponse = $null
        $lastFailure = $null
        for ($attempt = 0; $attempt -lt 30; $attempt++) {
            try {
                $soapResponse = Invoke-WebRequest `
                    -UseBasicParsing `
                    -Method Post `
                    -Uri 'http://127.0.0.1:8000/soap' `
                    -ContentType 'text/xml; charset=utf-8' `
                    -Headers $soapHeaders `
                    -Body $soapRequest `
                    -TimeoutSec 5
                break
            }
            catch {
                $lastFailure = $_.Exception.Message
                if ($attempt -lt 29) {
                    Start-Sleep -Seconds 2
                }
            }
        }
        if (-not $soapResponse) {
            throw "Docker service communication smoke test failed: $lastFailure"
        }
        [xml]$soapDocument = $soapResponse.Content
        $resourceId = $soapDocument.SelectSingleNode("//*[local-name()='resourceId']").InnerText
        $remaining = [int]$soapDocument.SelectSingleNode("//*[local-name()='remaining']").InnerText
        if ($resourceId -ne '4287-R1' -or $remaining -ne 4307) {
            throw 'Docker service communication smoke test returned an unexpected inventory result.'
        }
        Write-Output "Docker SOAP-to-gRPC smoke test: resourceId=$resourceId, remaining=$remaining"
    }
    finally {
        if ($composeStarted) {
            Invoke-Native 'docker' @('compose', '--project-name', $composeProject, 'down')
        }
    }

    $clusters = Invoke-NativeOutput 'kind' @('get', 'clusters')
    if (($clusters -split "`r?`n") -notcontains $clusterName) {
        Invoke-Native 'kind' @('create', 'cluster', '--name', $clusterName)
    }
    Invoke-Native 'kind' @('load', 'docker-image', '--name', $clusterName, $inventoryImage, $orderImage)

    $existingNamespace = Invoke-NativeOutput 'kubectl' @(
        '--context', $kubectlContext, 'get', 'namespace', $namespace, '--output', 'name', '--ignore-not-found'
    )
    if (-not $existingNamespace) {
        Invoke-Native 'kubectl' @('--context', $kubectlContext, 'create', 'namespace', $namespace, '--save-config')
    }

    $encodedSecret = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($env:JWT_SECRET))
    $secretManifest = @"
apiVersion: v1
kind: Secret
metadata:
  name: scm-jwt
  namespace: $namespace
type: Opaque
data:
  JWT_SECRET: $encodedSecret
"@
    $temporarySecretManifest = Join-Path ([System.IO.Path]::GetTempPath()) "scm-4287-jwt-$([guid]::NewGuid().ToString('N')).yaml"
    [System.IO.File]::WriteAllText(
        $temporarySecretManifest,
        $secretManifest,
        [System.Text.UTF8Encoding]::new($false))
    Invoke-Native 'kubectl' @('--context', $kubectlContext, 'apply', '-f', $temporarySecretManifest)

    Invoke-Native 'kubectl' @('--context', $kubectlContext, 'apply', '-f', 'k8s\deploy.yaml')
    Invoke-Native 'kubectl' @('--context', $kubectlContext, 'rollout', 'status', 'deployment/inventory', '--namespace', $namespace, '--timeout=180s')
    Invoke-Native 'kubectl' @('--context', $kubectlContext, 'rollout', 'status', 'deployment/orders', '--namespace', $namespace, '--timeout=180s')

    foreach ($deployment in @('inventory', 'orders')) {
        $selector = "app=$deployment"
        $oldPod = ((Invoke-NativeOutput 'kubectl' @(
            '--context', $kubectlContext, 'get', 'pods', '--namespace', $namespace, '--selector', $selector,
            '--output', 'jsonpath={.items[0].metadata.name}'
        )) -join '').Trim()
        if ([string]::IsNullOrWhiteSpace($oldPod)) {
            throw "No ready pod found for deployment '$deployment'."
        }

        Invoke-Native 'kubectl' @('--context', $kubectlContext, 'rollout', 'restart', "deployment/$deployment", '--namespace', $namespace)
        Invoke-Native 'kubectl' @('--context', $kubectlContext, 'rollout', 'status', "deployment/$deployment", '--namespace', $namespace, '--timeout=180s')

        $newPod = ((Invoke-NativeOutput 'kubectl' @(
            '--context', $kubectlContext, 'get', 'pods', '--namespace', $namespace, '--selector', $selector,
            '--output', 'jsonpath={.items[0].metadata.name}'
        )) -join '').Trim()
        if ([string]::IsNullOrWhiteSpace($newPod) -or $oldPod -eq $newPod) {
            throw "Pod replacement was not observed for deployment '$deployment'."
        }
        Write-Output "$deployment pod replaced: $oldPod -> $newPod"
    }

    Invoke-Native 'kubectl' @('--context', $kubectlContext, 'get', 'pods', '--namespace', $namespace, '--output', 'wide')
}
finally {
    Stop-Transcript | Out-Null
    if ($temporarySecretManifest -and (Test-Path -LiteralPath $temporarySecretManifest)) {
        Remove-Item -LiteralPath $temporarySecretManifest -Force
    }
    if ($worktreeWasClean) {
        New-Item -ItemType Directory -Path $evidenceDirectory -Force | Out-Null
        Move-Item -LiteralPath $temporaryLog -Destination $evidenceLog -Force
        Write-Output "Deployment log saved to $evidenceLog"
    }
    else {
        Write-Output "Deployment log saved to $temporaryLog"
    }
}
