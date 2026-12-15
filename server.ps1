<#
  My Music Library - a tiny private local server.
  Start it by double-clicking "start.bat".
  Songs are stored in the "media" folder, the index lives in "data\library.json".
#>

param([int]$Port = 8787, [switch]$NoBrowser)

$root      = Split-Path -Parent $MyInvocation.MyCommand.Path
$mediaDir  = Join-Path $root 'media'
$dataDir   = Join-Path $root 'data'
$libFile   = Join-Path $dataDir 'library.json'
$indexFile = Join-Path $root 'app\index.html'

New-Item -ItemType Directory -Force -Path $mediaDir | Out-Null
New-Item -ItemType Directory -Force -Path $dataDir  | Out-Null
if (-not (Test-Path -LiteralPath $libFile)) {
  [System.IO.File]::WriteAllText($libFile, '[]', (New-Object System.Text.UTF8Encoding($false)))
}

$script:Utf8 = New-Object System.Text.UTF8Encoding($false)
$script:AllowedExt = @('.mp3','.m4a','.m4b','.aac','.wav','.ogg','.oga','.opus','.flac','.webm','.weba','.mp4','.aiff','.aif','.wma')

# ---------------------------------------------------------------- library i/o

function Read-Library {
  try {
    $raw = [System.IO.File]::ReadAllText($libFile, [System.Text.Encoding]::UTF8)
    if ([string]::IsNullOrWhiteSpace($raw)) { return @() }
    $obj = ConvertFrom-Json -InputObject $raw
    if ($null -eq $obj) { return @() }
    $items = @($obj | Where-Object { $_ -ne $null })
    foreach ($it in $items) {
      if (-not $it.PSObject.Properties['title'])    { $it | Add-Member -NotePropertyName title    -NotePropertyValue ([System.IO.Path]::GetFileNameWithoutExtension([string]$it.name)) -Force }
      if (-not $it.PSObject.Properties['artist'])   { $it | Add-Member -NotePropertyName artist   -NotePropertyValue '' -Force }
      if (-not $it.PSObject.Properties['album'])    { $it | Add-Member -NotePropertyName album    -NotePropertyValue '' -Force }
      if (-not $it.PSObject.Properties['art'])      { $it | Add-Member -NotePropertyName art      -NotePropertyValue '' -Force }
      if (-not $it.PSObject.Properties['favorite']) { $it | Add-Member -NotePropertyName favorite -NotePropertyValue $false -Force }
      if (-not $it.PSObject.Properties['duration']) { $it | Add-Member -NotePropertyName duration -NotePropertyValue 0 -Force }
      if (-not $it.PSObject.Properties['size'])     { $it | Add-Member -NotePropertyName size     -NotePropertyValue 0 -Force }
      if (-not $it.PSObject.Properties['added'])    { $it | Add-Member -NotePropertyName added    -NotePropertyValue '' -Force }
      if (-not $it.PSObject.Properties['edited'])   { $it | Add-Member -NotePropertyName edited   -NotePropertyValue $false -Force }
    }
    return $items
  } catch {
    return @()
  }
}

function Write-Library($items) {
  $arr = @($items | Where-Object { $_ -ne $null })
  if ($arr.Count -eq 0) { $json = '[]' }
  else { $json = ConvertTo-Json -InputObject $arr -Depth 8 }
  [System.IO.File]::WriteAllText($libFile, $json, $Utf8)
}

# ---------------------------------------------------------------- http helpers

function Get-Mime([string]$ext) {
  switch ($ext) {
    '.mp3'  { 'audio/mpeg' }
    '.m4a'  { 'audio/mp4' }
    '.m4b'  { 'audio/mp4' }
    '.aac'  { 'audio/aac' }
    '.wav'  { 'audio/wav' }
    '.ogg'  { 'audio/ogg' }
    '.oga'  { 'audio/ogg' }
    '.opus' { 'audio/ogg' }
    '.flac' { 'audio/flac' }
    '.webm' { 'audio/webm' }
    '.weba' { 'audio/webm' }
    '.mp4'  { 'audio/mp4' }
    '.aiff' { 'audio/aiff' }
    '.aif'  { 'audio/aiff' }
    '.wma'  { 'audio/x-ms-wma' }
    '.html' or '.htm' { 'text/html; charset=utf-8' }
    '.css'  { 'text/css; charset=utf-8' }
    '.js'   { 'text/javascript; charset=utf-8' }
    '.json' { 'application/json; charset=utf-8' }
    '.woff2' { 'font/woff2' }
    '.woff' { 'font/woff' }
    '.ttf'  { 'font/ttf' }
    '.png'  { 'image/png' }
    '.jpg' or '.jpeg' { 'image/jpeg' }
    '.webp' { 'image/webp' }
    '.gif'  { 'image/gif' }
    '.svg'  { 'image/svg+xml' }
    '.ico'  { 'image/x-icon' }
    default { 'application/octet-stream' }
  }
}

function Send-Bytes($ctx, [byte[]]$bytes, [string]$type, [int]$status = 200) {
  $res = $ctx.Response
  $res.StatusCode = $status
  $res.ContentType = $type
  $res.Headers['Cache-Control'] = 'no-store'
  $res.ContentLength64 = $bytes.Length
  if ($ctx.Request.HttpMethod -ne 'HEAD' -and $bytes.Length -gt 0) {
    $res.OutputStream.Write($bytes, 0, $bytes.Length)
  }
  $res.OutputStream.Close()
}

function Send-Text($ctx, [string]$text, [int]$status = 200) {
  Send-Bytes $ctx ($Utf8.GetBytes($text)) 'text/plain; charset=utf-8' $status
}

function Send-Json($ctx, $data, [switch]$AsArray) {
  if ($AsArray) {
    $arr = @($data | Where-Object { $_ -ne $null })
    if ($arr.Count -eq 0) { $json = '[]' }
    else { $json = ConvertTo-Json -InputObject $arr -Depth 8 }
  } else {
    $json = ConvertTo-Json -InputObject $data -Depth 8
    if ($null -eq $json) { $json = 'null' }
  }
  Send-Bytes $ctx ($Utf8.GetBytes($json)) 'application/json; charset=utf-8'
}

function Send-Media($ctx, [string]$name) {
  $safe = [System.IO.Path]::GetFileName($name)
  $full = Join-Path $mediaDir $safe
  if (-not (Test-Path -LiteralPath $full)) { Send-Text $ctx 'File not found' 404; return }

  $bytes = [System.IO.File]::ReadAllBytes($full)
  $len   = $bytes.Length
  $type  = Get-Mime ([System.IO.Path]::GetExtension($safe).ToLower())
  $start = 0
  $end   = $len - 1
  $partial = $false

  $range = $ctx.Request.Headers['Range']
  if ($range -and ($range -match '^bytes=(\d*)-(\d*)$')) {
    $s = $matches[1]; $e = $matches[2]
    if ($s -ne '' -and $e -ne '')      { $start = [int64]$s; $end = [int64]$e }
    elseif ($s -ne '')                 { $start = [int64]$s; $end = $len - 1 }
    elseif ($e -ne '')                 { $start = [math]::Max(0, $len - [int64]$e); $end = $len - 1 }
    if ($start -lt 0)   { $start = 0 }
    if ($end -ge $len)  { $end = $len - 1 }
    if ($start -gt $end) {
      $res = $ctx.Response
      $res.StatusCode = 416
      $res.Headers['Content-Range'] = "bytes */$len"
      $res.ContentLength64 = 0
      $res.OutputStream.Close()
      return
    }
    $partial = $true
  }

  $count = [int]($end - $start + 1)
  $res = $ctx.Response
  $res.StatusCode = $(if ($partial) { 206 } else { 200 })
  $res.ContentType = $type
  $res.Headers['Accept-Ranges'] = 'bytes'
  $res.Headers['Cache-Control'] = 'public, max-age=3600'
  if ($partial) { $res.Headers['Content-Range'] = "bytes $start-$end/$len" }
  $res.ContentLength64 = $count
  if ($ctx.Request.HttpMethod -ne 'HEAD' -and $count -gt 0) {
    $ms = New-Object System.IO.MemoryStream($bytes, [int]$start, $count)
    $ms.CopyTo($res.OutputStream)
    $ms.Dispose()
  }
  $res.OutputStream.Close()
}

function Send-File($ctx, [string]$path, [string]$type) {
  if (-not (Test-Path -LiteralPath $path)) { Send-Text $ctx 'Not found' 404; return }
  $bytes = [System.IO.File]::ReadAllBytes($path)
  Send-Bytes $ctx $bytes $type 200
}

# ---------------------------------------------------------------- request logic

function Invoke-Request($ctx) {
  $req  = $ctx.Request
  $path = $req.Url.AbsolutePath
  $method = $req.HttpMethod

  if ($method -eq 'OPTIONS') {
    $ctx.Response.StatusCode = 204
    $ctx.Response.Headers['Access-Control-Allow-Origin'] = '*'
    $ctx.Response.Headers['Access-Control-Allow-Methods'] = 'GET, POST, OPTIONS'
    $ctx.Response.Headers['Access-Control-Allow-Headers'] = 'Content-Type'
    $ctx.Response.OutputStream.Close()
    return
  }

  switch ($path) {
    '/'            { Send-File $ctx $indexFile 'text/html; charset=utf-8'; return }
    '/index.html'  { Send-File $ctx $indexFile 'text/html; charset=utf-8'; return }
    '/favicon.ico' { Send-Bytes $ctx ([byte[]]@()) 'image/x-icon' 204; return }

    '/api/songs' {
      Send-Json $ctx (Read-Library) -AsArray
      return
    }

    '/api/upload' {
      $rawName = $req.QueryString['name']
      if ([string]::IsNullOrWhiteSpace($rawName)) { $rawName = 'song.mp3' }
      $name = [System.IO.Path]::GetFileName($rawName)
      $ext  = [System.IO.Path]::GetExtension($name).ToLower()
      if ($script:AllowedExt -notcontains $ext) {
        Send-Json $ctx @{ error = 'Unsupported file type: ' + $ext }
        return
      }

      $id   = [guid]::NewGuid().ToString('N')
      $file = $id + $ext
      $dest = Join-Path $mediaDir $file
      $fs = [System.IO.File]::Create($dest)
      try { $req.InputStream.CopyTo($fs) } finally { $fs.Close() }

      $size = (Get-Item -LiteralPath $dest).Length
      if ($size -le 0) {
        Remove-Item -LiteralPath $dest -Force -ErrorAction SilentlyContinue
        Send-Json $ctx @{ error = 'Empty upload' }
        return
      }

      $item = [pscustomobject]@{
        id       = $id
        file     = $file
        name     = $name
        title    = [System.IO.Path]::GetFileNameWithoutExtension($name)
        artist   = ''
        favorite = $false
        added    = (Get-Date).ToString('o')
        size     = $size
        duration = 0
      }
      $lib = @(Read-Library)
      $lib += $item
      Write-Library $lib
      Send-Json $ctx $item
      return
    }

    '/api/update' {
      $reader = New-Object System.IO.StreamReader($req.InputStream, [System.Text.Encoding]::UTF8)
      $body = $reader.ReadToEnd()
      $patch = $null
      try { $patch = ConvertFrom-Json -InputObject $body } catch { }
      if ($null -eq $patch -or -not $patch.id) { Send-Json $ctx @{ error = 'Bad request' }; return }

      $lib = @(Read-Library)
      $found = $null
      foreach ($it in $lib) { if ([string]$it.id -eq [string]$patch.id) { $found = $it; break } }
      if ($null -eq $found) { Send-Json $ctx @{ error = 'Song not found' }; return }

      $props = @($patch.PSObject.Properties.Name)
      if ($props -contains 'title')    { $found.title    = [string]$patch.title }
      if ($props -contains 'artist')   { $found.artist   = [string]$patch.artist }
      if ($props -contains 'album')    { $found.album    = [string]$patch.album }
      if ($props -contains 'favorite') { $found.favorite = [bool]$patch.favorite }
      if ($props -contains 'duration') { $found.duration = [double]$patch.duration }
      if ($props -contains 'edited')   { $found.edited   = [bool]$patch.edited }
      if ($props -contains 'art') {
        $art = [string]$patch.art
        if ($art.Length -gt 3000000) { $art = '' }
        $found.art = $art
      }

      Write-Library $lib
      Send-Json $ctx $found
      return
    }

    '/api/delete' {
      $id = [string]$req.QueryString['id']
      $lib = @(Read-Library)
      $keep = @()
      $hit = $false
      foreach ($it in $lib) {
        if ([string]$it.id -eq $id) {
          $hit = $true
          $f = Join-Path $mediaDir ([string]$it.file)
          if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue }
        } else {
          $keep += $it
        }
      }
      if (-not $hit) { Send-Json $ctx @{ error = 'Song not found' }; return }
      Write-Library $keep
      Send-Json $ctx @{ ok = $true }
      return
    }

    '/api/open-folder' {
      Start-Process explorer.exe -ArgumentList $mediaDir
      Send-Json $ctx @{ ok = $true }
      return
    }

    '/api/_log' {
      $reader = New-Object System.IO.StreamReader($req.InputStream, [System.Text.Encoding]::UTF8)
      $body = $reader.ReadToEnd()
      $logPath = Join-Path $dataDir '_test.log'
      [System.IO.File]::AppendAllText($logPath, $body + "`r`n", $Utf8)
      Send-Json $ctx @{ ok = $true }
      return
    }
  }

  if ($path -match '^/app/([A-Za-z0-9_.-]+)$') {
    $f = Join-Path (Join-Path $root 'app') $matches[1]
    $ext = [System.IO.Path]::GetExtension($f).ToLower()
    $type = Get-Mime $ext
    Send-File $ctx $f $type
    return
  }

  if ($path.StartsWith('/media/')) {
    Send-Media $ctx $path.Substring(7)
    return
  }

  Send-Text $ctx 'Not found' 404
}

# ---------------------------------------------------------------- main loop

$listener = New-Object System.Net.HttpListener
$listener.Prefixes.Add("http://localhost:$Port/")
try {
  $listener.Start()
} catch {
  Write-Host ''
  Write-Host '  Could not start the server on port' $Port -ForegroundColor Yellow
  Write-Host '  It is probably already running. Opening the page anyway...' -ForegroundColor Yellow
  Write-Host ''
  if (-not $NoBrowser) { Start-Process "http://localhost:$Port/" }
  Start-Sleep -Seconds 4
  exit 1
}

Write-Host ''
Write-Host '  ===============================================' -ForegroundColor DarkGray
Write-Host '   My Music Library is running' -ForegroundColor Green
Write-Host "   Open:  http://localhost:$Port/" -ForegroundColor Cyan
Write-Host "   Songs: $mediaDir" -ForegroundColor DarkGray
Write-Host '   Keep this window open. Press Ctrl+C to stop.' -ForegroundColor DarkGray
Write-Host '  ===============================================' -ForegroundColor DarkGray
Write-Host ''

if (-not $NoBrowser) { Start-Process "http://localhost:$Port/" }

while ($listener.IsListening) {
  $ctx = $null
  try {
    $ctx = $listener.GetContext()
    Invoke-Request $ctx
  } catch [System.Net.HttpListenerException] {
    break
  } catch {
    if ($ctx) {
      try { Send-Text $ctx ('Server error: ' + $_.Exception.Message) 500 } catch { }
    }
  } finally {
    if ($ctx) { try { $ctx.Response.Close() } catch { } }
  }
}
