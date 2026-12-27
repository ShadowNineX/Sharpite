function Publish-SandboxWebView2([string] $RuntimeDirectory, [string] $InputDirectory) {
    $runtime = (Resolve-Path -LiteralPath $RuntimeDirectory).Path
    $executable = Join-Path $runtime 'msedgewebview2.exe'
    if (!(Test-Path -LiteralPath $executable -PathType Leaf)) {
        throw 'Supply the extracted Microsoft Fixed Version WebView2 Runtime directory.'
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $executable
    if ($signature.Status -ne 'Valid' -or
        $signature.SignerCertificate.GetNameInfo([Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false) -ne 'Microsoft Corporation') {
        throw 'The Fixed Version WebView2 Runtime executable must be signed by Microsoft Corporation.'
    }
    Copy-Item -LiteralPath $runtime -Destination (Join-Path $InputDirectory 'webview2') -Recurse
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'windows-sandbox-webview2.ps1') -Destination $InputDirectory
}

function Install-SandboxWebView2([string] $InputDirectory, [string] $LocalDirectory) {
    if ($env:USERNAME -ne 'WDAGUtilityAccount') { throw 'WebView2 provisioning requires Windows Sandbox.' }
    $runtime = Join-Path $LocalDirectory 'webview2'
    Copy-Item -LiteralPath (Join-Path $InputDirectory 'webview2') -Destination $runtime -Recurse
    $env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = $runtime
}
