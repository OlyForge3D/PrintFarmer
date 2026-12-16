$AspNetTag = if ($env:ASPNET_TAG) { $env:ASPNET_TAG } else { '10.0-noble' }

function Assert-DeploymentRuntimes {
    param([string]$Image)

    $arguments = if ($Image) {
        '--image', $Image
    } else {
        '--build-missing', 'docker', 'compose', '--env-file', '.env', '-f', 'docker-compose.yml'
    }
    foreach ($candidate in 'python', 'python3', 'py') {
        $python = Get-Command $candidate -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $python) { continue }
        & $python.Source -c 'import sys; sys.exit(sys.version_info < (3, 8))' *> $null
        if ($LASTEXITCODE -ne 0) { continue }
        & $python.Source (Join-Path $PSScriptRoot 'runtime_preflight.py') @arguments
        if ($LASTEXITCODE -ne 0) { throw 'Image runtime preflight failed; deployment stopped before service changes.' }
        return
    }
    throw 'Python 3.8 or newer is required for image runtime preflight.'
}
