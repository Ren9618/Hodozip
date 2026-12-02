# Minimal loopback GitHub Releases API mock for the Hodozip update E2E.
# Usage: pwsh -File tests/e2e/mock-update-server.ps1 -Port <port> -ReadyFile <path>

param(
    [Parameter(Mandatory = $true)]
    [int]$Port,
    [Parameter(Mandatory = $true)]
    [string]$ReadyFile,
    [string]$TagName = 'v99.0.0'
)

$ErrorActionPreference = 'Stop'

$json = @{
    tag_name = $TagName
    name = "Hodozip $TagName"
    html_url = 'https://example.invalid/hodozip/releases'
    assets = @()
} | ConvertTo-Json -Compress

$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $Port)
$listener.Start()
try {
    Set-Content -LiteralPath $ReadyFile -Value 'ready' -Encoding ascii

    while ($true) {
        $client = $listener.AcceptTcpClient()
        try {
            $stream = $client.GetStream()
            $reader = [System.IO.StreamReader]::new(
                $stream,
                [System.Text.Encoding]::ASCII,
                $false,
                1024,
                $true)

            # リクエスト ヘッダーを読み切ってから応答する。
            $line = $reader.ReadLine()
            while ($null -ne $line -and $line -ne '') {
                $line = $reader.ReadLine()
            }

            $body = [System.Text.Encoding]::UTF8.GetBytes($json)
            $header = "HTTP/1.1 200 OK`r`nContent-Type: application/json; charset=utf-8`r`nContent-Length: $($body.Length)`r`nConnection: close`r`n`r`n"
            $headerBytes = [System.Text.Encoding]::ASCII.GetBytes($header)
            $stream.Write($headerBytes, 0, $headerBytes.Length)
            $stream.Write($body, 0, $body.Length)
            $stream.Flush()
        }
        catch {
            # 1 リクエストの失敗でサーバーを止めない。
        }
        finally {
            $client.Dispose()
        }
    }
}
finally {
    $listener.Stop()
}
