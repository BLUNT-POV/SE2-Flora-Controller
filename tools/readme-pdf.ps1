# Makes a PDF of README.md with the pictures built in, for the zip. Uses Microsoft Edge, which comes with Windows.
# Handles only the markdown this README uses: headings, paragraphs, lists (one level down), tables, pictures, links, bold, code.
param([Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = "Stop"
$repo = Split-Path $PSScriptRoot -Parent
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $edge) { throw "Microsoft Edge not found, no PDF made." }

$base = ([Uri]((Resolve-Path $repo).Path + "\")).AbsoluteUri
function Format-Inline([string]$s) {
    if ($s -match '^\s*<img ') { return $s }
    $codes = New-Object System.Collections.ArrayList
    $s = [regex]::Replace($s, '`([^`]+)`', { param($m) [void]$codes.Add($m.Groups[1].Value); "@@$($codes.Count - 1)@@" })
    $s = $s.Replace('&', '&amp;').Replace('<', '&lt;')
    $s = [regex]::Replace($s, '!\[([^\]]*)\]\(([^)]+)\)', '<img src="$2" alt="$1">')
    $s = [regex]::Replace($s, '\[([^\]]+)\]\(([^)]+)\)', '<a href="$2">$1</a>')
    $s = [regex]::Replace($s, '\*\*(.+?)\*\*', '<b>$1</b>')
    for ($i = 0; $i -lt $codes.Count; $i++) {
        $s = $s.Replace("@@$i@@", '<code>' + $codes[$i].Replace('&', '&amp;').Replace('<', '&lt;') + '</code>')
    }
    $s
}

$html = New-Object System.Text.StringBuilder
$script:text = ''; $script:depth = 0; $script:table = $false
function Add-Html($s) { [void]$html.AppendLine($s) }
function Complete-Text { if ($script:text) { $t = Format-Inline $script:text; if ($script:depth -gt 0) { Add-Html "<li>$t</li>" } else { Add-Html "<p>$t</p>" }; $script:text = '' } }
function Set-Depth([int]$d) { while ($script:depth -lt $d) { Add-Html '<ul>'; $script:depth++ }; while ($script:depth -gt $d) { Add-Html '</ul>'; $script:depth-- } }

foreach ($line in (Get-Content (Join-Path $repo "README.md") -Encoding UTF8) + '') {
    if ($script:table -and $line -notmatch '^\s*\|') { Add-Html '</table>'; $script:table = $false }
    if ($line -match '^\s*$') { Complete-Text }
    elseif ($line -match '^(#+)\s+(.*)') { Complete-Text; Set-Depth 0; $n = $Matches[1].Length; Add-Html "<h$n>$(Format-Inline $Matches[2])</h$n>" }
    elseif ($line -match '^\s*\|[-|\s]+$') { }
    elseif ($line -match '^\s*\|(.*)\|\s*$') {
        $cells = $Matches[1].Split('|')
        Complete-Text
        $tag = 'td'
        if (-not $script:table) { Add-Html '<table>'; $script:table = $true; $tag = 'th' }
        Add-Html ('<tr>' + (($cells | ForEach-Object { "<$tag>$(Format-Inline $_.Trim())</$tag>" }) -join '') + '</tr>')
    }
    elseif ($line -match '^(\s*)- (.*)') { $d = if ($Matches[1].Length -ge 2) { 2 } else { 1 }; $t = $Matches[2]; Complete-Text; Set-Depth $d; $script:text = $t }
    elseif ($script:text) { $script:text += ' ' + $line.Trim() }
    else { if ($line -notmatch '^\s') { Set-Depth 0 } elseif ($script:depth -gt 1) { Set-Depth 1 }; $script:text = $line.Trim() }
}
Complete-Text; Set-Depth 0

$css = 'body{font:11pt/1.5 "Segoe UI",sans-serif;color:#1f2328}h1,h2{border-bottom:1px solid #d1d9e0;padding-bottom:4px}h1,h2,h3{break-after:avoid;line-height:1.25}code{background:#eff1f3;border-radius:4px;padding:1px 4px;font:9.5pt Consolas,monospace;overflow-wrap:anywhere;display:inline-block;max-width:100%;box-sizing:border-box;line-height:1.3}li{margin:3px 0}table{border-collapse:collapse;margin:8px 0}td,th{border:1px solid #d1d9e0;padding:5px 9px}img{max-width:100%}p>img{max-height:560px;width:auto}tr,img{break-inside:avoid}a{color:#0969da}'
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("readme-pdf-" + [Guid]::NewGuid())
New-Item -ItemType Directory $tmp | Out-Null
try {
    # Edge keeps pictures uncompressed in the PDF: hand it JPEG copies at most 1400 px wide (the README keeps its own files).
    Add-Type -AssemblyName PresentationCore
    $html = [regex]::Replace($html.ToString(), 'src="([^"]+\.(?:webp|png|jpg|jpeg))"', {
        param($m)
        $file = Join-Path $repo $m.Groups[1].Value
        if (-not (Test-Path $file)) { return $m.Value }
        $frame = [Windows.Media.Imaging.BitmapDecoder]::Create([Uri]$file, 'None', 'OnLoad').Frames[0]
        $scale = [Math]::Min(1.0, 1400.0 / $frame.PixelWidth)
        $small = New-Object Windows.Media.Imaging.TransformedBitmap($frame, (New-Object Windows.Media.ScaleTransform($scale, $scale)))
        $jpg = New-Object Windows.Media.Imaging.JpegBitmapEncoder
        $jpg.QualityLevel = 82
        $jpg.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($small))
        $out = Join-Path $tmp ([IO.Path]::GetFileNameWithoutExtension($file) + ".jpg")
        $s = [IO.File]::Create($out); try { $jpg.Save($s) } finally { $s.Dispose() }
        'src="' + ([Uri]$out).AbsoluteUri + '"'
    })
    $page = Join-Path $tmp "readme.html"
    [IO.File]::WriteAllText($page, "<!DOCTYPE html><html lang=`"en`"><head><meta charset=`"utf-8`"><title>SE2 - Flora Controller</title><base href=`"$base`"><style>@page{size:A4;margin:16mm}$css</style></head><body>$html</body></html>")
    $arguments = "--headless --disable-gpu --no-first-run --no-pdf-header-footer --user-data-dir=`"$tmp\edge`" --print-to-pdf=`"$Out`" `"$(([Uri]$page).AbsoluteUri)`""
    $p = Start-Process $edge $arguments -PassThru -WindowStyle Hidden
    if (-not $p.WaitForExit(60000)) { $p.Kill(); throw "Edge did not finish the PDF." }
    if (-not (Test-Path $Out)) { throw "Edge made no PDF." }
} finally { Start-Sleep 1; Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
