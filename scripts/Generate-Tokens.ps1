function ConvertTo-Base64Url {
    param([byte[]]$Bytes)

    return [Convert]::ToBase64String($Bytes).
        TrimEnd('=').
        Replace('+', '-').
        Replace('/', '_')
}

$secret = $env:Jwt__Secret

if ([string]::IsNullOrWhiteSpace($secret) -or $secret.Length -lt 32) {
    throw "Jwt__Secret is missing or too short."
}

function New-JwtToken {
    param(
        [string]$Username,
        [string]$Role
    )

    $header = @{
        alg = "HS256"
        typ = "JWT"
    } | ConvertTo-Json -Compress

    $now = [DateTimeOffset]::UtcNow

    $payload = @{
        sub = $Username
        name = $Username
        role = $Role
        iss = "SCM-2235"
        aud = "SCM-2235-Clients"
        nbf = $now.ToUnixTimeSeconds()
        exp = $now.AddHours(2).ToUnixTimeSeconds()
    } | ConvertTo-Json -Compress

    $headerEncoded = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes($header))
    $payloadEncoded = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes($payload))

    $unsignedToken = "$headerEncoded.$payloadEncoded"

    $hmac = [System.Security.Cryptography.HMACSHA256]::new(
        [Text.Encoding]::UTF8.GetBytes($secret)
    )

    try {
        $signature = $hmac.ComputeHash(
            [Text.Encoding]::UTF8.GetBytes($unsignedToken)
        )
    }
    finally {
        $hmac.Dispose()
    }

    $signatureEncoded = ConvertTo-Base64Url $signature

    return "$unsignedToken.$signatureEncoded"
}

Write-Output "USER TOKEN:"
New-JwtToken -Username "SCM_User" -Role "User"

Write-Output "`nADMIN TOKEN:"
New-JwtToken -Username "SCM_Admin" -Role "Admin"
