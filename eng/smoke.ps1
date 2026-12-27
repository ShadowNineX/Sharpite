# A blocked native loop cannot process the demo's own Quit request.
# Allow time for the dev launcher, startup, interactions and browser teardown.
function Invoke-SharpiteSmoke([string] $File, [string[]] $Options, [switch] $TraceChromium, [int] $TimeoutSeconds = 90,
    [hashtable] $Environment = @{}) {
    $start = [Diagnostics.ProcessStartInfo]::new($File)
    $start.WorkingDirectory = $PWD.Path
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    foreach ($entry in $Environment.GetEnumerator()) { $start.Environment[$entry.Key] = $entry.Value }
    if ($TraceChromium) { $start.Environment['SHARPITE_TRACE'] = '1' }
    foreach ($arg in $Options) { $start.ArgumentList.Add($arg) }
    $label = "$File $($Options -join ' ')"
    $app = [Diagnostics.Process]::Start($start)
    try {
        $output = $app.StandardOutput.ReadToEndAsync()
        $timeout = !$app.WaitForExit($TimeoutSeconds * 1000)
        if ($timeout) {
            $app.Kill($true)
            if (!$app.WaitForExit(5000)) { throw "$label did not stop after the timeout." }
        }
        $lines = $output.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() -split '\r?\n'
        if ($timeout -or $app.ExitCode -or !($lines -match '^PASS: ')) {
            $lines | Select-Object -Last 30 | Write-Host
            if ($timeout) { throw "$label timed out after $TimeoutSeconds seconds." }
            if ($app.ExitCode) { throw "$label exited with code $($app.ExitCode)." }
            throw "$label exited without a completed smoke test."
        }
        if ($TraceChromium) { return $lines }
        $lines | Write-Host
    } finally { $app.Dispose() }
}
