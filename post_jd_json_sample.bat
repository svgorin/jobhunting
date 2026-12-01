@echo off
setlocal

set PORT=5005
set BASE_URL=http://localhost:%PORT%

echo ===============================================================================
echo   Chrome Extension JSON Payload Sample (POST %BASE_URL%/api/job-description)
echo ===============================================================================
echo.

:: Creates a temporary JSON payload simulating Chrome Extension posting
set JSON_PAYLOAD={"sourceUrl":"https://www.linkedin.com/jobs/view/123456789","content":"Company: Stripe\nPosition: Senior Infrastructure Engineer\nLocation: Tel Aviv (Remote)\nRequirements: High throughput payment systems, C#, .NET 9, distributed ledger reconciliation."}

echo Sending JSON payload to REST API...
curl -X POST "%BASE_URL%/api/job-description" ^
     -H "Content-Type: application/json; charset=utf-8" ^
     -d "%JSON_PAYLOAD%"

echo.
echo.
pause
