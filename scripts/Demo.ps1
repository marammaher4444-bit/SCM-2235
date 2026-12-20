<#
 Prints each demo step with a clear title, ready for screenshots.  Needs Service A running (docker compose up).
     .\scripts\Demo.ps1 -Base http://localhost:8081
#>
param([string]$Base = "http://localhost:8081")
New-Item -ItemType Directory -Force -Path .\logs | Out-Null
Start-Transcript -Path ".\logs\demo-$(Get-Date -Format 'yyyyMMdd-HHmmss').log" | Out-Null

$user  = (python .\tests\make_token.py User).Trim()
$admin = (python .\tests\make_token.py Admin).Trim()
$tmp = Join-Path $env:TEMP "scm-body.json"
function Body($count, $type, $res = "2235-R1") {
    "{`"customerName`":`"demo`",`"resourceId`":`"$res`",`"instanceCount`":$count,`"instanceType`":`"$type`"}" |
        Set-Content -Encoding ascii $tmp
}
function Title($t) { Write-Host "`n############ $t ############" -ForegroundColor Yellow }

Title "0. RESET DATA (admin)"
curl.exe -s -X POST "$Base/api/allocations/reset" -H "Authorization: Bearer $admin"

Title "1. MISSING TOKEN -> 401"
curl.exe -s -i "$Base/api/allocations" | Select-Object -First 1

Title "2. INVALID TOKEN -> 401"
curl.exe -s -i "$Base/api/allocations" -H "Authorization: Bearer abc.def.ghi" | Select-Object -First 1

Title "3. CREATE (user token) Premium x2 = 4 credits -> 201"
Body 2 "Premium"
curl.exe -s -i -X POST "$Base/api/allocations" -H "Content-Type: application/json" -H "Authorization: Bearer $user" --data "@$tmp"

Title "4. BUSINESS RULE: 3 instances -> 400"
Body 3 "Standard"
curl.exe -s -i -X POST "$Base/api/allocations" -H "Content-Type: application/json" -H "Authorization: Bearer $user" --data "@$tmp" | Select-Object -First 1

Title "5. UNKNOWN RESOURCE -> 404"
Body 1 "Standard" "NOPE"
curl.exe -s -i -X POST "$Base/api/allocations" -H "Content-Type: application/json" -H "Authorization: Bearer $user" --data "@$tmp" | Select-Object -First 1

Title "6. PUT WITH NON-ADMIN TOKEN -> 403"
Body 1 "Standard"
curl.exe -s -i -X PUT "$Base/api/allocations/1" -H "Content-Type: application/json" -H "Authorization: Bearer $user" --data "@$tmp" | Select-Object -First 1

Title "7. PUT WITH ADMIN TOKEN -> 200"
curl.exe -s -i -X PUT "$Base/api/allocations/1" -H "Content-Type: application/json" -H "Authorization: Bearer $admin" --data "@$tmp"

Title "8. SOAP availability (reflects the REST transaction)"
curl.exe -s -X POST "$Base/Soap/Availability" -H "Content-Type: text/xml; charset=utf-8" -H "SOAPAction: `"http://tempuri.org/IAvailabilitySoap/GetAvailability`"" --data "@tests/soap/GetAvailability.request.xml"

Title "9. SOAP FAULT for invalid resource ID"
curl.exe -s -X POST "$Base/Soap/Availability" -H "Content-Type: text/xml; charset=utf-8" -H "SOAPAction: `"http://tempuri.org/IAvailabilitySoap/GetAvailability`"" --data "@tests/soap/GetAvailability.invalid.request.xml"

Title "10. DELETE (admin) -> 204, then again -> 404 (no duplicate release)"
curl.exe -s -i -X DELETE "$Base/api/allocations/1" -H "Authorization: Bearer $admin" | Select-Object -First 1
curl.exe -s -i -X DELETE "$Base/api/allocations/1" -H "Authorization: Bearer $admin" | Select-Object -First 1

Title "WEBSOCKET (do this in two windows, screenshot both)"
Write-Host "Window 1: python tests\ws_client.py --token $user --resource 2235-R1"
Write-Host "Window 2: repeat steps 3, 7 and 10 above (POST, PUT, DELETE) and watch Window 1"
Stop-Transcript | Out-Null
