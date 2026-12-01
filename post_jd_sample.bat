@echo off
setlocal EnableDelayedExpansion

echo ===============================================================================
echo                JobHuntingAgent - Chrome Extension / curl Samples
echo ===============================================================================
echo.

set PORT=5005
set BASE_URL=http://localhost:%PORT%

:: Check if server is running
echo [1/3] Checking Agent REST API status at %BASE_URL%/api/status ...
curl -s -X GET "%BASE_URL%/api/status"
if %ERRORLEVEL% NEQ 0 (
    echo.
    echo [ERROR] Agent REST server is not running on port %PORT%.
    echo Please start the agent in another console window first:
    echo   cd /d D:\prj\Jobhunting ^&^& dotnet run
    echo.
    pause
    exit /b 1
)
echo.
echo.

:: Sample 1: Post JD from file (similar to Chrome extension sending page dump)
set TARGET_FILE=%~1
if "%TARGET_FILE%"=="" set TARGET_FILE=linkedin JD

echo [2/3] Posting job description from file: "%TARGET_FILE%" ...
if not exist "%TARGET_FILE%" (
    echo [ERROR] File "%TARGET_FILE%" not found.
    echo Usage: %~nx0 [path_to_jd_file]
    pause
    exit /b 1
)

:: Send raw file content with Content-Type: text/plain or text/html
curl -X POST "%BASE_URL%/api/job-description" ^
     -H "Content-Type: text/plain; charset=utf-8" ^
     --data-binary "@%TARGET_FILE%"

echo.
echo.

:: Sample 2: Query tracked applications from SQLite database
echo [3/3] Querying saved applications from %BASE_URL%/api/applications ...
curl -s -X GET "%BASE_URL%/api/applications"

echo.
echo.
echo ===============================================================================
echo Done!
echo ===============================================================================
pause
