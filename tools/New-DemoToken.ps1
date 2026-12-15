param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("admin", "user")]
    [string]$User,
    [ValidateRange(1, 1440)]
    [int]$LifetimeMinutes = 30
)

$secret = $env:JWT_SECRET
if ([string]::IsNullOrWhiteSpace($secret)) {
    throw "Set JWT_SECRET before generating a demo token."
}

$keyBytes = [System.Text.Encoding]::UTF8.GetBytes($secret)
if ($keyBytes.Length -lt 32) {
    throw "JWT_SECRET must be at least 32 bytes."
}

function ConvertTo-Base64Url([byte[]]$Bytes) {
    return [Convert]::ToBase64String($Bytes).TrimEnd("=").Replace("+", "-").Replace("/", "_")
}

$issuedAt = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
$header = ConvertTo-Base64Url ([System.Text.Encoding]::UTF8.GetBytes('{"alg":"HS256","typ":"JWT"}'))
$payloadJson = @{
    iss = "scm-4287"
    aud = "scm-4287"
    sub = $User
    role = $User
    iat = $issuedAt
    nbf = $issuedAt
    exp = $issuedAt + ($LifetimeMinutes * 60)
} | ConvertTo-Json -Compress
$payload = ConvertTo-Base64Url ([System.Text.Encoding]::UTF8.GetBytes($payloadJson))
$signingInput = "$header.$payload"
$hmac = [System.Security.Cryptography.HMACSHA256]::new($keyBytes)

try {
    $signature = ConvertTo-Base64Url $hmac.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($signingInput))
}
finally {
    $hmac.Dispose()
}

Write-Output "$signingInput.$signature"
