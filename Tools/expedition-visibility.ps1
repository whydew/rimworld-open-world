function Assert-VisibleExpedition([string]$Directory) {
    $path = Join-Path $Directory 'visibility.txt'
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Missing visibility.txt in $Directory. Verify legacy runs as described in docs/expedition-benchmark.md."
    }
    if ((Get-Content -LiteralPath $path -Raw) -notmatch '^visible\r?\n?\z') {
        throw "Only visible expeditions can be compared. Check $path"
    }
}
