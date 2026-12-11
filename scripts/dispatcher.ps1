# dispatcher.ps1 -- Forwards incoming webhook signals to the in-process BridgeRouter
#
# Listens on port 8764. Validates source tag, then forwards all payloads to
# port 8765 where BridgeRouter (inside NT8) routes by instrument.
#
# Control paths
#   /arm, /disarm, /mode/*   converted to a JSON cmd payload and forwarded to port 8765.
#       BridgeRouter broadcasts it to every instance; each instance still applies its own
#       source and secret checks. The generated payload carries -CommandSource as its source
#       and no secret, so a command only takes effect on instances whose Signal Source equals
#       -CommandSource and that have no WebhookSecret configured.
#   /stop                    shuts the dispatcher down.
#   Control paths are honoured only for requests made on this machine. Anything relayed by
#   the public tunnel carries X-Forwarded-* headers and is refused with 403, so learning the
#   public URL is not enough to stop or re-arm the bridge.
#
# The list of accepted source tags is NOT stored in this script. It is read from
# a JSON array of strings (e.g. ["MyIndicator_v1", "OtherIndicator_v1"]) so the
# allow-list can be changed without editing code, and so that deployment-specific
# names never live in source control next to the code.
#
# Usage:
#   .\dispatcher.ps1 -SourcesFile C:\path\to\SignalSources.json
#   .\dispatcher.ps1 -SourcesFile C:\path\to\SignalSources.json -ListenPort 8764
#
# Start the public tunnel pointing at this dispatcher:
#   ngrok http 8764 --host-header=localhost --domain=<your-static-domain>

param(
    [Parameter(Mandatory = $true)]
    [string] $SourcesFile,
    [int] $ListenPort  = 8764,                  # port this dispatcher listens on (the tunnel points here)
    [int] $RouterPort  = 8765,                  # port of the in-process BridgeRouter; must equal BridgeRouter.Port
    [string] $CommandSource = "BridgeCommand"   # source tag stamped on /arm, /disarm and /mode payloads
)

# Fail closed: without a readable allow-list the dispatcher refuses to start,
# rather than silently accepting a built-in set of sources.
if (-not (Test-Path $SourcesFile)) {
    Write-Host "ERROR: sources file not found: $SourcesFile" -ForegroundColor Red
    exit 1
}
try {
    $knownSources = @(Get-Content $SourcesFile -Raw | ConvertFrom-Json | ForEach-Object { [string]$_ })
} catch {
    Write-Host "ERROR: could not parse sources file $SourcesFile : $_" -ForegroundColor Red
    exit 1
}
if ($knownSources.Count -eq 0) {
    Write-Host "ERROR: sources file $SourcesFile contains no source tags." -ForegroundColor Red
    exit 1
}

Write-Host "Bridge dispatcher listening on http://localhost:$ListenPort/  (forwards to router :$RouterPort)" -ForegroundColor Cyan
Write-Host "Cmd paths: /arm /disarm /mode/auto /mode/semi" -ForegroundColor Gray
Write-Host "Press Ctrl+C to stop." -ForegroundColor Gray
Write-Host ""
Write-Host "Accepts: $($knownSources -join ', ')" -ForegroundColor Gray

$listener = New-Object System.Net.HttpListener
$listener.Prefixes.Add("http://localhost:$ListenPort/")
$listener.Start()

# Answers the caller with 200 OK. Always sent before forwarding, so the alert sender is never kept waiting.
function Send-OK($ctx) {
    Send-Status $ctx 200 "OK"
}

# Answers the caller with the given status code and text.
function Send-Status($ctx, [int]$code, [string]$text) {
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($text)
    $ctx.Response.StatusCode = $code
    $ctx.Response.ContentLength64 = $bytes.Length
    $ctx.Response.OutputStream.Write($bytes, 0, $bytes.Length)
    $ctx.Response.OutputStream.Close()
}

# Posts a body to the in-process router. A failure is reported and swallowed: it means the router is not running.
function Forward($body) {
    try {
        Invoke-RestMethod -Uri "http://localhost:$RouterPort/" -Method POST -Body $body -ContentType "application/json" -TimeoutSec 5 | Out-Null
        Write-Host "  -> :$RouterPort OK" -ForegroundColor Green
    } catch {
        Write-Host "  -> :$RouterPort (not connected)" -ForegroundColor DarkGray
    }
}

try {
    while ($true) {
        try {
            # Poll with 300ms timeout so Ctrl+C is processed between checks
            $async = $listener.BeginGetContext($null, $null)
            while (-not $async.AsyncWaitHandle.WaitOne(300)) { }
            if (-not $listener.IsListening) { break }
            $context = $listener.EndGetContext($async)
            $path = $context.Request.Url.AbsolutePath
            $body = [System.IO.StreamReader]::new($context.Request.InputStream).ReadToEnd()

            # Control paths are for the operator on this machine only. The tunnel adds
            # X-Forwarded-* headers to everything it relays, so their presence means the request
            # came from outside: refuse it before acting on it.
            $isControlPath = ($path -eq "/stop") -or ($path -match "^/(arm|disarm|mode/.+)$")
            $viaTunnel     = ($null -ne $context.Request.Headers["X-Forwarded-For"]) -or
                             ($null -ne $context.Request.Headers["X-Forwarded-Host"])
            if ($isControlPath -and $viaTunnel) {
                Write-Host "$(Get-Date -Format 'HH:mm:ss')  REFUSED control path $path from outside" -ForegroundColor Red
                Send-Status $context 403 "Forbidden"
                continue
            }
            # /stop -- graceful shutdown
            if ($path -eq "/stop") {
                Write-Host "$(Get-Date -Format 'HH:mm:ss')  STOP received -- shutting down" -ForegroundColor Cyan
                Send-OK $context
                break
            }

            # /arm  /disarm  /mode/semi  /mode/auto -- convert to cmd JSON and forward to router
            if ($path -match "^/(arm|disarm|mode/.+)$") {
                $cmd   = if ($path -eq "/arm") { "arm" } elseif ($path -eq "/disarm") { "disarm" } else { "mode" }
                $value = if ($path -match "^/mode/(.+)$") { $matches[1] } else { "" }
                Write-Host "$(Get-Date -Format 'HH:mm:ss')  CMD: $($path.TrimStart('/')) -> :$RouterPort" -ForegroundColor Cyan
                $cmdBody = "{`"type`":`"cmd`",`"cmd`":`"$cmd`",`"value`":`"$value`",`"source`":`"$CommandSource`"}"
                Send-OK $context
                Forward $cmdBody
                continue
            }

            # Drop payloads with no recognised source tag (for example plain-text alerts).
            # Native payloads carry the tag in "source"; third-party payloads that cannot be edited carry it in "custom1".
            $sourceMatch = [regex]::Match($body, '"source"\s*:\s*"([^"]+)"')
            if (-not $sourceMatch.Success) {
                $sourceMatch = [regex]::Match($body, '"custom1"\s*:\s*"([^"]+)"')
            }
            if (-not $sourceMatch.Success) {
                Write-Host "$(Get-Date -Format 'HH:mm:ss')  DROP unknown source: no source/custom1 tag" -ForegroundColor DarkYellow
                Send-OK $context
                continue
            }
            if ($knownSources -notcontains $sourceMatch.Groups[1].Value) {
                Write-Host "$(Get-Date -Format 'HH:mm:ss')  DROP unknown source: $($sourceMatch.Groups[1].Value)" -ForegroundColor DarkYellow
                Send-OK $context
                continue
            }

            # Parse symbol for logging only -- routing is handled by BridgeRouter
            $symbolMatch = [regex]::Match($body, '"symbol"\s*:\s*"([^"]+)"')
            if (-not $symbolMatch.Success) {
                $symbolMatch = [regex]::Match($body, '"ticker"\s*:\s*"([^"]+)"')
            }
            $symbol = if ($symbolMatch.Success) { $symbolMatch.Groups[1].Value.ToUpper() } else { "?" }
            $symbol = $symbol.TrimEnd('!')
            $symbol = [regex]::Replace($symbol, '\d+$', '')

            Write-Host "$(Get-Date -Format 'HH:mm:ss')  $symbol -> :$RouterPort" -ForegroundColor Yellow

            # Respond to TradingView immediately before forwarding
            Send-OK $context

            Forward $body

        } catch [System.Net.HttpListenerException] {
            break
        } catch {
            Write-Host "Dispatcher error: $_" -ForegroundColor Red
        }
    }
} finally {
    $listener.Stop()
    Write-Host "Dispatcher stopped." -ForegroundColor Gray
}
