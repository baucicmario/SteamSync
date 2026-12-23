# Deterministic, read-only verification script for SteamSync ICM context files.
# Checks: (1) markdown links + exact filename casing, (2) zero hard links to temp audit files,
# (3) zero secret patterns, (4) estimated token budgets against Van Clief ICM targets.
# Never modifies files, never invokes Git, never touches %AppData% or Steam.

$ErrorActionPreference = 'Stop'
$root = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))

$icmDocs = @(
    'AGENTS.md',
    '_ai\CONTEXT.md',
    '_ai\status.md',
    '_ai\tasks.md',
    '_ai\open-questions.md',
    '_ai\decisions.md',
    '_ai\rules\working-principles.md',
    '_ai\workflows\CONTEXT.md',
    '_ai\workflows\session.md',
    '_ai\workflows\bug-fix.md',
    '_ai\workflows\feature-or-detector.md',
    '_ai\workflows\review-and-verify.md',
    'src\SteamSync.Core\CONTEXT.md',
    'src\SteamSync.UI\CONTEXT.md',
    'tests\SteamSync.Core.Tests\CONTEXT.md'
)

$extraDocs = @(
    'CLAUDE.md',
    'GEMINI.md',
    '.github\copilot-instructions.md',
    'README.md',
    'src\README.md',
    'src\SteamSync.Core\README.md',
    'src\SteamSync.UI\README.md',
    'tests\README.md',
    'tests\SteamSync.Core.Tests\README.md',
    'references\README.md',
    'docs\INDEX.md',
    'docs\00-README.md',
    'docs\01-BIG-PICTURE.md',
    'docs\PERFORMANCE.md'
)

$snapshot = '_ai\checkpoint.md'
if (Test-Path -LiteralPath (Join-Path $root $snapshot) -PathType Leaf) {
    $icmDocs += $snapshot
}
$allDocs = $icmDocs + $extraDocs
$broken = 0
$caseErr = 0
$links = 0

Write-Output '=== 1. LINK & CASE CHECK ==='
foreach ($rel in $allDocs) {
    $full = Join-Path $root $rel
    if (-not (Test-Path $full)) {
        Write-Output "MISSING_DOC: $rel"
        $broken++
        continue
    }
    $text = Get-Content -Path $full -Raw
    foreach ($m in [regex]::Matches($text, '\[[^\]]+\]\(([^)#]+)(?:#[^)]*)?\)')) {
        $l = $m.Groups[1].Value.Trim()
        if ($l -match '^https?://' -or $l -match '^mailto:') { continue }
        $links++
        $target = [System.IO.Path]::GetFullPath((Join-Path (Split-Path $full -Parent) ($l -replace '/', '\')))
        if (-not (Test-Path $target)) {
            Write-Output "BROKEN_LINK: $rel -> $l"
            $broken++
            continue
        }
        if ($target.StartsWith($root, [System.StringComparison]::OrdinalIgnoreCase)) {
            $cur = $root
            $parts = $target.Substring($root.Length).TrimStart('\') -split '\\'
            foreach ($seg in $parts) {
                if ([string]::IsNullOrEmpty($seg)) { continue }
                $actual = Get-ChildItem -Path $cur -Force -ErrorAction SilentlyContinue |
                    Where-Object { $_.Name -ieq $seg } | Select-Object -First 1
                if ($null -eq $actual) {
                    Write-Output "MISSING_SEG: $rel -> $l ($seg)"
                    $broken++
                    break
                }
                if ($actual.Name -cne $seg) {
                    Write-Output "CASE_MISMATCH: $rel -> $l (given: $seg, actual: $($actual.Name))"
                    $caseErr++
                }
                $cur = $actual.FullName
            }
        }
    }
}
Write-Output "Checked: $links links across $($allDocs.Count) files | Broken: $broken | Case mismatches: $caseErr"

Write-Output '=== 2. TEMP AUDIT LINK CHECK ==='
$auditHits = Select-String -Path ($allDocs | ForEach-Object { Join-Path $root $_ }) -Pattern '\]\([^)]*CODEBASE_(AUDIT|REVIEW_V2)\.md'
if ($auditHits) {
    $auditHits | ForEach-Object { Write-Output "TEMP_AUDIT_LINK: $($_.Path.Substring($root.Length+1)):$($_.LineNumber)" }
    $broken += ($auditHits | Measure-Object).Count
} else {
    Write-Output 'OK: 0 hard links to CODEBASE_AUDIT.md / CODEBASE_REVIEW_V2.md'
}

Write-Output '=== 3. SECRET PATTERN CHECK ==='
$secretHits = Select-String -Path ($icmDocs | ForEach-Object { Join-Path $root $_ }) -Pattern '(Bearer\s+[A-Za-z0-9._-]{10,}|api[_-]?key\s*[:=]\s*["'']?[A-Za-z0-9]{12,}|-----BEGIN)'
if ($secretHits) {
    $secretHits | ForEach-Object { Write-Output "SECRET_HIT: $($_.Path.Substring($root.Length+1)):$($_.LineNumber)" }
    $broken += ($secretHits | Measure-Object).Count
} else {
    Write-Output 'OK: 0 secret patterns detected'
}

Write-Output '=== 4. TOKEN BUDGET ESTIMATE (bytes/4) ==='
$bundle = @('AGENTS.md',$snapshot,'_ai\status.md','_ai\tasks.md','_ai\workflows\CONTEXT.md','_ai\workflows\bug-fix.md','src\SteamSync.Core\CONTEXT.md','tests\SteamSync.Core.Tests\CONTEXT.md')
$bTok = 0
foreach ($rel in $icmDocs) {
    $len = (Get-Item (Join-Path $root $rel)).Length
    $tok = [math]::Round($len / 4)
    if ($bundle -contains $rel) { $bTok += $tok }
    Write-Output ("{0,-42} {1,5} B  ~{2,4} tok" -f $rel, $len, $tok)
}
Write-Output "Bug-fix startup (excluding selective session sections and source): ~$bTok tokens (ICM step target: 2,000-8,000 total)"

if ($broken -gt 0 -or $caseErr -gt 0) {
    exit 1
}
exit 0
