param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$CliArgs
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$cliProj = Join-Path $repoRoot "src\ReplayGifCli\ReplayGifCli.csproj"
$cliExe = Join-Path $repoRoot "src\ReplayGifCli\bin\Release\net9.0\ReplayGifCli.exe"

$needsBuild = !(Test-Path $cliExe)
if (!$needsBuild) {
    $exeTime = (Get-Item $cliExe).LastWriteTimeUtc
    $srcFiles = Get-ChildItem -Path (Join-Path $repoRoot "src\ReplayGifCli") -Filter "*.cs"
    foreach ($f in $srcFiles) {
        if ($f.LastWriteTimeUtc -gt $exeTime) {
            $needsBuild = $true
            break
        }
    }
}

if ($needsBuild) {
    dotnet build $cliProj -c Release --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

& $cliExe @CliArgs
exit $LASTEXITCODE
