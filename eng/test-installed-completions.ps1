#Requires -Version 7.3
param([Parameter(Mandatory)] [string] $Cli)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$cliPath = (Resolve-Path -LiteralPath $Cli).Path
$root = (Resolve-Path "$PSScriptRoot/..").Path
$work = "$root/artifacts/installed-completions-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $work | Out-Null
$env:PATH = "$(Split-Path $cliPath -Parent)$([IO.Path]::PathSeparator)$env:PATH"
$env:SHARPITE_COMPLETION_TEST_DIR = $work
foreach ($shell in 'powershell', 'bash', 'zsh', 'fish', 'elvish') {
    $script = (& $cliPath completions $shell) -join "`n"
    [IO.File]::WriteAllText("$work/$shell.completion", "$script`n")
}
Invoke-Expression (Get-Content -LiteralPath "$work/powershell.completion" -Raw)
function Candidates([string] $line) {
    @([System.Management.Automation.CommandCompletion]::CompleteInput($line, $line.Length, $null).CompletionMatches.CompletionText)
}
if ('--runtime' -cnotin (Candidates 'sharpite bundle appimage --r') -or
    '-d' -cnotin (Candidates 'sharpite bindings -d') -or
    '--output' -cnotin (Candidates 'sharpite icons "source image.png" --o') -or
    '--shell=powershell' -cnotin (Candidates 'sharpite completions --shell=po') -or
    '--runtime' -cin (Candidates 'sharpite bundle appimage -- --r')) {
    throw 'PowerShell native completion returned unexpected candidates.'
}
Write-Host 'PASS: installed PowerShell native completions'
if ('--output' -cnotin @(& $cliPath __complete 'x--o' icons 'source image.png') -or
    '--name' -cnotin @(& $cliPath __complete 'x--n' icons --output 'output directory' 'source image.png') -or
    @(& $cliPath __complete 'x--o' icons 'source image.png' extra).Count -ne 0 -or
    @(& $cliPath __complete 'x--o' icons 'source image.png' --).Count -ne 0) {
    throw 'Installed completion parser mishandled positional arguments or the terminator.'
}
Write-Host 'PASS: installed positional argument completion'

$bash = if ($IsWindows) {
    # System32\bash.exe is the WSL launcher. Use the Bash that ships with Git
    # for Windows so the generated script calls the installed Windows apphost.
    $git = Get-Command git -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($git) {
        $gitBash = Join-Path (Split-Path (Split-Path $git.Source -Parent) -Parent) 'bin/bash.exe'
        if (Test-Path -LiteralPath $gitBash -PathType Leaf) { $gitBash }
    }
} else {
    (Get-Command bash -CommandType Application | Select-Object -First 1).Source
}
if ($bash) {
    $bashTest = @'
set -eu
source "$SHARPITE_COMPLETION_TEST_DIR/bash.completion"
COMP_WORDS=(sharpite bundle appimage --r); COMP_CWORD=3; COMP_LINE='sharpite bundle appimage --r'; COMP_POINT=${#COMP_LINE}
_sharpite_complete
[[ " ${COMPREPLY[*]} " == *' --runtime '* ]] || exit 1
COMP_WORDS=(sharpite icons 'source image.png' --o); COMP_CWORD=3; COMP_LINE='sharpite icons "source image.png" --o'; COMP_POINT=${#COMP_LINE}
_sharpite_complete
[[ " ${COMPREPLY[*]} " == *' --output '* ]] || exit 4
COMP_WORDS=(sharpite completions --shell = po); COMP_CWORD=4; COMP_LINE='sharpite completions --shell=po'; COMP_POINT=${#COMP_LINE}
_sharpite_complete
[[ " ${COMPREPLY[*]} " == *' powershell '* ]] || exit 2
COMP_WORDS=(sharpite bundle appimage -- --r); COMP_CWORD=4; COMP_LINE='sharpite bundle appimage -- --r'; COMP_POINT=${#COMP_LINE}
_sharpite_complete
[[ ${#COMPREPLY[@]} -eq 0 ]] || exit 3
echo 'PASS: installed Bash completions'
'@
    [IO.File]::WriteAllText("$work/bash-test.sh", ($bashTest -replace "`r`n", "`n") + "`n")
    & $bash "$work/bash-test.sh"
} elseif ($IsWindows) {
    Write-Host 'SKIP: Git Bash is not installed.'
}
if ($IsLinux -or $IsMacOS) {
    $zsh = Get-Command zsh -ErrorAction SilentlyContinue
    if ($IsMacOS -and !$zsh) { throw 'Zsh is required on macOS.' }
    if ($zsh) {
        Set-Content "$work/zsh-test.zsh" @'
emulate -L zsh
compdef() { :; }
source "$SHARPITE_COMPLETION_TEST_DIR/zsh.completion"
compadd() { shift; print -rl -- "$@"; }
_files() { :; }
words=(sharpite bundle appimage --r); CURRENT=4; PREFIX=--r
output=$(_sharpite)
[[ "${(f)output}" == *--runtime* ]] || exit 1
words=(sharpite icons 'source image.png' --o); CURRENT=4; PREFIX=--o
output=$(_sharpite)
[[ "${(f)output}" == *--output* ]] || exit 4
words=(sharpite completions --shell=po); CURRENT=3; PREFIX=--shell=po
output=$(_sharpite)
[[ "$output" == *--shell=powershell* ]] || exit 2
words=(sharpite bundle appimage -- --r); CURRENT=5; PREFIX=--r
output=$(_sharpite)
[[ -z "$output" ]] || exit 3
print 'PASS: installed Zsh completions'
'@
        & $zsh.Source "$work/zsh-test.zsh"
    }
    $fish = Get-Command fish -ErrorAction SilentlyContinue
    if ($fish) {
        Set-Content "$work/fish-test.fish" @'
source "$SHARPITE_COMPLETION_TEST_DIR/fish.completion"
contains -- --runtime (complete -C 'sharpite bundle appimage --r'); or exit 1
contains -- --output (complete -C 'sharpite icons "source image.png" --o'); or exit 4
contains -- --shell=powershell (complete -C 'sharpite completions --shell=po'); or exit 2
contains -- --runtime (complete -C 'sharpite bundle appimage -- --r'); and exit 3
echo 'PASS: installed Fish completions'
'@
        & $fish.Source "$work/fish-test.fish"
    }
    $elvish = Get-Command elvish -ErrorAction SilentlyContinue
    if ($elvish) {
        $load = 'eval (slurp < $E:SHARPITE_COMPLETION_TEST_DIR/elvish.completion); '
        $runtime = & $elvish.Source -c ($load + '$edit:completion:arg-completer[sharpite] sharpite bundle appimage --r | each {|x| echo $x }')
        $positional = & $elvish.Source -c ($load + '$edit:completion:arg-completer[sharpite] sharpite icons "source image.png" --o | each {|x| echo $x }')
        $attached = & $elvish.Source -c ($load + '$edit:completion:arg-completer[sharpite] sharpite completions --shell=po | each {|x| echo $x }')
        $ended = & $elvish.Source -c ($load + '$edit:completion:arg-completer[sharpite] sharpite bundle appimage -- --r | each {|x| echo $x }')
        if ('--runtime' -cnotin $runtime -or '--output' -cnotin $positional -or '--shell=powershell' -cnotin $attached -or '--runtime' -cin $ended) {
            throw 'Elvish completion returned unexpected candidates.'
        }
        Write-Host 'PASS: installed Elvish completions'
    }
}
